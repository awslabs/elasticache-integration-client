// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

import { describe, expect, it, vi } from "vitest";

import { SocketReader, type SocketChunkSource } from "../../src/connection.js";
import type * as RespModule from "../../src/resp.js";

// This file counts calls to decodeResp, so it replaces the export with a counting wrapper.
const decodeCalls = vi.hoisted(() => ({ count: 0 }));
vi.mock("../../src/resp.js", async (importOriginal) => {
  const actual = await importOriginal<typeof RespModule>();
  return {
    ...actual,
    decodeResp: (...args: Parameters<typeof actual.decodeResp>) => {
      decodeCalls.count += 1;
      return actual.decodeResp(...args);
    },
  };
});

function sourceFrom(chunks: Buffer[]): SocketChunkSource {
  return {
    async *[Symbol.asyncIterator]() {
      for (const chunk of chunks) yield chunk;
    },
  };
}

describe("SocketReader decode attempts", () => {
  it("decodes a large reply when its last byte arrives, not after every chunk", async () => {
    const body = Buffer.alloc(100_000, "a");
    const frame = Buffer.concat([Buffer.from(`$${body.length}\r\n`), body, Buffer.from("\r\n")]);
    const chunks: Buffer[] = [];
    for (let offset = 0; offset < frame.length; offset += 1_000) {
      chunks.push(frame.subarray(offset, offset + 1_000));
    }
    decodeCalls.count = 0;
    const reader = new SocketReader(sourceFrom(chunks), 1_000);

    await expect(reader.readFrame()).resolves.toEqual(body);

    // An empty buffer, then the first chunk, which reports where the frame ends, then the chunk
    // that completes it.
    expect(decodeCalls.count).toBe(3);
  });

  it("waits for the end of a large bulk string inside an array", async () => {
    const body = Buffer.alloc(100_000, "a");
    const frame = Buffer.concat([
      Buffer.from(`*2\r\n$3\r\nabc\r\n$${body.length}\r\n`),
      body,
      Buffer.from("\r\n"),
    ]);
    const chunks: Buffer[] = [];
    for (let offset = 0; offset < frame.length; offset += 1_000) {
      chunks.push(frame.subarray(offset, offset + 1_000));
    }
    decodeCalls.count = 0;
    const reader = new SocketReader(sourceFrom(chunks), 1_000);

    await expect(reader.readFrame()).resolves.toEqual([Buffer.from("abc"), body]);

    // Same three attempts as a bare bulk string: the first chunk reports where the second element
    // ends. Decoding after every chunk would take about 100.
    expect(decodeCalls.count).toBe(3);
  });
});
