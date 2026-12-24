// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

// Fixtures for the live tests.
//
// The tests need AWS credentials, an ElastiCache Serverless cache with DynamoDB caching enabled,
// and a DynamoDB table with a string key named "id". The variable names match .env.example.
// The `cached` client fails a GetItem, Query, Scan, BatchGetItem, PutItem, DeleteItem or
// BatchWriteItem that reaches DynamoDB directly instead of through the cache. `npm test` skips the
// tests when the cache is not configured. `npm run test:live` fails instead, because
// vitest.live.config.ts provides `liveTestsRequired`. CI runs them only in live-ci.yml.

import { randomUUID } from "node:crypto";
import dns from "node:dns";

import {
  DeleteItemCommand,
  DynamoDBClient,
  GetItemCommand,
  PutItemCommand,
  type AttributeValue,
} from "@aws-sdk/client-dynamodb";
import { afterAll, afterEach, beforeAll, beforeEach, inject } from "vitest";

import { install } from "../../src/index.js";

declare module "vitest" {
  export interface ProvidedContext {
    liveTestsRequired?: boolean;
  }
}

export const ORIGIN_SETTLE_TIMEOUT_MS = 5000;
const ORIGIN_POLL_INTERVAL_MS = 10;

/** Operations the live cache serves. `cached` fails one that reaches DynamoDB directly. */
const CACHED_OPERATIONS = new Set([
  "GetItem",
  "Query",
  "Scan",
  "BatchGetItem",
  "PutItem",
  "DeleteItem",
  "BatchWriteItem",
]);

type HttpRequest = { headers: Record<string, string> };
type RequestHandler = { handle(request: HttpRequest, ...rest: unknown[]): Promise<unknown> };

/**
 * Wraps a request handler so a cached operation that falls back fails. `install()` calls the
 * handler it wraps only when the cache did not serve the request, so a call here means the client
 * sent the request to DynamoDB itself.
 */
function refuseDirectReads<T extends object>(handler: T): T {
  return new Proxy(handler, {
    get(target, property) {
      if (property === "handle") {
        return (request: HttpRequest, ...rest: unknown[]) => {
          const name = Object.keys(request.headers).find(
            (key) => key.toLowerCase() === "x-amz-target",
          );
          const operation = (name === undefined ? "" : request.headers[name]!).split(".").pop()!;
          if (CACHED_OPERATIONS.has(operation)) {
            throw new Error(`${operation} went to DynamoDB directly instead of through the cache`);
          }
          return (target as unknown as RequestHandler).handle(request, ...rest);
        };
      }
      const value: unknown = Reflect.get(target, property, target);
      return typeof value === "function" ? value.bind(target) : value;
    },
  });
}

export type Item = Record<string, AttributeValue>;

interface Settings {
  host: string;
  port: string;
  cacheName: string;
  userId: string | undefined;
  caCerts: string | undefined;
  tableName: string;
  region: string;
  // Set when the cache is reached through a local tunnel, such as an SSM port forward.
  tunnelHost: string | undefined;
}

const REQUIRED_VARIABLES = ["ELASTICACHE_CACHE_HOST", "ELASTICACHE_CACHE_NAME"] as const;

function env(name: string): string | undefined {
  const value = process.env[name];
  return value === undefined || value === "" ? undefined : value;
}

const missing = REQUIRED_VARIABLES.filter((name) => env(name) === undefined);
const missingMessage = `set ${missing.join(" and ")} to run the live tests`;

function readSettings(): Settings {
  return {
    host: env("ELASTICACHE_CACHE_HOST")!,
    port: env("ELASTICACHE_CACHE_PORT") ?? "6379",
    cacheName: env("ELASTICACHE_CACHE_NAME")!,
    userId: env("ELASTICACHE_CACHE_USER_ID"),
    caCerts: env("ELASTICACHE_CA_CERT"),
    tableName: env("ELASTICACHE_TABLE_NAME") ?? "ElastiCacheIntegrationsTestTable",
    region: env("AWS_REGION") ?? "us-east-1",
    tunnelHost: env("ELASTICACHE_TUNNEL_HOST"),
  };
}

// `npm run test:live` means the caller expects a cache, so a missing variable fails instead of
// skipping.
const required = inject("liveTestsRequired") === true;

export interface Live {
  settings: Settings;
  /** A plain DynamoDB client, for seeding and checking the table directly. */
  origin: DynamoDBClient;
  /** A DynamoDB client with ElastiCache Integrations installed. */
  cached: DynamoDBClient;
}

/**
 * Creates the two clients before the tests in the calling file and closes them after.
 * Install connects, so the file shares one cached client. A missing variable skips each test with
 * the reason, or fails the run when `liveTestsRequired` is provided.
 */
export function useLive(): () => Live {
  let live: Live | undefined;
  let originalLookup: typeof dns.lookup | undefined;

  beforeEach((context) => {
    if (missing.length > 0 && !required) {
      context.skip(missingMessage);
    }
  });

  beforeAll(async () => {
    if (missing.length > 0) {
      if (required) {
        throw new Error(missingMessage);
      }
      return;
    }
    const settings = readSettings();
    if (settings.tunnelHost !== undefined) {
      // Resolve only the cache host to the tunnel, so TLS still checks the cache's name.
      const tunnelHost = settings.tunnelHost;
      const lookup = dns.lookup;
      originalLookup = lookup;
      dns.lookup = function (this: unknown, hostname: string, options: any, callback: any) {
        if (hostname !== settings.host) {
          return Reflect.apply(lookup, this, [hostname, options, callback]);
        }
        const done = typeof options === "function" ? options : callback;
        if (typeof options === "object" && options?.all) {
          return done(null, [{ address: tunnelHost, family: 4 }]);
        }
        return done(null, tunnelHost, 4);
      } as unknown as typeof dns.lookup;
    }
    const origin = new DynamoDBClient({ region: settings.region });
    const cached = new DynamoDBClient({ region: settings.region });
    cached.config.requestHandler = refuseDirectReads(cached.config.requestHandler);
    live = { settings, origin, cached };
    await install({
      client: cached,
      endpoint: `${settings.host}:${settings.port}`,
      cacheName: settings.cacheName,
      ...(settings.userId === undefined ? {} : { userId: settings.userId }),
      ...(settings.caCerts === undefined ? {} : { caCerts: settings.caCerts }),
    });
  });

  afterAll(() => {
    live?.cached.destroy();
    live?.origin.destroy();
    live = undefined;
    if (originalLookup !== undefined) {
      dns.lookup = originalLookup;
      originalLookup = undefined;
    }
  });

  return () => {
    if (live === undefined) {
      throw new Error("the live clients are not set up");
    }
    return live;
  };
}

/**
 * Builds, seeds, and cleans up one test's items.
 *
 * Each test gets its own ID prefix, so its first read is a cache miss and concurrent runs against
 * the shared table stay apart.
 */
export class Items {
  readonly prefix = `eic-live-${randomUUID()}`;
  private readonly ids: string[] = [];

  constructor(
    private readonly origin: DynamoDBClient,
    readonly table: string,
  ) {}

  /** Returns an item that cleanup will delete, without writing it. */
  new(suffix: string, attributes: Item = {}): Item {
    const id = `${this.prefix}-${suffix}`;
    this.ids.push(id);
    return {
      id: { S: id },
      name: { S: "elasticache-integrations-widget" },
      description: { S: "e2e test item for ElastiCache Integrations caching" },
      ...attributes,
    };
  }

  /**
   * Writes an item straight to DynamoDB, waits until a normal read returns it, and returns it.
   *
   * On a miss the cache reads DynamoDB without strong consistency, and such a read can miss an
   * item written moments earlier.
   */
  async seed(suffix: string, attributes: Item = {}): Promise<Item> {
    const item = this.new(suffix, attributes);
    await this.origin.send(new PutItemCommand({ TableName: this.table, Item: item }));
    await this.waitForOrigin(item, true);
    return item;
  }

  /** Waits until a normal, eventually consistent DynamoDB read finds `item` or misses it. */
  private async waitForOrigin(item: Item, present: boolean): Promise<void> {
    const deadline = Date.now() + ORIGIN_SETTLE_TIMEOUT_MS;
    const found = async () =>
      (await this.origin.send(new GetItemCommand(this.key(item)))).Item !== undefined;
    while ((await found()) !== present) {
      if (Date.now() > deadline) {
        const state = present ? "return" : "stop returning";
        throw new Error(
          `DynamoDB did not ${state} ${item.id!.S} within ${ORIGIN_SETTLE_TIMEOUT_MS} ms of the write`,
        );
      }
      await new Promise((resolve) => setTimeout(resolve, ORIGIN_POLL_INTERVAL_MS));
    }
  }

  /** The TableName and Key arguments for a GetItem or DeleteItem on `item`. */
  key(item: Item): { TableName: string; Key: { id: AttributeValue } } {
    return { TableName: this.table, Key: { id: item.id! } };
  }

  /** The item as DynamoDB holds it now, read with strong consistency. */
  async stored(item: Item): Promise<Item | undefined> {
    const response = await this.origin.send(
      new GetItemCommand({ ...this.key(item), ConsistentRead: true }),
    );
    return response.Item;
  }

  /**
   * Deletes an item straight from DynamoDB, so only the cache still has it.
   *
   * Waits until a normal read misses the item too. A cached read that still returns it is then a
   * cache hit, not a cache miss that read stale data from DynamoDB.
   */
  async deleteFromOrigin(item: Item): Promise<void> {
    await this.origin.send(new DeleteItemCommand(this.key(item)));
    if ((await this.stored(item)) !== undefined) {
      throw new Error(`DynamoDB still contains ${item.id!.S} after deleting it`);
    }
    await this.waitForOrigin(item, false);
  }

  /** Deletes every item the test created, then throws if any delete failed. */
  async cleanup(): Promise<void> {
    const failures: string[] = [];
    for (const id of this.ids) {
      try {
        await this.origin.send(
          new DeleteItemCommand({ TableName: this.table, Key: { id: { S: id } } }),
        );
      } catch (error) {
        failures.push(`${id}: ${error instanceof Error ? error.message : String(error)}`);
      }
    }
    if (failures.length > 0) {
      throw new Error(
        `could not delete ${failures.length} of ${this.ids.length} items from ${this.table}:\n${failures.join("\n")}`,
      );
    }
  }
}

/** Gives each test its own `Items`, and deletes what the test created when it ends. */
export function useItems(live: () => Live): () => Items {
  let items: Items | undefined;
  beforeEach(() => {
    items = new Items(live().origin, live().settings.tableName);
  });
  afterEach(async () => {
    await items?.cleanup();
    items = undefined;
  });
  return () => items!;
}
