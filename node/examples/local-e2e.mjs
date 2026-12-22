// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

// Show ElastiCache Integrations serving a DynamoDB read from a live cache.
//
// The example writes one item to DynamoDB, reads it through the cache, deletes it from DynamoDB,
// and reads it again. The second read still returns the item, because the cache serves it.
//
// The full set of live scenarios is in test/integ/. Run them with `npm run test:live`.

import { randomUUID } from "node:crypto";
import dns from "node:dns";
import { existsSync } from "node:fs";
import { setTimeout as sleep } from "node:timers/promises";
import { performance } from "node:perf_hooks";
import process, { loadEnvFile } from "node:process";
import { URL } from "node:url";
import { isDeepStrictEqual } from "node:util";

import {
  DeleteItemCommand,
  DynamoDBClient,
  GetItemCommand,
  PutItemCommand,
} from "@aws-sdk/client-dynamodb";

import { install } from "../dist/esm/index.js";

const dotenvPath = new URL("../../.env", import.meta.url);
if (existsSync(dotenvPath)) {
  loadEnvFile(dotenvPath);
}

const cacheHost = requiredEnv("ELASTICACHE_CACHE_HOST");
const cachePort = env("ELASTICACHE_CACHE_PORT") ?? "6379";
const cacheName = requiredEnv("ELASTICACHE_CACHE_NAME");
const cacheUserId = env("ELASTICACHE_CACHE_USER_ID");
const caCertPath = env("ELASTICACHE_CA_CERT");
const region = env("AWS_REGION") ?? "us-east-1";
const table = env("ELASTICACHE_TABLE_NAME") ?? "ElastiCacheIntegrationsTestTable";
// Set this to the local end of a tunnel, such as an SSM port forward, when the cache is not
// directly reachable. Only the cache host resolves to it, so TLS still checks the cache's name.
const tunnelHost = env("ELASTICACHE_TUNNEL_HOST");

const originalLookup = dns.lookup;
if (tunnelHost !== undefined) {
  dns.lookup = function lookup(hostname, options, callback) {
    if (hostname !== cacheHost) {
      return originalLookup.call(this, hostname, options, callback);
    }

    const resolvedCallback = typeof options === "function" ? options : callback;
    if (typeof options === "object" && options?.all) {
      return resolvedCallback(null, [{ address: tunnelHost, family: 4 }]);
    }
    return resolvedCallback(null, tunnelHost, 4);
  };
}

const originSettleTimeoutMs = 5000;

const origin = new DynamoDBClient({ region });
const cached = new DynamoDBClient({ region });
// A fresh ID makes the first read a cache miss.
const key = { id: { S: `elasticache-integrations-example-${randomUUID()}` } };
const item = { ...key, name: { S: "elasticache-integrations-widget" } };

// Fails a GetItem that the cache did not serve, so read 2 cannot succeed with a stale read from
// DynamoDB. `install()` calls the handler it wraps only when it sends a request to DynamoDB itself.
cached.config.requestHandler = new Proxy(cached.config.requestHandler, {
  get(target, property) {
    if (property === "handle") {
      return (request, ...rest) => {
        const name = Object.keys(request.headers).find(
          (key) => key.toLowerCase() === "x-amz-target",
        );
        if (name !== undefined && request.headers[name].endsWith(".GetItem")) {
          throw new Error("GetItem went to DynamoDB directly instead of through the cache");
        }
        return target.handle(request, ...rest);
      };
    }
    const value = Reflect.get(target, property, target);
    return typeof value === "function" ? value.bind(target) : value;
  },
});

try {
  await install({
    client: cached,
    endpoint: `${cacheHost}:${cachePort}`,
    cacheName,
    ...(cacheUserId === undefined ? {} : { userId: cacheUserId }),
    ...(caCertPath === undefined ? {} : { caCerts: caCertPath }),
  });

  await origin.send(new PutItemCommand({ TableName: table, Item: item }));
  // A normal read right after a write can miss the item, and so can the cache's.
  const deadline = performance.now() + originSettleTimeoutMs;
  while (
    (await origin.send(new GetItemCommand({ TableName: table, Key: key }))).Item === undefined
  ) {
    if (performance.now() > deadline) {
      throw new Error(
        `DynamoDB did not return ${key.id.S} within ${originSettleTimeoutMs} ms of the write`,
      );
    }
    await sleep(10);
  }

  await timedGet("Read 1, cache miss");
  await origin.send(new DeleteItemCommand({ TableName: table, Key: key }));
  // Wait until a normal read misses the item, so read 2 returning it is a cache hit.
  const deleteDeadline = performance.now() + originSettleTimeoutMs;
  while (
    (await origin.send(new GetItemCommand({ TableName: table, Key: key }))).Item !== undefined
  ) {
    if (performance.now() > deleteDeadline) {
      throw new Error(
        `DynamoDB did not stop returning ${key.id.S} within ${originSettleTimeoutMs} ms of the write`,
      );
    }
    await sleep(10);
  }
  const found = await timedGet("Read 2, after deleting the item from DynamoDB");
  if (!isDeepStrictEqual(found, item)) {
    throw new Error(`Expected the cache to return the deleted item, got ${JSON.stringify(found)}`);
  }
  process.stdout.write(
    "SUCCESS: the cache returned the item after it was deleted from DynamoDB.\n",
  );
} finally {
  await origin.send(new DeleteItemCommand({ TableName: table, Key: key }));
  cached.destroy();
  origin.destroy();
  dns.lookup = originalLookup;
}

async function timedGet(label) {
  const started = performance.now();
  const response = await cached.send(new GetItemCommand({ TableName: table, Key: key }));
  process.stdout.write(`${label}: ${(performance.now() - started).toFixed(1)} ms\n`);
  return response.Item;
}

function env(name) {
  const value = process.env[name];
  return value === undefined || value === "" ? undefined : value;
}

function requiredEnv(name) {
  const value = env(name);
  if (value === undefined) {
    process.stderr.write(`Set ${name}. See .env.example.\n`);
    process.exit(1);
  }
  return value;
}
