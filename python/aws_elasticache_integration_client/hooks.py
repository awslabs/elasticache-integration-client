# Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
# SPDX-License-Identifier: Apache-2.0

"""boto3 ``before-send`` interception for the ElastiCacheIntegrations client.

Registers a ``before-send`` handler on a botocore client's event system. The handler builds an
:class:`ElastiCacheIntegrationsRequest` from the prepared botocore request, calls the :class:`ElastiCacheIntegrationsSession`, and
returns a botocore ``AWSResponse`` to short-circuit the real AWS call.

Where ElastiCacheIntegrations hooks into the boto3 client event lifecycle
(see https://docs.aws.amazon.com/boto3/latest/guide/events.html)::

    1. creating-client-class
    2. creating-resource-class
    3. provide-client-params
    4. before-call
    5. request-created
    6. before-send   <=== CACHE HANDLER
    7. needs-retry
    8. after-call
    9. after-call-error

At ``before-send`` the HTTP request is fully built and SigV4-signed, so the handler has the final
method/url/headers/body to key on. botocore takes the first non-None ``before-send`` result: the
ElastiCacheIntegrations handler adapts the request, queries the ElastiCache cache, and returns a synthesized
``AWSResponse`` to serve the call without touching the network. The synthesized response then
re-enters the normal pipeline (steps 7-9), so retry and parsing behave exactly as for a real call.
(Returning ``None`` instead would let botocore fall through to the real AWS send.)
"""

from __future__ import annotations

import logging
import threading

from collections.abc import Callable
from io import BytesIO

from aws_elasticache_integration_client.connection_manager import ConnectionManager
from aws_elasticache_integration_client.exceptions import (
    ElastiCacheIntegrationsConfigError,
    ElastiCacheIntegrationsConnectionError,
    ElastiCacheIntegrationsConnectionLost,
    ElastiCacheIntegrationsError,
    ElastiCacheIntegrationsOriginError,
    ElastiCacheIntegrationsRejectedError,
    ElastiCacheIntegrationsRequestNotSent,
    ElastiCacheIntegrationsTimeoutError,
)
from aws_elasticache_integration_client.models import (
    ElastiCacheIntegrationsRequest,
    ElastiCacheIntegrationsResponse,
    RequestMetadata,
)
from aws_elasticache_integration_client.session_pool import ElastiCacheIntegrationsSessionPool

from botocore.awsrequest import AWSPreparedRequest, AWSResponse
from botocore.client import BaseClient
from botocore.exceptions import ConnectionClosedError, ReadTimeoutError
from urllib3.response import HTTPResponse as Urllib3Response

_BEFORE_SEND = "before-send"

_UNIQUE_ID = "aws_elasticache_integration_client"

#: Marks a client claimed by a pending install or a ready handle.
_HANDLE_ATTRIBUTE = "_elasticache_integrations_handle"
_INSTALL_LOCK = threading.Lock()

logger = logging.getLogger(__name__)

#: RESP error codes whose outcome is unknown, so the SDK may retry. Every other code is terminal.
_RETRYABLE_CODES = frozenset({"ORIGIN_ERROR", "INTERNAL_ERROR"})


#: Prepared-body types ElastiCacheIntegrations can put in a single ``aws.request`` frame. Anything else is a
#: stream: reading it to serialize would consume it, leaving nothing for the real send.
_CARRIABLE_BODY_TYPES = (bytes, bytearray, memoryview, str)


def _is_carriable_body(body: object) -> bool:
    """Whether ``body`` fits in one frame. ``None`` means no body at all, which does."""
    return body is None or isinstance(body, _CARRIABLE_BODY_TYPES)


def _body_as_bytes(body: bytes | bytearray | memoryview | str | None) -> bytes:
    """Normalize a carriable prepared body to bytes. A missing body is an empty body."""
    if body is None:
        return b""
    if isinstance(body, str):
        return body.encode()
    return bytes(body)


def _aws_to_cache_request(
    request: AWSPreparedRequest, event_name: str
) -> ElastiCacheIntegrationsRequest | None:
    """Build an internal ElastiCacheIntegrationsRequest from a botocore prepared request and event name.

    Returns None for a streaming body; the caller passes the request through.

    boto3 builds an ``AWSPreparedRequest`` for every SDK call: the final HTTP request —
    method, url, headers, body — after serialization and signing, exactly what would be
    sent to AWS (https://docs.aws.amazon.com/boto3/latest/guide/events.html#before-send).

    ``event_name`` is the name of the event this handler was called for. It carries the
    service and operation of the SDK call::

        before-send.dynamodb.GetItem
                 │      │        │
           base event  service   operation

    We take the service and operation from the event name because their location in the
    HTTP request differs between AWS services, while the event name always has them in
    the same place. They are stored as the request's metadata and will later be used to
    decide which requests are cacheable (predicates).

    The event name is required: botocore always supplies it, so a missing or malformed
    name is a bug and raises ElastiCacheIntegrationsError.
    """
    try:
        _, service, operation = event_name.split(".", 2)
    except (AttributeError, ValueError) as exc:
        raise ElastiCacheIntegrationsError(
            f"Malformed before-send event name: {event_name!r}"
        ) from exc
    # header values arrive from botocore as bytes; convert them to strings
    try:
        headers = {
            k: v.decode() if isinstance(v, bytes) else v for k, v in (request.headers or {}).items()
        }
    except UnicodeDecodeError as exc:
        raise ElastiCacheIntegrationsError("Undecodable header value in prepared request") from exc
    if not _is_carriable_body(request.body):
        return None
    return ElastiCacheIntegrationsRequest(
        method=request.method,
        url=request.url,
        headers=headers,
        body=_body_as_bytes(request.body),
        metadata=RequestMetadata(service=service, operation=operation),
    )


def _cache_to_aws_response(url: str, response: ElastiCacheIntegrationsResponse) -> AWSResponse:
    """Adapt a ElastiCacheIntegrationsResponse into a botocore ``AWSResponse`` that short-circuits the SDK call."""
    # wrap body so botocore can read it as a stream
    raw = Urllib3Response(
        body=BytesIO(response.body), status=response.status_code, preload_content=False
    )
    return AWSResponse(
        url=url,
        status_code=response.status_code,
        headers=response.headers,
        raw=raw,
    )


class PendingInstallation:
    """Reserve a boto3 client and track close() while its cache is starting."""

    def __init__(self, sdk_client: BaseClient) -> None:
        self._sdk_client = sdk_client
        self._shutdown_error: ElastiCacheIntegrationsConnectionError | None = None
        self._handle: ElastiCacheIntegrationsHandle | None = None
        self._opening: set[ConnectionManager] = set()
        with _INSTALL_LOCK:
            if getattr(sdk_client, _HANDLE_ATTRIBUTE, None) is not None:
                raise ElastiCacheIntegrationsConfigError(
                    "This boto3 client already has ElastiCache Integrations installed; install once "
                    "per client."
                )
            self._sdk_close = sdk_client.close
            sdk_client.close = self._close
            setattr(sdk_client, _HANDLE_ATTRIBUTE, self)

    def check_open(self, cause: Exception | None = None) -> None:
        with _INSTALL_LOCK:
            self._check_open(cause)

    def _check_open(self, cause: Exception | None = None) -> None:
        error = self._shutdown_error
        if error is not None and error is not cause:
            raise error from cause

    def track_init_connection(self, manager: ConnectionManager) -> None:
        """Make each opening connection reachable by close() until startup finishes."""
        with _INSTALL_LOCK:
            self._check_open()
            self._opening.add(manager)
        try:
            manager.init_connection()
        finally:
            with _INSTALL_LOCK:
                self._opening.remove(manager)

    def attach(self, pool: ElastiCacheIntegrationsSessionPool) -> None:
        with _INSTALL_LOCK:
            self._check_open()
            self._handle = ElastiCacheIntegrationsHandle(
                self._sdk_client, pool, sdk_close=self._sdk_close
            )

    def release(self) -> None:
        with _INSTALL_LOCK:
            if self._shutdown_error is None:
                self._release()

    def _release(self) -> None:
        if getattr(self._sdk_client, _HANDLE_ATTRIBUTE, None) is self:
            self._sdk_client.close = self._sdk_close
            delattr(self._sdk_client, _HANDLE_ATTRIBUTE)

    def _close(self) -> None:
        with _INSTALL_LOCK:
            handle = self._handle
            if handle is None:
                if self._shutdown_error is not None:
                    return
                self._shutdown_error = ElastiCacheIntegrationsConnectionError(
                    "boto3 client closed during install()"
                )
            opening = tuple(self._opening)
        # A caller can fetch the pending close method just before the handoff.
        if handle is not None:
            handle._close()
            return
        try:
            self._sdk_close()
        finally:
            try:
                for manager in opening:
                    try:
                        manager.close()
                    except Exception:
                        logger.warning("Failed to close an opening cache connection", exc_info=True)
            finally:
                with _INSTALL_LOCK:
                    self._release()


class ElastiCacheIntegrationsHandle:
    """Attaches ElastiCacheIntegrations to a boto3 client for the lifetime of the client."""

    def __init__(
        self,
        sdk_client: BaseClient,
        pool: ElastiCacheIntegrationsSessionPool,
        *,
        sdk_close: Callable[[], None] | None = None,
    ) -> None:
        self._sdk_client = sdk_client
        self._pool = pool
        self._closing = False
        self._sdk_close = sdk_client.close if sdk_close is None else sdk_close
        sdk_client.meta.events.register(_BEFORE_SEND, self._handle, unique_id=_UNIQUE_ID)
        sdk_client.close = (
            self._close
        )  # override so closing the client also tears ElastiCacheIntegrations down
        setattr(sdk_client, _HANDLE_ATTRIBUTE, self)

    def _close(self) -> None:
        """Replaces sdk_client.close: detach ElastiCacheIntegrations, close the pool, then the client itself.

        boto3's close() does not touch the event emitter, so the handler must be
        unregistered here; otherwise it keeps firing (and warning) on a client
        used after close.
        """
        with _INSTALL_LOCK:
            if self._closing:
                return
            self._closing = True
        try:
            try:
                self._sdk_client.meta.events.unregister(_BEFORE_SEND, unique_id=_UNIQUE_ID)
            finally:
                self._pool.close()
        finally:
            try:
                self._sdk_close()
            finally:
                with _INSTALL_LOCK:
                    self._sdk_client.close = self._sdk_close
                    delattr(self._sdk_client, _HANDLE_ATTRIBUTE)

    def _handle(self, request: AWSPreparedRequest, **kwargs) -> AWSResponse | None:
        """The before-send handler: serve the request from ElastiCacheIntegrations, or pass it through.

        Returning None tells botocore no handler served the request, so it sends the original
        request down the pipeline. A request with a streaming body is declined here, before it
        reaches the session, because serializing it would consume the stream. The session declines
        before sending when no predicate matched or no cache connection is available within the
        fallback window, which is safe for every operation.

        After sending, the request can fail the same way a call to the service can: the connection
        is lost, the reply times out, or the cache could not get a response from the service
        (``ORIGIN_ERROR`` or ``INTERNAL_ERROR`` on a healthy connection). These become the botocore
        errors the SDK raises for such failures, for every operation, so the SDK's retry settings
        decide whether to retry. A retry goes through the cache again. Other RESP errors, and
        exceptions that are not ElastiCacheIntegrations errors, are raised as is.
        """
        try:
            http_request = _aws_to_cache_request(request, kwargs.get("event_name", ""))
        except ElastiCacheIntegrationsError:
            logger.warning(
                "ElastiCacheIntegrations could not adapt the request; passing through to the service",
                exc_info=True,
            )
            return None
        if http_request is None:
            # Expected for every streaming upload, so debug rather than the warning above.
            logger.debug("Streaming request body; passing through to the service")
            return None

        # Every decision below reads this session, the one that served the request.
        session = self._pool.next()
        try:
            response = session.request(http_request)
            if response is None:
                logger.debug(
                    "ElastiCacheIntegrations declined %s; passing through to the service",
                    http_request.metadata.operation,
                )
                return None
            return _cache_to_aws_response(request.url, response)
        except ElastiCacheIntegrationsError as exc:
            if isinstance(exc, ElastiCacheIntegrationsRequestNotSent):
                if session.is_open:
                    return None
                raise
            # A request failed by close() is not retried: the client is shutting down.
            if not session.is_open:
                raise
            if isinstance(exc, ElastiCacheIntegrationsRejectedError):
                if exc.code in _RETRYABLE_CODES and session.is_connection_healthy:
                    raise ElastiCacheIntegrationsOriginError(endpoint_url=request.url) from exc
                raise
            # Let the SDK retry. The retry goes through the cache again, waits briefly for a
            # reconnect, and goes to the service only if the cache is still down.
            if isinstance(exc, ElastiCacheIntegrationsConnectionLost):
                raise ConnectionClosedError(endpoint_url=request.url) from exc
            if isinstance(exc, ElastiCacheIntegrationsTimeoutError):
                raise ReadTimeoutError(endpoint_url=request.url) from exc
            if isinstance(exc, ElastiCacheIntegrationsConnectionError):
                raise ConnectionClosedError(endpoint_url=request.url) from exc
            raise
