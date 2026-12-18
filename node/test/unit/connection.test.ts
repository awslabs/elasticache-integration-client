// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

import { lookup } from "node:dns/promises";
import { readFileSync } from "node:fs";
import { createServer, type Socket } from "node:net";
import { createServer as createTlsServer, type TLSSocket } from "node:tls";

import { afterEach, describe, expect, it, vi } from "vitest";

import {
  ElastiCacheIntegrationsConnector,
  PendingRequests,
  SocketReader,
  type SocketChunkSource,
} from "../../src/connection.js";
import {
  ElastiCacheIntegrationsAuthError,
  ElastiCacheIntegrationsConnectionLost,
  ElastiCacheIntegrationsConnectionError,
  ElastiCacheIntegrationsError,
  ElastiCacheIntegrationsProtocolError,
  ElastiCacheIntegrationsRequestNotSent,
  ElastiCacheIntegrationsTimeoutError,
} from "../../src/errors.js";
import { parseRequestResponse } from "../../src/protocol.js";
import { RespError } from "../../src/resp.js";
import { MockCache, Reply } from "../mock-cache.js";

const here = new URL(".", import.meta.url);
const certPath = new URL("../fixtures/tls/localhost.crt", here);
const activeCaches: MockCache[] = [];

afterEach(async () => {
  await Promise.all(activeCaches.splice(0).map((cache) => cache.stop()));
});

function startCache(options: ConstructorParameters<typeof MockCache>[0] = {}): Promise<MockCache> {
  const cache = new MockCache(options);
  activeCaches.push(cache);
  return cache.start().then(() => cache);
}

/**
 * Start a TLS server on `host` that records the SNI each client sends. Bind the exact loopback
 * address the test connects to, not the wildcard address. A wildcard socket can share its port
 * with another process listening on that loopback address, which would then take the connection.
 */
async function startSniServer(host: string): Promise<{
  port: number;
  servernames: Array<string | false>;
  stop: () => Promise<void>;
}> {
  const servernames: Array<string | false> = [];
  const sockets = new Set<TLSSocket>();
  const server = createTlsServer(
    {
      cert: readFileSync(certPath),
      key: readFileSync(new URL("../fixtures/tls/localhost.key", here)),
    },
    (socket) => {
      servernames.push(socket.servername);
      sockets.add(socket);
      socket.once("close", () => sockets.delete(socket));
    },
  );
  await new Promise<void>((resolve, reject) => {
    server.once("error", reject);
    server.listen(0, host, () => {
      server.off("error", reject);
      resolve();
    });
  });
  const address = server.address();
  if (!address || typeof address === "string") {
    server.close();
    throw new Error("TLS test server did not bind");
  }
  return {
    port: address.port,
    servernames,
    stop: async () => {
      for (const socket of sockets) socket.destroy();
      await new Promise<void>((resolve) => server.close(() => resolve()));
    },
  };
}

function sourceFrom(chunks: Buffer[]): SocketChunkSource {
  return {
    async *[Symbol.asyncIterator]() {
      for (const chunk of chunks) yield chunk;
    },
  };
}

function requestArgs(body: string): [Buffer, Buffer, Buffer, Buffer, Buffer] {
  return [
    Buffer.from("POST"),
    Buffer.from("https://x/"),
    Buffer.alloc(0),
    Buffer.from(body),
    Buffer.from("service=s&op=o"),
  ];
}

describe("SocketReader", () => {
  it("reassembles partial frames and preserves trailing frames", async () => {
    const first = Buffer.from("+first\r\n");
    const second = Buffer.from("+second\r\n");
    const reader = new SocketReader(
      sourceFrom([first.subarray(0, 3), Buffer.concat([first.subarray(3), second])]),
    );

    await expect(reader.readFrame()).resolves.toBe("first");
    await expect(reader.readFrame()).resolves.toBe("second");
  });

  it("allows several small frames in one source chunk", async () => {
    const reader = new SocketReader(sourceFrom([Buffer.from("+one\r\n+two\r\n+three\r\n")]), 64, 8);

    await expect(reader.readFrame()).resolves.toBe("one");
    await expect(reader.readFrame()).resolves.toBe("two");
    await expect(reader.readFrame()).resolves.toBe("three");
  });

  it("reassembles a large bulk frame delivered in many small reads", async () => {
    const body = Buffer.alloc(100_000, "a");
    body[body.length - 1] = 0x62;
    const frame = Buffer.concat([
      Buffer.from(`$${body.length}\r\n`),
      body,
      Buffer.from("\r\n+next\r\n"),
    ]);
    const reader = new SocketReader(sourceFrom([frame]), 1024);

    await expect(reader.readFrame()).resolves.toEqual(body);
    await expect(reader.readFrame()).resolves.toBe("next");
  });

  it("does not write later replies into memory backing an earlier reply", async () => {
    // Small replies that fit one read-size allocation: the first is delivered
    // alone, and the second chunk also carries the start of the third reply.
    const chunks = ["$6\r\nsecret\r\n", "$5\r\nlater\r\n$5\r\nth", "ird\r\n"].map((chunk) =>
      Buffer.from(chunk),
    );
    const reader = new SocketReader(sourceFrom(chunks));

    const first = await reader.readFrame();
    const second = await reader.readFrame();
    const third = await reader.readFrame();

    expect([first, second, third]).toEqual([
      Buffer.from("secret"),
      Buffer.from("later"),
      Buffer.from("third"),
    ]);
    const backing = (value: unknown) => Buffer.from((value as Buffer).buffer).toString("latin1");
    expect(backing(first)).not.toContain("later");
    expect(backing(second)).not.toContain("secret");
    expect(backing(second)).not.toContain("ird");
    expect(backing(third)).not.toContain("later");
  });

  it("decodes a RESP3 null frame", async () => {
    const reader = new SocketReader(sourceFrom([Buffer.from("_\r\n+next\r\n")]));

    await expect(reader.readFrame()).resolves.toBeNull();
    await expect(reader.readFrame()).resolves.toBe("next");
  });

  it("turns clean EOF into ElastiCacheIntegrationsConnectionLost", async () => {
    const reader = new SocketReader(sourceFrom([]));

    await expect(reader.readFrame()).rejects.toBeInstanceOf(ElastiCacheIntegrationsConnectionLost);
  });

  it("rejects malformed and truncated frames", async () => {
    await expect(
      new SocketReader(sourceFrom([Buffer.from("?unsupported\r\n")])).readFrame(),
    ).rejects.toBeInstanceOf(ElastiCacheIntegrationsProtocolError);
    await expect(
      new SocketReader(sourceFrom([Buffer.from("$5\r\nab")])).readFrame(),
    ).rejects.toBeInstanceOf(ElastiCacheIntegrationsConnectionLost);
  });
});

describe("PendingRequests", () => {
  it("resolves responses in registration order, including RespError values", async () => {
    const pending = new PendingRequests();
    const first = pending.registerNewRequest();
    const second = pending.registerNewRequest();
    const third = pending.registerNewRequest();
    const error = new RespError("ERR", "reply");

    pending.resolveOldestRequest(Buffer.from("first"));
    pending.resolveOldestRequest(error);
    pending.resolveOldestRequest(Buffer.from("third"));

    await expect(first.promise).resolves.toEqual(Buffer.from("first"));
    await expect(second.promise).resolves.toBe(error);
    await expect(third.promise).resolves.toEqual(Buffer.from("third"));
  });

  it("fails every pending request", async () => {
    const pending = new PendingRequests();
    const first = pending.registerNewRequest();
    const second = pending.registerNewRequest();

    pending.failAll(new ElastiCacheIntegrationsConnectionLost("connection closed"));

    await expect(first.promise).rejects.toBeInstanceOf(ElastiCacheIntegrationsConnectionLost);
    await expect(second.promise).rejects.toBeInstanceOf(ElastiCacheIntegrationsConnectionLost);
  });

  it("rejects registrations above the configured capacity", async () => {
    const pending = new PendingRequests(1);
    const first = pending.registerNewRequest();

    expect(() => pending.registerNewRequest()).toThrow("maximum pending requests");

    pending.resolveOldestRequest(Buffer.from("first"));
    await expect(first.promise).resolves.toEqual(Buffer.from("first"));
  });

  it("rejects invalid capacities", () => {
    expect(() => new PendingRequests(0)).toThrow("positive integer");
    expect(() => new PendingRequests(Number.POSITIVE_INFINITY)).toThrow("positive integer");
  });

  it("moves the oldest FIFO request into the async map", async () => {
    const pending = new PendingRequests();
    const first = pending.registerNewRequest();
    const second = pending.registerNewRequest();

    expect(pending.moveNextToAsyncResponses("42")).toBe(true);
    pending.resolveOldestRequest(Buffer.from("second"));

    await expect(second.promise).resolves.toEqual(Buffer.from("second"));
    expect(pending.resolveAsync("42", Buffer.from("first"))).toBe(true);
    await expect(first.promise).resolves.toEqual(Buffer.from("first"));
  });

  it("keeps FIFO-only requests out of the async map", async () => {
    const pending = new PendingRequests();
    const request = pending.registerNewRequest(false);

    expect(pending.moveNextToAsyncResponses("42")).toBe(false);
    pending.resolveOldestRequest("42");

    await expect(request.promise).resolves.toBe("42");
    expect(pending.resolveAsync("42", Buffer.from("late"))).toBe(false);
  });

  it("rejects duplicate async ids and empty FIFO promotion", async () => {
    const pending = new PendingRequests();
    const fifoFuture = pending.registerNewRequest();

    pending.moveNextToAsyncResponses("42");
    expect(() => pending.moveNextToAsyncResponses("42")).toThrow("without a pending FIFO request");

    const deferredFuture = pending.registerNewRequest();
    expect(() => pending.moveNextToAsyncResponses("42")).toThrow("duplicate async response id");
    expect(pending.resolveAsync("missing", Buffer.from("ignored"))).toBe(false);
    expect(deferredFuture.settled).toBe(false);

    expect(pending.resolveAsync("42", Buffer.from("deferred"))).toBe(true);
    pending.resolveOldestRequest(Buffer.from("positional"));
    await expect(fifoFuture.promise).resolves.toEqual(Buffer.from("deferred"));
    await expect(deferredFuture.promise).resolves.toEqual(Buffer.from("positional"));
  });

  it("removes only an async request by handle identity", () => {
    const pending = new PendingRequests();
    const first = pending.registerNewRequest();

    expect(pending.removeFromAsync(first)).toBe(false);
    pending.moveNextToAsyncResponses("42");
    expect(pending.removeFromAsync(first)).toBe(true);
    expect(pending.removeFromAsync(first)).toBe(false);
  });

  it("fails pending FIFO and async requests", async () => {
    const pending = new PendingRequests();
    const first = pending.registerNewRequest();
    const second = pending.registerNewRequest();

    pending.moveNextToAsyncResponses("42");
    pending.failAll(new ElastiCacheIntegrationsConnectionLost("connection closed"));

    await expect(first.promise).rejects.toBeInstanceOf(ElastiCacheIntegrationsConnectionLost);
    await expect(second.promise).rejects.toBeInstanceOf(ElastiCacheIntegrationsConnectionLost);
    // The async map must be emptied too, so a late push cannot match a failed request.
    expect(pending.resolveAsync("42", Buffer.from("late"))).toBe(false);
    expect(pending.removeFromAsync(first)).toBe(false);
  });

  it("counts a deferred request against maxPending until it resolves", async () => {
    const pending = new PendingRequests(1);
    const first = pending.registerNewRequest();

    pending.moveNextToAsyncResponses("42");
    expect(() => pending.registerNewRequest()).toThrow("maximum pending requests");

    pending.resolveAsync("42", Buffer.from("first"));
    const second = pending.registerNewRequest();
    pending.resolveOldestRequest(Buffer.from("second"));
    await expect(first.promise).resolves.toEqual(Buffer.from("first"));
    await expect(second.promise).resolves.toEqual(Buffer.from("second"));
  });
});

describe("SocketReader limits", () => {
  it("rejects a declared length over the limit without reading all of it", async () => {
    let pulled = 0;
    const source: SocketChunkSource = {
      async *[Symbol.asyncIterator]() {
        yield Buffer.from("$9999999999\r\n");
        // Ends after 100 chunks, so a reader without the limit fails, not hangs.
        while (pulled < 100) {
          pulled += 1;
          yield Buffer.alloc(64);
        }
      },
    };
    const reader = new SocketReader(source, 64, 1_024);

    await expect(reader.readFrame()).rejects.toThrow("maximum response size");
    // 1,024 bytes at 64 per read is 16 reads, and one more crosses the limit.
    expect(pulled).toBeLessThanOrEqual(17);
  });

  it("rejects an oversized frame even when the source yields it as one chunk", async () => {
    const source = sourceFrom([
      Buffer.concat([Buffer.from("$1024\r\n"), Buffer.alloc(1024), Buffer.from("\r\n")]),
    ]);
    const reader = new SocketReader(source, 64, 8);

    await expect(reader.readFrame()).rejects.toThrow("maximum response size");
  });

  it("accepts a frame of exactly the maximum size delivered in small reads", async () => {
    const body = Buffer.alloc(1_000, "a");
    const frame = Buffer.concat([Buffer.from(`$${body.length}\r\n`), body, Buffer.from("\r\n")]);
    const reader = new SocketReader(
      sourceFrom([Buffer.concat([frame, Buffer.from("+next\r\n")])]),
      64,
      frame.length,
    );

    await expect(reader.readFrame()).resolves.toEqual(body);
    await expect(reader.readFrame()).resolves.toBe("next");
  });
});

describe("ElastiCacheIntegrationsConnector handshake timeout", () => {
  it("uses the connection timeout for HELLO", async () => {
    const cache = await startCache({ failure: "hang", failureCommand: "hello" });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      requestTimeout: 5_000,
      connectionTimeout: 25,
      authProvider: () => ["test-user", "test-token"],
    });
    await connector.connect();
    const handshake = connector.handshake();

    try {
      await expect(
        Promise.race([
          handshake,
          new Promise<never>((_, reject) =>
            setTimeout(() => reject(new Error("request timeout exceeded")), 100),
          ),
        ]),
      ).rejects.toThrow("HELLO 3 timed out");
    } finally {
      await connector.close();
      await handshake.catch(() => undefined);
    }
  });
});

describe("ElastiCacheIntegrationsConnector initialization timeout", () => {
  it("uses the connection timeout for aws.config before the connection is up", async () => {
    const cache = await startCache({ failure: "hang", failureCommand: "aws.config" });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      requestTimeout: 5_000,
      connectionTimeout: 25,
    });
    await connector.connect();

    try {
      await expect(
        Promise.race([
          connector.execute("aws.config", Buffer.from("{}")),
          new Promise<never>((_, reject) =>
            setTimeout(() => reject(new Error("config timeout exceeded")), 100),
          ),
        ]),
      ).rejects.toThrow("request timed out after 25ms");
    } finally {
      await connector.close();
    }
  });
});

describe("ElastiCacheIntegrationsConnector live-connection timeout", () => {
  it("uses the request timeout for an aws.config refresh once the connection is up", async () => {
    const cache = await startCache({ failure: "hang", failureCommand: "aws.config" });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      requestTimeout: 25,
      connectionTimeout: 5_000,
    });
    await connector.connect();
    connector.markReady();

    try {
      await expect(
        Promise.race([
          connector.execute("aws.config"),
          new Promise<never>((_, reject) =>
            setTimeout(() => reject(new Error("refresh timeout exceeded")), 100),
          ),
        ]),
      ).rejects.toThrow("request timed out after 25ms");
    } finally {
      await connector.close();
    }
  });
});

describe("ElastiCacheIntegrationsConnector", () => {
  it("defaults the request timeout to five seconds", () => {
    const connector = new ElastiCacheIntegrationsConnector("127.0.0.1", 1, { tls: false });

    expect((connector as unknown as { requestTimeout: number }).requestTimeout).toBe(5_000);
  });

  it("defaults the connection timeout to five seconds", () => {
    const connector = new ElastiCacheIntegrationsConnector("127.0.0.1", 1, { tls: false });

    expect((connector as unknown as { connectionTimeout: number }).connectionTimeout).toBe(5_000);
  });

  it("rejects use before connect", async () => {
    const connector = new ElastiCacheIntegrationsConnector("127.0.0.1", 1, { tls: false });

    await expect(connector.execute("aws.config", Buffer.from("{}"))).rejects.toBeInstanceOf(
      ElastiCacheIntegrationsError,
    );
  });

  it("does not resurrect a connection closed during connect", async () => {
    const cache = await startCache();
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, { tls: false });
    const connecting = connector.connect();

    await connector.close();

    await expect(connecting).rejects.toThrow("closed during connect()");
  });

  it("rejects a concurrent connection attempt", async () => {
    const cache = await startCache();
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, { tls: false });

    const first = connector.connect();
    await expect(connector.connect()).rejects.toThrow("already connecting");
    await first;
    await connector.close();
  });

  it("connects over plaintext and preserves raw protocol replies", async () => {
    const cache = await startCache({
      responseBody: Buffer.from('{"ok":1}'),
      responseHeaders: "content-type:application/json",
    });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, { tls: false });

    await connector.connect();
    await expect(connector.execute("aws.config", Buffer.from("{}"))).resolves.toEqual(
      Buffer.from(JSON.stringify({ version: "1.0", refresh_interval: 60, predicates: [] })),
    );
    await expect(
      connector.execute(
        "aws.request",
        Buffer.from("POST"),
        Buffer.from("https://x/"),
        Buffer.alloc(0),
        Buffer.from("body"),
        Buffer.from("service=s&op=o"),
      ),
    ).resolves.toEqual([
      200,
      Buffer.from("content-type:application/json"),
      Buffer.from('{"ok":1}'),
    ]);

    await connector.close();
  });

  it("round-trips a RESP3 null reply over the socket", async () => {
    const cache = await startCache();
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, { tls: false });

    await connector.connect();
    // A bare aws.config makes the mock send the literal `_\r\n` frame.
    await expect(connector.execute("aws.config")).resolves.toBeNull();

    await connector.close();
  });

  it("correlates concurrent requests by FIFO wire order", async () => {
    const cache = await startCache({
      responseFn: (request) => {
        const body = request.body;
        return {
          toBytes: () =>
            Buffer.concat([
              Buffer.from("*3\r\n:200\r\n"),
              Buffer.from("$0\r\n\r\n"),
              Buffer.from(`$${body.length}\r\n`),
              body,
              Buffer.from("\r\n"),
            ]),
        };
      },
    });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, { tls: false });
    await connector.connect();

    const results = await Promise.all(
      Array.from({ length: 8 }, (_, index) =>
        connector.execute(
          "aws.request",
          Buffer.from("POST"),
          Buffer.from("https://x/"),
          Buffer.alloc(0),
          Buffer.from(`token-${index}`),
          Buffer.from("service=s&op=o"),
        ),
      ),
    );

    expect(results.map((result) => (result as unknown[])[2])).toEqual(
      Array.from({ length: 8 }, (_, index) => Buffer.from(`token-${index}`)),
    );
    await connector.close();
  });

  it("serves replies that arrived while the event loop was blocked", async () => {
    const cache = await startCache({
      responseFn: ({ body }) => {
        if (body.toString() === "second") {
          // The mock writes the reply before this callback, which runs before the client reads it.
          process.nextTick(() => {
            const end = performance.now() + 300;
            while (performance.now() < end) {
              // Simulate synchronous application work past the request timeout.
            }
          });
        }
        return Reply.ok(200, "content-type:application/octet-stream", body);
      },
    });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      requestTimeout: 100,
    });
    await connector.connect();

    try {
      const bodies = await Promise.all(
        ["first", "second"].map(async (body) => {
          const reply = await connector.execute("aws.request", ...requestArgs(body));
          return (reply as unknown[])[2];
        }),
      );
      expect(bodies).toEqual([Buffer.from("first"), Buffer.from("second")]);
    } finally {
      await connector.close();
    }
  });

  it("resolves a later FIFO response before the deferred request push", async () => {
    let requestCount = 0;
    const cache = await startCache({
      responseFn: (request) => {
        requestCount += 1;
        if (requestCount === 1) return Reply.requestId(42);
        return Reply.ok(200, "content-type:application/octet-stream", request.body);
      },
    });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      requestTimeout: 250,
    });
    await connector.connect();

    let firstSettled = false;
    const first = connector.execute("aws.request", ...requestArgs("first"));
    void first.then(
      () => {
        firstSettled = true;
      },
      () => {
        firstSettled = true;
      },
    );
    await vi.waitFor(() => expect(cache.requests).toHaveLength(1));

    const second = connector.execute("aws.request", ...requestArgs("second"));
    const secondResult = await second;
    expect(secondResult).toEqual([
      200,
      Buffer.from("content-type:application/octet-stream"),
      Buffer.from("second"),
    ]);
    expect(firstSettled).toBe(false);

    cache.sendPush(
      42,
      Reply.ok(200, "content-type:application/octet-stream", Buffer.from("first")),
    );
    await expect(first).resolves.toEqual([
      200,
      Buffer.from("content-type:application/octet-stream"),
      Buffer.from("first"),
    ]);
    await connector.close();
  });

  it.each([42, 9_007_199_254_740_993n])(
    "resolves an immediate request-id reply followed by a response push for id %s",
    async (requestId) => {
      const cache = await startCache({
        responseFn: () => Reply.asyncResponse(requestId, Reply.ok()),
      });
      const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
        tls: false,
      });
      await connector.connect();

      await expect(connector.execute("aws.request", ...requestArgs("body"))).resolves.toEqual([
        200,
        Buffer.from("content-type:application/x-amz-json-1.0"),
        Buffer.from('{"Item": {}}'),
      ]);
      await connector.close();
    },
  );

  it("resolves a deferred request via a push kind encoded as a simple string", async () => {
    let requestCount = 0;
    const cache = await startCache({
      responseFn: (request) => {
        requestCount += 1;
        if (requestCount === 1) return Reply.requestId(42);
        return Reply.ok(200, "content-type:application/octet-stream", request.body);
      },
    });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, { tls: false });
    await connector.connect();

    const deferred = connector.execute("aws.request", ...requestArgs("deferred"));
    await vi.waitFor(() => expect(cache.requests).toHaveLength(1));

    cache.sendPush(
      42,
      Reply.ok(200, "content-type:application/octet-stream", Buffer.from("deferred")),
      Buffer.from("aws.response", "ascii"),
      "simple",
    );
    await expect(deferred).resolves.toEqual([
      200,
      Buffer.from("content-type:application/octet-stream"),
      Buffer.from("deferred"),
    ]);
    await connector.close();
  });

  it("keeps a request-id-shaped reply positional for a non-request command", async () => {
    const cache = await startCache({ helloResponse: Reply.requestId(42) });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      connectionTimeout: 100,
    });
    await connector.connect();

    await expect(
      connector.execute(
        "HELLO",
        Buffer.from("3"),
        Buffer.from("AUTH"),
        Buffer.from("test-user"),
        Buffer.from("test-token"),
      ),
    ).resolves.toBe("42");
    await connector.close();
  });

  it("passes a RespError in a response push through the normal parser path", async () => {
    const cache = await startCache({
      responseFn: () => Reply.asyncResponse(42, Reply.error("ERR", "boom")),
    });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, { tls: false });
    await connector.connect();

    const pushedError = await connector.execute("aws.request", ...requestArgs("body"));
    const expectedError = new RespError("ERR", "boom");

    expect(pushedError).toEqual(expectedError);
    expect(() => parseRequestResponse(expectedError)).toThrow("aws.request failed: ERR boom");
    expect(() => parseRequestResponse(pushedError)).toThrow("aws.request failed: ERR boom");
    await connector.close();
  });

  it("drops response pushes for unknown ids while keeping the connection usable", async () => {
    let requestCount = 0;
    const cache = await startCache({
      responseFn: (request) => {
        requestCount += 1;
        if (requestCount === 1) return Reply.requestId(42);
        return Reply.ok(200, "content-type:application/octet-stream", request.body);
      },
    });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, { tls: false });
    await connector.connect();

    const first = connector.execute("aws.request", ...requestArgs("first"));
    await vi.waitFor(() => expect(cache.requests).toHaveLength(1));
    cache.sendPush(999, Reply.ok(), Buffer.from("aws.response"));

    await expect(connector.execute("aws.request", ...requestArgs("second"))).resolves.toEqual([
      200,
      Buffer.from("content-type:application/octet-stream"),
      Buffer.from("second"),
    ]);

    cache.sendPush(
      42,
      Reply.ok(200, "content-type:application/octet-stream", Buffer.from("first")),
    );
    await expect(first).resolves.toEqual([
      200,
      Buffer.from("content-type:application/octet-stream"),
      Buffer.from("first"),
    ]);
    await connector.close();
  });

  it.each([
    [">0\r\n", "empty payload"],
    [">3\r\n:123\r\n:42\r\n$1\r\nx\r\n", "non-bytes kind"],
    [">2\r\n$12\r\naws.response\r\n:42\r\n", "wrong arity"],
    [">3\r\n$12\r\naws.response\r\n:42\r\n$1\r\nx\r\n", "integer id is no longer accepted"],
    [">3\r\n$10\r\nother.kind\r\n$2\r\n42\r\n$1\r\nx\r\n", "unknown push kind"],
    [">3\r\n$12\r\naws.response\r\n$1\r\n\xff\r\n$1\r\nx\r\n", "invalid UTF-8 id"],
  ])("kills the connection on a malformed push: %s (%s)", async (frame) => {
    // latin1 so a raw invalid-UTF-8 byte (\xff) in a table entry round-trips as
    // that exact byte rather than being re-encoded as multi-byte UTF-8.
    const cache = await startCache({ response: new Reply(Buffer.from(frame, "latin1")) });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, { tls: false });
    await connector.connect();

    try {
      const failure = await connector
        .execute("aws.request", ...requestArgs("malformed"))
        .catch((error: unknown) => error);
      expect(failure).toBeInstanceOf(ElastiCacheIntegrationsConnectionLost);
      expect((failure as Error).cause).toBeInstanceOf(ElastiCacheIntegrationsProtocolError);
      await expect(
        connector.execute("aws.request", ...requestArgs("after-failure")),
      ).rejects.toBeInstanceOf(ElastiCacheIntegrationsConnectionLost);
    } finally {
      await connector.close();
    }
  });

  it("deeply nested reply fails caller as connection lost", async () => {
    const frame = Buffer.from(`${"*1\r\n".repeat(5_000)}:1\r\n`);
    const cache = await startCache({ response: new Reply(frame) });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, { tls: false });
    await connector.connect();

    try {
      const failure = await connector
        .execute("aws.request", ...requestArgs("deep"))
        .catch((error: unknown) => error);
      expect(failure).toBeInstanceOf(ElastiCacheIntegrationsConnectionLost);
      expect((failure as Error).cause).toBeInstanceOf(ElastiCacheIntegrationsProtocolError);
      expect(((failure as Error).cause as Error).message).toBe("RESP nesting exceeds 100 levels");
      await expect(
        connector.execute("aws.request", ...requestArgs("after-failure")),
      ).rejects.toBeInstanceOf(ElastiCacheIntegrationsConnectionLost);
    } finally {
      await connector.close();
    }
  });

  it("preserves the connection when a deferred request times out", async () => {
    let requestCount = 0;
    const cache = await startCache({
      responseFn: (request) => {
        requestCount += 1;
        if (requestCount === 1) return Reply.requestId(42);
        return Reply.ok(200, "content-type:application/octet-stream", request.body);
      },
    });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      requestTimeout: 100,
    });
    await connector.connect();

    const deferred = connector.execute("aws.request", ...requestArgs("deferred"));
    const deferredExpectation = expect(deferred).rejects.toThrow("async request timed out");
    await vi.waitFor(() => expect(cache.requests).toHaveLength(1));
    await deferredExpectation;

    await expect(
      connector.execute("aws.request", ...requestArgs("after-timeout")),
    ).resolves.toEqual([
      200,
      Buffer.from("content-type:application/octet-stream"),
      Buffer.from("after-timeout"),
    ]);

    cache.sendPush(42, Reply.ok(), Buffer.from("aws.response"));
    await expect(connector.execute("aws.request", ...requestArgs("still-usable"))).resolves.toEqual(
      [200, Buffer.from("content-type:application/octet-stream"), Buffer.from("still-usable")],
    );
    await connector.close();
  });

  it("queues each frame before execute returns control to the caller", async () => {
    const cache = await startCache();
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, { tls: false });
    await connector.connect();
    const socket = (connector as unknown as { socket: Socket }).socket;
    const write = vi.spyOn(socket, "write");

    const response = connector.execute("aws.config", Buffer.from("{}"));
    const synchronousWriteCount = write.mock.calls.length;

    await expect(response).resolves.toBeInstanceOf(Buffer);
    await connector.close();
    expect(synchronousWriteCount).toBe(1);
  });

  it("waits for pending capacity instead of failing excess requests", async () => {
    let requestNumber = 0;
    const cache = await startCache({
      responseFn: () => (++requestNumber === 1 ? Reply.requestId(42) : Reply.ok()),
    });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      maxPending: 1,
      requestTimeout: 2_000,
    });
    await connector.connect();

    const first = connector.execute("aws.request", ...requestArgs("first"));
    await vi.waitFor(() => expect(cache.requests).toHaveLength(1));
    const second = connector.execute("aws.request", ...requestArgs("second"));
    await new Promise((resolve) => setTimeout(resolve, 25));

    expect(cache.requests).toHaveLength(1);
    cache.sendPush(42);
    await expect(first).resolves.toEqual([
      200,
      Buffer.from("content-type:application/x-amz-json-1.0"),
      Buffer.from('{"Item": {}}'),
    ]);
    await expect(second).resolves.toEqual([
      200,
      Buffer.from("content-type:application/x-amz-json-1.0"),
      Buffer.from('{"Item": {}}'),
    ]);
    expect(cache.requests).toHaveLength(2);
    await connector.close();
  });

  it("counts requests holding a slot and requests waiting for one", async () => {
    let requestNumber = 0;
    const cache = await startCache({
      responseFn: () => (++requestNumber === 1 ? Reply.requestId(42) : Reply.ok()),
    });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      maxPending: 1,
      requestTimeout: 2_000,
    });
    await connector.connect();
    expect([connector.inFlight, connector.isSaturated]).toEqual([0, false]);

    const first = connector.execute("aws.request", ...requestArgs("first"));
    await vi.waitFor(() => expect(cache.requests).toHaveLength(1));
    expect([connector.inFlight, connector.isSaturated]).toEqual([1, true]);

    const second = connector.execute("aws.request", ...requestArgs("second"));
    await vi.waitFor(() => expect(connector.inFlight).toBe(2));

    cache.sendPush(42);
    await first;
    await second;
    await vi.waitFor(() => expect(connector.inFlight).toBe(0));
    expect(connector.isSaturated).toBe(false);
    await connector.close();
  });

  it("does not count a request that gave up waiting for capacity", async () => {
    const cache = await startCache({ responseFn: () => Reply.requestId(42) });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      maxPending: 1,
      requestTimeout: 2_000,
    });
    await connector.connect();

    const first = connector.execute("aws.request", ...requestArgs("first"));
    first.catch(() => undefined);
    await vi.waitFor(() => expect(cache.requests).toHaveLength(1));
    const second = connector.execute("aws.request", ...requestArgs("second"));
    second.catch(() => undefined);
    await vi.waitFor(() => expect(connector.inFlight).toBe(2));

    await expect(second).rejects.toBeInstanceOf(ElastiCacheIntegrationsRequestNotSent);
    expect(connector.inFlight).toBe(1);
    await connector.close();
  });

  it("does not send after admission consumes the request budget", async () => {
    let requestNumber = 0;
    const cache = await startCache({
      responseFn: () => (++requestNumber === 1 ? Reply.requestId(42) : Reply.ok()),
    });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      maxPending: 1,
      requestTimeout: 2_000,
    });
    await connector.connect();

    const first = connector.execute("aws.request", ...requestArgs("first"));
    await vi.waitFor(() => expect(cache.requests).toHaveLength(1));

    let now = 1_000;
    const nowSpy = vi.spyOn(Date, "now").mockImplementation(() => now);
    try {
      const second = connector.execute("aws.request", ...requestArgs("second"));
      now = 2_500;
      cache.sendPush(42);

      await expect(first).resolves.toEqual([
        200,
        Buffer.from("content-type:application/x-amz-json-1.0"),
        Buffer.from('{"Item": {}}'),
      ]);
      await expect(second).rejects.toBeInstanceOf(ElastiCacheIntegrationsRequestNotSent);
      expect(cache.requests).toHaveLength(1);
      expect(connector.isReady).toBe(true);
    } finally {
      nowSpy.mockRestore();
    }

    await expect(connector.execute("aws.request", ...requestArgs("third"))).resolves.toEqual([
      200,
      Buffer.from("content-type:application/x-amz-json-1.0"),
      Buffer.from('{"Item": {}}'),
    ]);
    await connector.close();
  });

  it("times out and tears down when socket backpressure never clears", async () => {
    const cache = await startCache();
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      requestTimeout: 25,
    });
    await connector.connect();
    const socket = (connector as unknown as { socket: Socket }).socket;
    vi.spyOn(socket, "write").mockReturnValue(false);

    await expect(connector.execute("aws.config", Buffer.from("{}"))).rejects.toThrow(
      "send timed out after 25ms",
    );
    expect(socket.destroyed).toBe(true);
    await connector.close();
  });

  it("fails pending requests when a later send backpressure timeout tears down the connection", async () => {
    const cache = await startCache({ failure: "hang", failureCommand: "aws.config" });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      requestTimeout: 25, // limits send/drain wait here
      connectionTimeout: 5_000, // limits config request wait
    });
    await connector.connect();

    const pendingRequest = connector.execute("aws.config", Buffer.from("{}")); // on config request wait
    await vi.waitFor(() => {
      expect(cache.cacheCommandLog).toContain("aws.config");
    });

    const socket = (connector as unknown as { socket: Socket }).socket;
    vi.spyOn(socket, "write").mockReturnValue(false);
    const timedOutRequest = connector.execute("aws.config", Buffer.from("{}")); // on send/drain wait

    await expect(pendingRequest).rejects.toBeInstanceOf(ElastiCacheIntegrationsConnectionLost);
    await expect(timedOutRequest).rejects.toThrow("send timed out after 25ms");
    await expect(connector.execute("aws.config", Buffer.from("{}"))).rejects.toBeInstanceOf(
      ElastiCacheIntegrationsConnectionLost,
    );
    await connector.close();
  });

  it("fully tears down after a synchronous send failure", async () => {
    const cache = await startCache();
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, { tls: false });
    await connector.connect();
    const socket = (connector as unknown as { socket: Socket }).socket;
    vi.spyOn(socket, "write").mockImplementation(() => {
      throw new Error("write failed");
    });

    await expect(connector.execute("aws.config", Buffer.from("{}"))).rejects.toBeInstanceOf(
      ElastiCacheIntegrationsConnectionLost,
    );
    expect((connector as unknown as { socket?: unknown }).socket).toBeUndefined();
    await connector.close();
  });

  it("negotiates RESP3 and carries credentials in one HELLO command", async () => {
    const cache = await startCache();
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      authProvider: async () => ["test-user", "test-token"],
    });

    await connector.connect();
    await connector.handshake();

    expect(cache.cacheCommandLog).toEqual(["hello"]);
    expect(cache.receivedCommands[0]).toEqual([
      Buffer.from("HELLO"),
      Buffer.from("3"),
      Buffer.from("AUTH"),
      Buffer.from("test-user"),
      Buffer.from("test-token"),
    ]);
    await connector.close();
  });

  it("re-authenticates a ready connection with plain AUTH and fresh credentials", async () => {
    const cache = await startCache();
    const authProvider = vi
      .fn<() => [string, string]>()
      .mockReturnValueOnce(["test-user", "initial-token"])
      .mockReturnValueOnce(["test-user", "fresh-token"]);
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      authProvider,
    });

    await connector.connect();
    await connector.handshake();
    await connector.reauthenticate();

    expect(cache.cacheCommandLog).toEqual(["hello", "auth"]);
    expect(cache.receivedCommands[1]).toEqual([
      Buffer.from("AUTH"),
      Buffer.from("test-user"),
      Buffer.from("fresh-token"),
    ]);
    expect(connector.isReady).toBe(true);
    await connector.close();
  });

  it("keeps the last valid connection open after a re-AUTH rejection", async () => {
    const cache = await startCache();
    const authProvider = Object.assign(() => ["test-user", "test-token"] as [string, string], {
      refreshAuth: vi.fn(async () => ["test-user", "replacement-token"] as [string, string]),
    });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      authProvider,
    });

    await connector.connect();
    await connector.handshake();
    cache.setAuthResponse(Reply.error("WRONGPASS", "bad token"));

    await expect(connector.reauthenticate()).rejects.toThrow("IAM AUTH rejected: WRONGPASS");
    expect(authProvider.refreshAuth).toHaveBeenCalledOnce();
    expect(connector.isReady).toBe(true);
    await expect(connector.execute("aws.config")).resolves.toBeNull();
    await connector.close();
  });

  it("closes after an unexpected re-AUTH reply without exposing its value", async () => {
    const cache = await startCache();
    const authProvider = Object.assign(() => ["test-user", "test-token"] as [string, string], {
      refreshAuth: vi.fn(),
    });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      authProvider,
    });

    await connector.connect();
    await connector.handshake();
    cache.setAuthResponse(new Reply(Buffer.from("$15\r\nsecret-response\r\n")));

    const error = await connector.reauthenticate().catch((failure: unknown) => failure);
    expect(error).toBeInstanceOf(Error);
    expect((error as Error).message).toContain("Buffer");
    expect((error as Error).message).not.toContain("secret-response");
    expect(connector.isDead).toBe(true);
    expect(authProvider.refreshAuth).not.toHaveBeenCalled();
    await connector.close();
  });

  it("uses the request timeout for re-AUTH and closes after a timeout", async () => {
    const cache = await startCache({ failure: "hang", failureCommand: "auth" });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      connectionTimeout: 5_000,
      requestTimeout: 25,
      authProvider: () => ["test-user", "test-token"],
    });

    await connector.connect();
    await connector.handshake();
    connector.markReady();
    await expect(connector.reauthenticate()).rejects.toThrow("IAM AUTH timed out");
    expect(connector.isDead).toBe(true);
    await connector.close();
  });

  it("requires an auth provider for the HELLO handshake", async () => {
    const connector = new ElastiCacheIntegrationsConnector("host", 6379, { tls: false });

    await expect(connector.handshake()).rejects.toThrow(
      "ElastiCacheIntegrationsConnector requires an auth provider to handshake",
    );
  });

  it("does not accept a bulk string as HELLO success", async () => {
    const cache = await startCache({
      helloResponse: new Reply(Buffer.from("$2\r\nOK\r\n")),
    });
    const authProvider = Object.assign(() => ["test-user", "test-token"] as [string, string], {
      refreshAuth: vi.fn(),
    });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      authProvider,
    });

    await connector.connect();
    await expect(connector.handshake()).rejects.toThrow(
      "HELLO 3 failed: expected a map reply, got bulk string",
    );
    expect(authProvider.refreshAuth).not.toHaveBeenCalled();
    await connector.close();
  });

  it.each([
    Buffer.from("%1\r\n$5\r\nproto\r\n:2\r\n"),
    Buffer.from("%1\r\n$6\r\nserver\r\n$6\r\nvalkey\r\n"),
  ])("makes the connection unusable when HELLO does not confirm RESP3", async (helloReply) => {
    const cache = await startCache({
      helloResponse: new Reply(helloReply),
    });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      authProvider: () => ["test-user", "test-token"],
    });

    await connector.connect();
    await expect(connector.handshake()).rejects.toThrow(
      "HELLO 3 failed: reply did not report proto 3",
    );
    await expect(connector.execute("aws.config", Buffer.from("{}"))).rejects.toBeInstanceOf(
      ElastiCacheIntegrationsConnectionLost,
    );
  });

  it("reports a connection drop during HELLO as a handshake failure", async () => {
    const cache = await startCache({ failure: "drop", failureCommand: "hello" });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      authProvider: () => ["test-user", "test-token"],
    });

    await connector.connect();
    await expect(connector.handshake()).rejects.toThrow("HELLO 3 failed: connection lost");
    expect(connector.isDead).toBe(true);
  });

  it("makes the connection unusable when HELLO is rejected", async () => {
    const cache = await startCache({
      helloResponse: Reply.error("invalid-iam-credentials", "nope"),
    });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      authProvider: () => ["test-user", "test-token"],
    });

    await connector.connect();
    await expect(connector.handshake()).rejects.toThrow(
      "HELLO 3 rejected: invalid-iam-credentials",
    );
    await expect(connector.execute("aws.config", Buffer.from("{}"))).rejects.toBeInstanceOf(
      ElastiCacheIntegrationsConnectionLost,
    );
  });

  it.each([
    ["WRONGPASS", ElastiCacheIntegrationsAuthError, 1],
    ["NOPROTO", ElastiCacheIntegrationsConnectionError, 0],
  ] as const)(
    "maps a %s HELLO rejection to its error type and refreshes credentials only for it",
    async (code, errorType, refreshes) => {
      const cache = await startCache({ helloResponse: Reply.error(code, "rejected") });
      const authProvider = Object.assign(() => ["test-user", "cached-token"] as [string, string], {
        refreshAuth: vi.fn(async () => ["test-user", "replacement-token"] as [string, string]),
      });
      const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
        tls: false,
        authProvider,
      });

      await connector.connect();
      const error: unknown = await connector.handshake().catch((failure: unknown) => failure);
      expect(error).toBeInstanceOf(errorType);
      expect(error instanceof ElastiCacheIntegrationsAuthError).toBe(refreshes === 1);
      expect(authProvider.refreshAuth).toHaveBeenCalledTimes(refreshes);
      await connector.close();
    },
  );

  it("invalidates managed credentials after HELLO rejection", async () => {
    const cache = await startCache({
      helloResponse: Reply.error("invalid-iam-credentials", "nope"),
    });
    const authProvider = Object.assign(() => ["test-user", "cached-token"] as [string, string], {
      refreshAuth: vi.fn(async () => ["test-user", "replacement-token"] as [string, string]),
    });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      authProvider,
    });

    await connector.connect();
    await expect(connector.handshake()).rejects.toThrow(
      "HELLO 3 rejected: invalid-iam-credentials",
    );
    expect(authProvider.refreshAuth).toHaveBeenCalledOnce();
    await connector.close();
  });

  it("preserves an object auth provider receiver while invalidating credentials", async () => {
    const cache = await startCache({
      helloResponse: Reply.error("invalid-iam-credentials", "nope"),
    });
    class StatefulAuthProvider {
      refreshed = false;

      getAuth(): [string, string] {
        return ["test-user", "cached-token"];
      }

      refreshAuth(): [string, string] {
        this.refreshed = true;
        return ["test-user", "replacement-token"];
      }
    }
    const authProvider = new StatefulAuthProvider();
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      authProvider,
    });

    await connector.connect();
    await expect(connector.handshake()).rejects.toThrow(
      "HELLO 3 rejected: invalid-iam-credentials",
    );
    expect(authProvider.refreshed).toBe(true);
    await connector.close();
  });

  it("times out a request and makes the connection unusable", async () => {
    const cache = await startCache({ failure: "hang" });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      requestTimeout: 25,
    });
    await connector.connect();

    await expect(
      connector.execute(
        "aws.request",
        Buffer.from("POST"),
        Buffer.from("https://x/"),
        Buffer.alloc(0),
        Buffer.from("body"),
        Buffer.from("service=s&op=o"),
      ),
    ).rejects.toBeInstanceOf(ElastiCacheIntegrationsTimeoutError);
    await expect(connector.execute("aws.config", Buffer.from("{}"))).rejects.toBeInstanceOf(
      ElastiCacheIntegrationsConnectionLost,
    );
  });

  it("rejects responses larger than the configured maximum", async () => {
    const cache = await startCache({ responseBody: Buffer.alloc(2_048) });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      maxResponseSize: 1_024,
    });
    await connector.connect();

    const failure = await connector
      .execute(
        "aws.request",
        Buffer.from("POST"),
        Buffer.from("https://x/"),
        Buffer.alloc(0),
        Buffer.from("body"),
        Buffer.from("service=s&op=o"),
      )
      .catch((error: unknown) => error);
    expect(failure).toBeInstanceOf(ElastiCacheIntegrationsConnectionLost);
    expect((failure as Error).cause).toBeInstanceOf(ElastiCacheIntegrationsProtocolError);
    expect(((failure as Error).cause as Error).message).toContain("maximum response size");
    await expect(connector.execute("aws.config", Buffer.from("{}"))).rejects.toBeInstanceOf(
      ElastiCacheIntegrationsConnectionLost,
    );
  });

  it("fails pending requests promptly when closed", async () => {
    const cache = await startCache({ failure: "hang" });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      requestTimeout: 5_000,
    });
    await connector.connect();

    const request = connector.execute(
      "aws.request",
      Buffer.from("POST"),
      Buffer.from("https://x/"),
      Buffer.alloc(0),
      Buffer.from("body"),
      Buffer.from("service=s&op=o"),
    );
    const settled = request.then(
      (value) => ({ value }),
      (error: unknown) => ({ error }),
    );
    await new Promise((resolve) => setTimeout(resolve, 10));
    await connector.close();

    await expect(settled).resolves.toEqual({
      error: expect.any(ElastiCacheIntegrationsConnectionLost),
    });
    await connector.close();
  });

  it("forgets the socket reference after close", async () => {
    const cache = await startCache();
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, { tls: false });
    await connector.connect();

    await connector.close();

    expect((connector as unknown as { socket?: unknown }).socket).toBeUndefined();
    expect((connector as unknown as { readerTask?: unknown }).readerTask).toBeUndefined();
  });

  it("destroy immediately closes the socket and fails pending requests", async () => {
    const cache = await startCache({ failure: "hang" });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      requestTimeout: 5_000,
    });
    await connector.connect();

    const request = connector.execute(
      "aws.request",
      Buffer.from("POST"),
      Buffer.from("https://x/"),
      Buffer.alloc(0),
      Buffer.from("body"),
      Buffer.from("service=s&op=o"),
    );
    await new Promise((resolve) => setTimeout(resolve, 10));
    const rejection = expect(request).rejects.toBeInstanceOf(ElastiCacheIntegrationsConnectionLost);
    connector.destroy();

    await rejection;
    await expect(connector.execute("aws.config", Buffer.from("{}"))).rejects.toBeInstanceOf(
      ElastiCacheIntegrationsConnectionLost,
    );
    connector.destroy();
    await connector.close();
  });

  it("notifies its owner exactly once when closed", async () => {
    const cache = await startCache();
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, { tls: false });
    const onDisconnect = vi.fn();
    connector.onDisconnect = onDisconnect;
    await connector.connect();

    connector.destroy();
    await connector.close();
    connector.destroy();

    expect(onDisconnect).toHaveBeenCalledOnce();
  });

  it("keeps close awaitable after destroy until the reader settles", async () => {
    const connector = new ElastiCacheIntegrationsConnector("127.0.0.1", 1, { tls: false });
    let settleReader!: () => void;
    const readerTask = new Promise<void>((resolve) => {
      settleReader = resolve;
    });
    (connector as unknown as { readerTask: Promise<void> | undefined }).readerTask = readerTask;

    connector.destroy();
    const closing = connector.close();

    await expect(
      Promise.race([
        closing.then(() => "closed"),
        new Promise<string>((resolve) => setTimeout(() => resolve("pending"), 10)),
      ]),
    ).resolves.toBe("pending");

    settleReader();
    await expect(closing).resolves.toBeUndefined();
    expect(
      (connector as unknown as { readerTask: Promise<void> | undefined }).readerTask,
    ).toBeUndefined();
  });

  it("releases the reader completion after destroy-only teardown settles", async () => {
    const cache = await startCache();
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, { tls: false });
    await connector.connect();
    const readerTask = (connector as unknown as { readerTask: Promise<void> | undefined })
      .readerTask;

    connector.destroy();

    await expect(readerTask).resolves.toBeUndefined();
    expect(
      (connector as unknown as { readerTask: Promise<void> | undefined }).readerTask,
    ).toBeUndefined();
  });

  it("fails pending requests when the peer drops the connection", async () => {
    const cache = await startCache({ failure: "drop" });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      requestTimeout: 5_000,
    });
    await connector.connect();

    const request = connector.execute(
      "aws.request",
      Buffer.from("POST"),
      Buffer.from("https://x/"),
      Buffer.alloc(0),
      Buffer.from("body"),
      Buffer.from("service=s&op=o"),
    );
    await expect(request).rejects.toBeInstanceOf(ElastiCacheIntegrationsConnectionLost);
    await expect(connector.execute("aws.config", Buffer.from("{}"))).rejects.toBeInstanceOf(
      ElastiCacheIntegrationsConnectionLost,
    );
  });

  it("verifies TLS with the supplied CA certificate", async () => {
    const cache = await startCache({ tls: true });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      caCerts: readFileSync(certPath),
    });

    await connector.connect();
    await expect(connector.execute("aws.config", Buffer.from("{}"))).resolves.toBeInstanceOf(
      Buffer,
    );
    await connector.close();
  });

  it("rejects an untrusted TLS certificate", async () => {
    const cache = await startCache({ tls: true });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!);

    await expect(connector.connect()).rejects.toBeInstanceOf(
      ElastiCacheIntegrationsConnectionError,
    );
    await connector.close();
  });

  // These two run in this order deliberately, and together they pin the bug: the warning
  // latches once per process, so a connector that never performs an unverified handshake must
  // leave the latch alone. If the first test consumed it, the second would be silent.
  it("does not warn when TLS is off and verification is moot", async () => {
    const cache = await startCache();
    const emitWarning = vi.spyOn(process, "emitWarning").mockImplementation(() => {});
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      tls: false,
      verify: false,
    });

    try {
      await connector.connect();
      expect(emitWarning).not.toHaveBeenCalled();
    } finally {
      emitWarning.mockRestore();
      await connector.close();
    }
  });

  it("warns on the first handshake that waives verification", async () => {
    const cache = await startCache({ tls: true });
    const emitWarning = vi.spyOn(process, "emitWarning").mockImplementation(() => {});
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      verify: false,
    });

    try {
      await connector.connect();
      expect(emitWarning).toHaveBeenCalledWith(
        expect.stringContaining("verify: false"),
        "ElastiCacheIntegrationsInsecureTlsWarning",
      );
    } finally {
      emitWarning.mockRestore();
      await connector.close();
    }
  });

  it("connects to an untrusted TLS certificate when verify is false", async () => {
    const cache = await startCache({ tls: true });
    // Same server and same absent CA as the test above, so the flag is the only difference.
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      verify: false,
    });

    await connector.connect();
    await expect(connector.execute("aws.config", Buffer.from("{}"))).resolves.toBeInstanceOf(
      Buffer,
    );
    await connector.close();
  });

  it("still rejects an untrusted TLS certificate when verify is true", async () => {
    const cache = await startCache({ tls: true });
    const connector = new ElastiCacheIntegrationsConnector(cache.host, cache.port!, {
      verify: true,
    });

    await expect(connector.connect()).rejects.toBeInstanceOf(
      ElastiCacheIntegrationsConnectionError,
    );
    await connector.close();
  });

  it("binds the SNI test server so another loopback listener cannot share its port", async () => {
    // The SNI test connects to "localhost". If another process could listen on the same address
    // and port, the client would reach that process instead of this server (issue #97).
    const { address } = await lookup("localhost");
    const server = await startSniServer(address);
    const other = createServer();

    try {
      await expect(
        new Promise<void>((resolve, reject) => {
          other.once("error", reject);
          other.listen(server.port, address, resolve);
        }),
      ).rejects.toMatchObject({ code: "EADDRINUSE" });
    } finally {
      other.close(() => {});
      await server.stop();
    }
  });

  it("sends SNI and verifies the certificate for a DNS host", async () => {
    // Bind the address "localhost" resolves to first, which is where the connector connects first.
    const server = await startSniServer((await lookup("localhost")).address);
    const connector = new ElastiCacheIntegrationsConnector("localhost", server.port, {
      caCerts: readFileSync(certPath),
    });

    try {
      await connector.connect();
      await vi.waitFor(() => expect(server.servernames).toEqual(["localhost"]));
    } finally {
      await connector.close();
      await server.stop();
    }
  });

  it("omits SNI for an IPv6 host", async () => {
    const server = await startSniServer("::1");
    // The fixture certificate has no ::1 SAN, so only the handshake and SNI are under test.
    const connector = new ElastiCacheIntegrationsConnector("::1", server.port, {
      verify: false,
    });
    const emitWarning = vi.spyOn(process, "emitWarning").mockImplementation(() => {});

    try {
      await connector.connect();
      await vi.waitFor(() => expect(server.servernames).toEqual([false]));
    } finally {
      emitWarning.mockRestore();
      await connector.close();
      await server.stop();
    }
  });

  it("cleans up a TLS handshake timeout without an unhandled socket error", async () => {
    const sockets = new Set<Socket>();
    const server = createServer((socket) => {
      sockets.add(socket);
      socket.once("close", () => sockets.delete(socket));
    });
    await new Promise<void>((resolve, reject) => {
      server.once("error", reject);
      server.listen(0, "127.0.0.1", () => {
        server.off("error", reject);
        resolve();
      });
    });

    const address = server.address();
    if (!address || typeof address === "string") {
      server.close();
      throw new Error("test server did not bind");
    }

    const connector = new ElastiCacheIntegrationsConnector("127.0.0.1", address.port, {
      connectionTimeout: 25,
    });
    try {
      await expect(connector.connect()).rejects.toBeInstanceOf(
        ElastiCacheIntegrationsConnectionError,
      );
    } finally {
      await connector.close();
      for (const socket of sockets) socket.destroy();
      await new Promise<void>((resolve) => server.close(() => resolve()));
    }
  });
});
