// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

// Writes through the cache reach DynamoDB.

import { BatchWriteItemCommand, DeleteItemCommand, PutItemCommand } from "@aws-sdk/client-dynamodb";
import { describe, expect, it } from "vitest";

import { useItems, useLive } from "./live.js";

describe("writes through the cache", () => {
  const live = useLive();
  const getItems = useItems(live);

  it("put item is visible to a consistent origin read", async () => {
    const { cached } = live();
    const items = getItems();
    const item = items.new("write");

    await cached.send(new PutItemCommand({ TableName: items.table, Item: item }));

    expect(await items.stored(item)).toEqual(item);
  });

  it("delete item and batch write item change dynamodb", async () => {
    const { cached } = live();
    const items = getItems();
    const deleted = await items.seed("delete");
    const batchDeleted = await items.seed("batch-delete");
    const batchPut = items.new("batch-put");

    await cached.send(new DeleteItemCommand(items.key(deleted)));
    await cached.send(
      new BatchWriteItemCommand({
        RequestItems: {
          [items.table]: [
            { PutRequest: { Item: batchPut } },
            { DeleteRequest: { Key: { id: batchDeleted.id! } } },
          ],
        },
      }),
    );

    expect(await items.stored(deleted)).toBeUndefined();
    expect(await items.stored(batchDeleted)).toBeUndefined();
    expect(await items.stored(batchPut)).toEqual(batchPut);
  });
});
