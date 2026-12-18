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

  it("waits for each bulk string's end in turn inside an array", async () => {
    const body = Buffer.alloc(50_000, "a");
    const bulk = Buffer.concat([Buffer.from(`$${body.length}\r\n`), body, Buffer.from("\r\n")]);
    const frame = Buffer.concat([Buffer.from("*2\r\n"), bulk, bulk]);
    // Cut every 1,000 bytes, except that one chunk completes the first bulk string and carries
    // the second one's header, and the final LF arrives on its own.
    const firstEnd = 4 + bulk.length;
    const cuts: number[] = [];
    for (let at = 1_000; at < firstEnd; at += 1_000) cuts.push(at);
    for (let at = firstEnd + 20; at < frame.length - 1; at += 1_000) cuts.push(at);
    cuts.push(frame.length - 1, frame.length);
    const chunks: Buffer[] = [];
    let start = 0;
    for (const end of cuts) {
      chunks.push(frame.subarray(start, end));
      start = end;
    }
    decodeCalls.count = 0;
    const reader = new SocketReader(sourceFrom(chunks), 1_000);

    await expect(reader.readFrame()).resolves.toEqual([body, body]);

    // An empty buffer, then the first chunk, which reports where the first bulk string ends, then
    // the chunk that completes it and reports where the second ends, then the final LF. Decoding
    // after every chunk would take about 100.
    expect(decodeCalls.count).toBe(4);
  });
});
