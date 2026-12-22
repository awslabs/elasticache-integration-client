# Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
# SPDX-License-Identifier: Apache-2.0

"""Show ElastiCache Integrations serving a DynamoDB read from a live cache.

The example writes one item to DynamoDB, reads it through the cache, deletes it from DynamoDB,
and reads it again. The second read still returns the item, because the cache serves it.

The full set of live scenarios is in tests/integ/. Run them with `python -m pytest -m live`.
"""

from __future__ import annotations

import os
import socket
import time
import uuid
from pathlib import Path

import boto3

import aws_elasticache_integration_client

ORIGIN_SETTLE_TIMEOUT_MS = 5000


def main() -> None:
    load_env(Path(__file__).resolve().parents[2] / ".env")
    cache_host = required_env("ELASTICACHE_CACHE_HOST")
    cache_port = os.environ.get("ELASTICACHE_CACHE_PORT") or "6379"
    cache_name = required_env("ELASTICACHE_CACHE_NAME")
    region = os.environ.get("AWS_REGION") or "us-east-1"
    table = os.environ.get("ELASTICACHE_TABLE_NAME") or "ElastiCacheIntegrationsTestTable"
    # Set this to the local end of a tunnel, such as an SSM port forward, when the cache is not
    # directly reachable. Only the cache host resolves to it, so TLS still checks the cache's name.
    tunnel_host = os.environ.get("ELASTICACHE_TUNNEL_HOST")
    if tunnel_host:
        resolve = socket.getaddrinfo
        socket.getaddrinfo = lambda host, *args, **kwargs: resolve(
            tunnel_host if host == cache_host else host, *args, **kwargs
        )

    origin = boto3.client("dynamodb", region_name=region)
    cached = boto3.client("dynamodb", region_name=region)
    aws_elasticache_integration_client.install(
        client=cached,
        endpoint=f"{cache_host}:{cache_port}",
        cache_name=cache_name,
        user_id=os.environ.get("ELASTICACHE_CACHE_USER_ID"),
        ca_certs=os.environ.get("ELASTICACHE_CA_CERT"),
    )
    # This reaches into botocore internals only to prove that the read came from the cache.
    http_session = cached._endpoint.http_session
    send = http_session.send

    def refuse_direct_reads(request):
        target = request.headers.get("X-Amz-Target", b"")
        name = target.decode() if isinstance(target, bytes) else target
        if name.endswith(".GetItem"):
            raise RuntimeError("GetItem went to DynamoDB directly instead of through the cache")
        return send(request)

    http_session.send = refuse_direct_reads

    # A fresh ID makes the first read a cache miss.
    key = {"id": {"S": f"elasticache-integrations-example-{uuid.uuid4()}"}}
    item = {**key, "name": {"S": "elasticache-integrations-widget"}}
    try:
        origin.put_item(TableName=table, Item=item)
        # A normal read right after a write can miss the item, and so can the cache's.
        wait_for_origin(origin, table, key, present=True)

        timed_get(cached, table, key, "Read 1, cache miss")
        origin.delete_item(TableName=table, Key=key)
        wait_for_origin(origin, table, key, present=False)
        found = timed_get(cached, table, key, "Read 2, after deleting the item from DynamoDB")
        if found != item:
            raise RuntimeError(f"Expected the cache to return the deleted item, got {found!r}")
        print("SUCCESS: the cache returned the item after it was deleted from DynamoDB.")
    finally:
        origin.delete_item(TableName=table, Key=key)
        cached.close()
        origin.close()


def wait_for_origin(client, table: str, key: dict, *, present: bool) -> None:
    """Wait until a normal, eventually consistent DynamoDB read finds the item or misses it."""
    deadline = time.monotonic() + ORIGIN_SETTLE_TIMEOUT_MS / 1000
    while ("Item" in client.get_item(TableName=table, Key=key)) != present:
        if time.monotonic() > deadline:
            state = "return" if present else "stop returning"
            raise RuntimeError(
                f"DynamoDB did not {state} {key['id']['S']} within "
                f"{ORIGIN_SETTLE_TIMEOUT_MS} ms of the write"
            )
        time.sleep(0.01)


def timed_get(client, table: str, key: dict, label: str) -> dict | None:
    started = time.perf_counter()
    item = client.get_item(TableName=table, Key=key).get("Item")
    print(f"{label}: {(time.perf_counter() - started) * 1000:.1f} ms")
    return item


def required_env(name: str) -> str:
    value = os.environ.get(name)
    if not value:
        raise SystemExit(f"Set {name}. See .env.example.")
    return value


def load_env(path: Path) -> None:
    if not path.is_file():
        return
    for raw_line in path.read_text().splitlines():
        line = raw_line.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        key, value = line.split("=", 1)
        os.environ.setdefault(key.strip(), value.strip().strip("\"'"))


if __name__ == "__main__":
    main()
