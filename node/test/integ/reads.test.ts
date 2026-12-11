// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

// Reads through the cache: GetItem, Query, BatchGetItem and Scan.

import { randomBytes } from "node:crypto";

import {
  BatchGetItemCommand,
  GetItemCommand,
  QueryCommand,
  ScanCommand,
  type ScanCommandInput,
} from "@aws-sdk/client-dynamodb";
import { describe, expect, it } from "vitest";

import { useItems, useLive, type Item } from "./live.js";

const CONCURRENCY = 16;

function byId(found: Item[] | undefined): Item[] {
  return [...(found ?? [])].sort((a, b) =>
    a.id!.S! < b.id!.S! ? -1 : a.id!.S! > b.id!.S! ? 1 : 0,
  );
}

describe("reads through the cache", () => {
  const live = useLive();
  const getItems = useItems(live);

  it("cache serves an item after it is deleted from dynamodb", async () => {
    const { cached } = live();
    const items = getItems();
    const item = await items.seed("hit");

    expect((await cached.send(new GetItemCommand(items.key(item)))).Item).toEqual(item);
    await items.deleteFromOrigin(item);

    expect((await cached.send(new GetItemCommand(items.key(item)))).Item).toEqual(item);
  });

  it("concurrent reads match their keys and hit the cache", async () => {
    const { cached } = live();
    const items = getItems();
    const seeded: Item[] = [];
    for (let index = 0; index < CONCURRENCY; index += 1) {
      seeded.push(await items.seed(`concurrent-${index}`));
    }

    const readAll = async () =>
      (
        await Promise.all(seeded.map((item) => cached.send(new GetItemCommand(items.key(item)))))
      ).map((response) => response.Item);

    // A response that reached the wrong caller would carry another key's item.
    expect(await readAll()).toEqual(seeded);
    for (const item of seeded) {
      await items.deleteFromOrigin(item);
    }

    expect(await readAll()).toEqual(seeded);
  });

  it("query returns the seeded item", async () => {
    const { cached } = live();
    const items = getItems();
    const item = await items.seed("query");

    const response = await cached.send(
      new QueryCommand({
        TableName: items.table,
        KeyConditionExpression: "id = :id",
        ExpressionAttributeValues: { ":id": item.id! },
      }),
    );

    expect(response.Items).toEqual([item]);
  });

  it("large binary item survives a miss and a hit byte for byte", async () => {
    const { cached } = live();
    const items = getItems();
    // DynamoDB caps an item at 400 KB, so this stays just under the limit.
    const item = await items.seed("large", {
      payload: { B: new Uint8Array(randomBytes(380_000)) },
      text: { S: "café ✓ 日本語 🚀" },
    });

    expect((await cached.send(new GetItemCommand(items.key(item)))).Item).toEqual(item);
    await items.deleteFromOrigin(item);

    expect((await cached.send(new GetItemCommand(items.key(item)))).Item).toEqual(item);
  });

  it("batch get item and scan return every seeded item", async () => {
    const { cached } = live();
    const items = getItems();
    const seeded: Item[] = [];
    for (let index = 0; index < 3; index += 1) {
      seeded.push(await items.seed(`batch-${index}`));
    }

    const batch = await cached.send(
      new BatchGetItemCommand({
        RequestItems: { [items.table]: { Keys: seeded.map((item) => ({ id: item.id! })) } },
      }),
    );
    // A Scan page covers at most 1 MB before the filter runs, and the shared table is larger.
    const scanned: Item[] = [];
    const request: ScanCommandInput = {
      TableName: items.table,
      FilterExpression: "begins_with(id, :prefix)",
      ExpressionAttributeValues: { ":prefix": { S: `${items.prefix}-batch-` } },
    };
    for (;;) {
      const page = await cached.send(new ScanCommand(request));
      scanned.push(...(page.Items ?? []));
      if (page.LastEvaluatedKey === undefined) {
        break;
      }
      request.ExclusiveStartKey = page.LastEvaluatedKey;
    }

    expect(Object.keys(batch.UnprocessedKeys ?? {})).toEqual([]);
    expect(byId(batch.Responses?.[items.table])).toEqual(seeded);
    expect(byId(scanned)).toEqual(seeded);
  });
});
