# Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
# SPDX-License-Identifier: Apache-2.0

"""Writes through the cache reach DynamoDB."""

from __future__ import annotations

import pytest

pytestmark = pytest.mark.live


def test_put_item_is_visible_to_a_consistent_origin_read(cached, items):
    item = items.new("write")

    cached.put_item(TableName=items.table, Item=item)

    assert items.stored(item) == item


def test_delete_item_and_batch_write_item_change_dynamodb(cached, items):
    deleted = items.seed("delete")
    batch_deleted = items.seed("batch-delete")
    batch_put = items.new("batch-put")

    cached.delete_item(**items.key(deleted))
    cached.batch_write_item(
        RequestItems={
            items.table: [
                {"PutRequest": {"Item": batch_put}},
                {"DeleteRequest": {"Key": {"id": batch_deleted["id"]}}},
            ]
        }
    )

    assert items.stored(deleted) is None
    assert items.stored(batch_deleted) is None
    assert items.stored(batch_put) == batch_put
