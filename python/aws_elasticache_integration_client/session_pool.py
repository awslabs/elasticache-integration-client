# Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
# SPDX-License-Identifier: Apache-2.0

"""ElastiCacheIntegrationsSessionPool spreads requests across several sessions.

Each session has its own connection, reconnect loop, config refresh and re-AUTH. A pool does not
raise throughput in Python, because one core runs the client. A small request can go on a
connection other than the one reading a large reply. Requests are assigned in turn, not by load.
"""

from __future__ import annotations

import threading
from collections.abc import Callable, Sequence

from aws_elasticache_integration_client.session import ElastiCacheIntegrationsSession


class ElastiCacheIntegrationsSessionPool:
    """Sessions that requests are spread across, with one owner for what they share."""

    def __init__(
        self,
        sessions: Sequence[ElastiCacheIntegrationsSession],
        close_callback: Callable[[], None] | None = None,
    ) -> None:
        """Create a pool over sessions that are already open.

        Args:
            sessions: At least one session.
            close_callback: Cleanup for what the sessions share, run once after every session has
                closed.

        Raises:
            ValueError: ``sessions`` is empty.
        """
        if not sessions:
            raise ValueError("a session pool needs at least one session")
        self._sessions = tuple(sessions)
        self._close_callback = close_callback
        self._close_lock = threading.Lock()
        self._closed = False
        self._cursor = 0
        self._cursor_lock = threading.Lock()

    @classmethod
    def open(
        cls,
        session_factories: Sequence[Callable[[], ElastiCacheIntegrationsSession]],
        close_callback: Callable[[], None] | None = None,
    ) -> ElastiCacheIntegrationsSessionPool:
        """Build every session at once, so startup takes one connection timeout, not one per session.

        A session connects while it is built. One factory runs on the caller's thread, as it did
        before pooling. If any factory raises, or a thread to build one cannot start, the sessions
        that were built are closed and that failure is raised unchanged, the first by position when
        several factories fail.
        """
        if len(session_factories) == 1:
            return cls([session_factories[0]()], close_callback)

        built: list[ElastiCacheIntegrationsSession | None] = [None] * len(session_factories)
        failures: list[BaseException | None] = [None] * len(session_factories)

        def build(index: int) -> None:
            try:
                built[index] = session_factories[index]()
            except BaseException as exc:
                failures[index] = exc

        threads = [
            threading.Thread(
                target=build,
                args=(index,),
                name="aws-elasticache-integration-client-open",
                daemon=True,
            )
            for index in range(len(session_factories))
        ]
        # Starting a thread can fail, such as when the process is out of threads. Then wait for
        # the openers that did start, so the close below also closes their sessions.
        start_failure: BaseException | None = None
        started: list[threading.Thread] = []
        try:
            for thread in threads:
                thread.start()
                started.append(thread)
        except BaseException as exc:
            start_failure = exc
        for thread in started:
            thread.join()

        failure = start_failure or next((exc for exc in failures if exc is not None), None)
        if failure is not None:
            for session in built:
                if session is not None:
                    try:
                        session.close()
                    except Exception:
                        pass
            raise failure
        return cls([session for session in built if session is not None], close_callback)

    def next(self) -> ElastiCacheIntegrationsSession:
        """Pick the session for one request: the next in turn whose connection is healthy.

        When none is healthy, pick the next in turn anyway. That session applies its own
        reconnect wait and fallback window.
        """
        size = len(self._sessions)
        with self._cursor_lock:
            start = self._cursor % size
            for offset in range(size):
                index = (start + offset) % size
                if self._sessions[index].is_connection_healthy:
                    # Continue after the session picked, so the one after a down session does
                    # not get its turn too.
                    self._cursor = index + 1
                    return self._sessions[index]
            self._cursor = start + 1
        return self._sessions[start]

    @property
    def is_open(self) -> bool:
        """Whether any session is still open."""
        return any(session.is_open for session in self._sessions)

    def close(self) -> None:
        """Close every session, then run the close callback once. Idempotent.

        A session that fails to close does not stop the others. The first failure is raised after
        all have been tried.
        """
        first_failure: Exception | None = None
        for session in self._sessions:
            try:
                session.close()
            except Exception as exc:
                first_failure = first_failure or exc
        with self._close_lock:
            run_callback = not self._closed
            self._closed = True
        if run_callback and self._close_callback:
            try:
                self._close_callback()
            except Exception as exc:
                first_failure = first_failure or exc
        if first_failure is not None:
            raise first_failure
