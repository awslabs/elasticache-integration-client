# Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
# SPDX-License-Identifier: Apache-2.0

"""Reads through the cache: GetItem, Query, BatchGetItem and Scan."""

from __future__ import annotations

import pytest
import os
from concurrent.futures import ThreadPoolExecutor

pytestmark = pytest.mark.live

CONCURRENCY = 16


def by_id(found: list[dict]) -> list[dict]:
    return sorted(found, key=lambda item: item["id"]["S"])


def test_cache_serves_an_item_after_it_is_deleted_from_dynamodb(cached, items):
    item = items.seed("hit")

    assert cached.get_item(**items.key(item))["Item"] == item
    items.delete_from_origin(item)

    assert cached.get_item(**items.key(item))["Item"] == item


def test_concurrent_reads_match_their_keys_and_hit_the_cache(cached, items):
    seeded = [items.seed(f"concurrent-{index}") for index in range(CONCURRENCY)]

    def read_all() -> list[dict]:
        with ThreadPoolExecutor(max_workers=CONCURRENCY) as pool:
            return list(pool.map(lambda item: cached.get_item(**items.key(item)), seeded))

    # A response that reached the wrong caller would carry another key's item.
    assert [response["Item"] for response in read_all()] == seeded
    for item in seeded:
        items.delete_from_origin(item)

    assert [response["Item"] for response in read_all()] == seeded


def test_query_returns_the_seeded_item(cached, items):
    item = items.seed("query")

    response = cached.query(
        TableName=items.table,
        KeyConditionExpression="id = :id",
        ExpressionAttributeValues={":id": item["id"]},
    )

    assert response["Items"] == [item]


def test_large_binary_item_survives_a_miss_and_a_hit_byte_for_byte(cached, items):
    # DynamoDB caps an item at 400 KB, so this stays just under the limit.
    item = items.seed(
        "large",
        payload={"B": os.urandom(380_000)},
        text={"S": "café ✓ 日本語 \U0001f680"},
    )

    assert cached.get_item(**items.key(item))["Item"] == item
    items.delete_from_origin(item)

    assert cached.get_item(**items.key(item))["Item"] == item


def test_batch_get_item_and_scan_return_every_seeded_item(cached, items):
    seeded = [items.seed(f"batch-{index}") for index in range(3)]

    batch = cached.batch_get_item(
        RequestItems={items.table: {"Keys": [{"id": item["id"]} for item in seeded]}}
    )
    # A Scan page covers at most 1 MB before the filter runs, and the shared table is larger.
    scanned: list[dict] = []
    request: dict = {
        "TableName": items.table,
        "FilterExpression": "begins_with(id, :prefix)",
        "ExpressionAttributeValues": {":prefix": {"S": f"{items.prefix}-batch-"}},
    }
    while True:
        page = cached.scan(**request)
        scanned.extend(page["Items"])
        if "LastEvaluatedKey" not in page:
            break
        request["ExclusiveStartKey"] = page["LastEvaluatedKey"]

    assert not batch.get("UnprocessedKeys")
    assert by_id(batch["Responses"][items.table]) == seeded
    assert by_id(scanned) == seeded
