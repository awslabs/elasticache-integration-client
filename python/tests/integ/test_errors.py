# Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
# SPDX-License-Identifier: Apache-2.0

"""DynamoDB errors reach the caller unchanged."""

from __future__ import annotations

import pytest
from botocore.exceptions import ClientError


pytestmark = pytest.mark.live


def test_origin_error_reaches_the_caller(cached, items):
    # The test role may read eic-live-* tables, so DynamoDB, not IAM, answers this one.
    missing = {"TableName": f"{items.prefix}-missing-table", "Key": {"id": {"S": "missing"}}}

    with pytest.raises(ClientError) as error:
        cached.get_item(**missing)

    assert error.value.response["Error"]["Code"] == "ResourceNotFoundException"
