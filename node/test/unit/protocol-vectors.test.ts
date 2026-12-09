// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

import { readFileSync } from "node:fs";

import { describe, expect, it } from "vitest";

import {
  ElastiCacheIntegrationsError,
  ElastiCacheIntegrationsOverridesRejected,
  ElastiCacheIntegrationsProtocolError,
  ElastiCacheIntegrationsRejectedError,
} from "../../src/errors.js";
import { ElastiCacheIntegrationsRequest, RequestMetadata } from "../../src/models.js";
import {
  parseConfigResponse,
  parseRequestResponse,
  serializeConfig,
  serializeRequest,
} from "../../src/protocol.js";
import { decodeResp, encodeResp, RespPush } from "../../src/resp.js";

// Cross-client wire vectors shared by all four clients.
interface EncodeVector {
  name: string;
  request?: {
    method: string;
    url: string;
    headers: Record<string, string>;
    body: string;
    metadata: { service: string; operation: string };
  };
  overrides?: Record<string, unknown> | null;
  hello_auth?: { user_id: string; token: string };
  frame: string;
}

interface DecodeReplyVector {
  name: string;
  command: "aws.request" | "aws.config";
  reply: string;
  response?: { status: number; headers: Record<string, string>; body: string };
  config?: { version: unknown; refresh_interval: number; raw: Record<string, unknown> };
  error?: keyof typeof ERRORS;
  code?: string;
}

type DecodeVector =
  DecodeReplyVector | { name: string; reply: string; resp: "empty_push" | "empty_array" };

const VECTORS = JSON.parse(
  readFileSync(new URL("../../../shared/protocol-vectors.json", import.meta.url), "utf8"),
) as { encode: EncodeVector[]; decode: DecodeVector[] };

const ERRORS = {
  protocol: ElastiCacheIntegrationsProtocolError,
  rejected: ElastiCacheIntegrationsRejectedError,
  overrides_rejected: ElastiCacheIntegrationsOverridesRejected,
  error: ElastiCacheIntegrationsError,
};

/**
 * Vectors Node does not match yet, each mapped to a fragment of the assertion message it fails
 * with today. A gap passes only when it fails with that message; when a fix makes it pass, the
 * test fails until the name is removed here.
 */
const KNOWN_GAPS = new Map<string, string>([
  // normalizeHeaders sorts with `<`, which compares UTF-16 code units, so U+10000 sorts before
  // U+E000. Python compares code points.
  ["request_duplicate_header_values_sorted_by_code_point", "Object.is equality"],
]);

function knownGap(name: string, fragment: string, check: () => void): () => void {
  return () => {
    try {
      check();
    } catch (error) {
      expect((error as Error).message).toContain(fragment);
      return;
    }
    throw new Error(`${name} now matches the shared vector; remove it from KNOWN_GAPS`);
  };
}

function assertEncodes(vector: EncodeVector): void {
  if (vector.hello_auth) {
    const { user_id, token } = vector.hello_auth;
    const frame = encodeResp(
      "HELLO",
      Buffer.from("3", "ascii"),
      Buffer.from("AUTH", "ascii"),
      Buffer.from(user_id, "utf8"),
      Buffer.from(token, "utf8"),
    );
    expect(frame).toEqual(Buffer.from(vector.frame, "utf8"));
    return;
  }

  const [command, args] = vector.request
    ? serializeRequest(
        new ElastiCacheIntegrationsRequest({
          method: vector.request.method,
          url: vector.request.url,
          headers: vector.request.headers,
          body: Buffer.from(vector.request.body, "utf8"),
          metadata: new RequestMetadata(vector.request.metadata),
        }),
      )
    : serializeConfig(vector.overrides);

  expect(encodeResp(command, ...args).toString("utf8")).toBe(vector.frame);
}

function assertDecodes(vector: DecodeVector): void {
  const replyBytes = Buffer.from(vector.reply, "utf8");
  const [reply, consumed] = decodeResp(replyBytes);
  expect(consumed).toBe(replyBytes.length);
  if ("resp" in vector) {
    if (vector.resp === "empty_array") {
      expect(reply).toStrictEqual([]);
    } else {
      expect(vector.resp).toBe("empty_push");
      expect(reply).toStrictEqual(new RespPush([]));
    }
    return;
  }
  const parse = vector.command === "aws.request" ? parseRequestResponse : parseConfigResponse;

  if (vector.error) {
    let thrown: unknown;
    try {
      parse(reply);
    } catch (error) {
      thrown = error;
    }
    expect(thrown).toBeInstanceOf(ElastiCacheIntegrationsError);
    // "error" accepts any ElastiCacheIntegrationsError; the other kinds name an exact class.
    if (vector.error !== "error") {
      expect((thrown as Error).constructor).toBe(ERRORS[vector.error]);
    }
    if (vector.code) {
      expect((thrown as ElastiCacheIntegrationsRejectedError).code).toBe(vector.code);
    }
  } else if (vector.response) {
    const response = parseRequestResponse(reply);
    expect(response.statusCode).toBe(vector.response.status);
    expect(response.headers).toEqual(vector.response.headers);
    expect(response.body.toString("utf8")).toBe(vector.response.body);
  } else {
    const config = parseConfigResponse(reply);
    // JSON has no undefined, so the vectors write a missing version as null.
    expect(config.version ?? null).toEqual(vector.config?.version);
    expect(config.refreshInterval).toBe(vector.config?.refresh_interval);
    expect(config.raw).toEqual(vector.config?.raw);
  }
}

describe("shared protocol vectors", () => {
  for (const vector of VECTORS.encode) {
    const gap = KNOWN_GAPS.get(vector.name);
    const check = () => assertEncodes(vector);
    it(`encodes ${vector.name}`, gap ? knownGap(vector.name, gap, check) : check);
  }

  for (const vector of VECTORS.decode) {
    const gap = KNOWN_GAPS.get(vector.name);
    const check = () => assertDecodes(vector);
    it(`decodes ${vector.name}`, gap ? knownGap(vector.name, gap, check) : check);
  }

  // This runner skips any field it doesn't know, so an unknown or missing field fails here.
  it("uses only known fields", () => {
    const keys = (value: object) => Object.keys(value).sort().join(",");
    expect(keys(VECTORS)).toBe("decode,description,encode");
    for (const vector of VECTORS.encode) {
      expect(["frame,name,request", "frame,name,overrides", "frame,hello_auth,name"]).toContain(
        keys(vector),
      );
      if (vector.request) {
        expect(keys(vector.request)).toBe("body,headers,metadata,method,url");
        expect(keys(vector.request.metadata)).toBe("operation,service");
      }
      if (vector.hello_auth) {
        expect(keys(vector.hello_auth)).toBe("token,user_id");
      }
    }
    for (const vector of VECTORS.decode) {
      if ("resp" in vector) {
        expect(keys(vector)).toBe("name,reply,resp");
        continue;
      }
      const outcome = Object.keys(vector)
        .filter((key) => !["name", "command", "reply"].includes(key))
        .sort()
        .join(",");
      expect(["response", "config", "error", "code,error"]).toContain(outcome);
      if (vector.response) expect(keys(vector.response)).toBe("body,headers,status");
      if (vector.config) expect(keys(vector.config)).toBe("raw,refresh_interval,version");
    }
  });

  it("lists only existing vectors as known gaps", () => {
    const names = new Set([...VECTORS.encode, ...VECTORS.decode].map((vector) => vector.name));
    expect([...KNOWN_GAPS.keys()].filter((name) => !names.has(name))).toEqual([]);
  });
});
