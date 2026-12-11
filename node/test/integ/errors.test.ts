// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

// DynamoDB errors reach the caller unchanged.

import { GetItemCommand } from "@aws-sdk/client-dynamodb";
import { describe, expect, it } from "vitest";

import { useItems, useLive } from "./live.js";

describe("errors from DynamoDB", () => {
  const live = useLive();
  const getItems = useItems(live);

  it("origin error reaches the caller", async () => {
    const { cached } = live();
    const items = getItems();
    // The test role may read eic-live-* tables, so DynamoDB, not IAM, answers this one.
    const missing = new GetItemCommand({
      TableName: `${items.prefix}-missing-table`,
      Key: { id: { S: "missing" } },
    });

    await expect(cached.send(missing)).rejects.toMatchObject({
      name: "ResourceNotFoundException",
    });
  });
});
