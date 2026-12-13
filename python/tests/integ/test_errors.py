# Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
# SPDX-License-Identifier: Apache-2.0

"""DynamoDB errors reach the caller unchanged."""

from __future__ import annotations

import pytest
from botocore.exceptions import ClientError


pytestmark = pytest.mark.live


def test_origin_error_reaches_the_caller(cached, items):
    # The test role may read eic-live-* tables, so DynamoDB, not IAM, answers this one.
    # `cached` fails the test if this read skips the cache, so the error came through it.
    missing = {"TableName": f"{items.prefix}-missing-table", "Key": {"id": {"S": "missing"}}}

    with pytest.raises(ClientError) as error:
        cached.get_item(**missing)

    assert error.value.response["Error"]["Code"] == "ResourceNotFoundException"
