# Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
# SPDX-License-Identifier: Apache-2.0

"""Run the cross-client wire vectors in shared/protocol-vectors.json."""

import json
from pathlib import Path

import pytest

from aws_elasticache_integration_client.exceptions import (
    ElastiCacheIntegrationsError,
    ElastiCacheIntegrationsOverridesRejected,
    ElastiCacheIntegrationsProtocolError,
    ElastiCacheIntegrationsRejectedError,
)
from aws_elasticache_integration_client.models import (
    ElastiCacheIntegrationsRequest,
    RequestMetadata,
)
from aws_elasticache_integration_client.protocol import (
    parse_config_response,
    parse_request_response,
    serialize_config,
    serialize_request,
)
from aws_elasticache_integration_client.resp import RespPush, decode_resp, encode_resp

pytestmark = pytest.mark.alignment

VECTORS = json.loads(
    (Path(__file__).parents[3] / "shared" / "protocol-vectors.json").read_text(encoding="utf-8")
)

ERRORS = {
    "protocol": ElastiCacheIntegrationsProtocolError,
    "rejected": ElastiCacheIntegrationsRejectedError,
    "overrides_rejected": ElastiCacheIntegrationsOverridesRejected,
    "error": ElastiCacheIntegrationsError,
}


@pytest.mark.parametrize("vector", VECTORS["encode"], ids=lambda v: v["name"])
def test_encode_vector(vector):
    if "request" in vector:
        r = vector["request"]
        command, args = serialize_request(
            ElastiCacheIntegrationsRequest(
                method=r["method"],
                url=r["url"],
                headers=r["headers"],
                body=r["body"].encode(),
                metadata=RequestMetadata(**r["metadata"]),
            )
        )
    elif "hello_auth" in vector:
        hello = vector["hello_auth"]
        command = "HELLO"
        args = (b"3", b"AUTH", hello["user_id"].encode(), hello["token"].encode())
    else:
        command, args = serialize_config(vector["overrides"])
    assert encode_resp(command, *args) == vector["frame"].encode()


@pytest.mark.parametrize("vector", VECTORS["decode"], ids=lambda v: v["name"])
def test_decode_vector(vector):
    reply_bytes = vector["reply"].encode()
    reply, consumed = decode_resp(reply_bytes)
    assert consumed == len(reply_bytes)
    if "resp" in vector:
        if vector["resp"] == "empty_array":
            assert reply == []
        else:
            assert vector["resp"] == "empty_push"
            assert reply == RespPush(kind=b"", items=[])
        return
    parse = parse_request_response if vector["command"] == "aws.request" else parse_config_response

    if "error" in vector:
        with pytest.raises(ElastiCacheIntegrationsError) as excinfo:
            parse(reply)
        # "error" accepts any ElastiCacheIntegrationsError; the other kinds name an exact class.
        if vector["error"] != "error":
            assert type(excinfo.value) is ERRORS[vector["error"]]
        if "code" in vector:
            assert excinfo.value.code == vector["code"]
    elif "response" in vector:
        response = parse(reply)
        expected = vector["response"]
        assert response.status_code == expected["status"]
        assert response.headers == expected["headers"]
        assert response.body == expected["body"].encode()
    else:
        config = parse(reply)
        assert config.version == vector["config"]["version"]
        assert config.refresh_interval == vector["config"]["refresh_interval"]
        assert config.raw == vector["config"]["raw"]


def test_vectors_use_only_known_fields():
    """This runner skips any field it doesn't know, so an unknown or missing field fails here."""
    assert set(VECTORS) == {"description", "encode", "decode"}
    for vector in VECTORS["encode"]:
        assert set(vector) in (
            {"name", "request", "frame"},
            {"name", "overrides", "frame"},
            {"name", "hello_auth", "frame"},
        ), vector
        if "request" in vector:
            assert set(vector["request"]) == {"method", "url", "headers", "body", "metadata"}, (
                vector
            )
            assert set(vector["request"]["metadata"]) == {"service", "operation"}, vector
        if "hello_auth" in vector:
            assert set(vector["hello_auth"]) == {"user_id", "token"}, vector
    for vector in VECTORS["decode"]:
        if "resp" in vector:
            assert set(vector) == {"name", "reply", "resp"}, vector
            continue
        outcome = set(vector) - {"name", "command", "reply"}
        assert outcome in ({"response"}, {"config"}, {"error"}, {"error", "code"}), vector
        if "response" in vector:
            assert set(vector["response"]) == {"status", "headers", "body"}, vector
        if "config" in vector:
            assert set(vector["config"]) == {"version", "refresh_interval", "raw"}, vector
