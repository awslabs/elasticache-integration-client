// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

package software.amazon.elasticache.integrations.integ;

import java.util.ArrayList;
import java.util.Collections;
import java.util.LinkedHashMap;
import java.util.List;
import java.util.Map;
import java.util.UUID;
import org.opentest4j.AssertionFailedError;
import software.amazon.awssdk.services.dynamodb.DynamoDbClient;
import software.amazon.awssdk.services.dynamodb.model.AttributeValue;
import software.amazon.awssdk.services.dynamodb.model.DeleteItemRequest;
import software.amazon.awssdk.services.dynamodb.model.GetItemRequest;
import software.amazon.awssdk.services.dynamodb.model.PutItemRequest;

/**
 * Builds, seeds, and cleans up the items of one test.
 *
 * <p>Each test gets its own ID prefix, so its first read is a cache miss and concurrent runs
 * against the shared table stay apart. {@link #close()} deletes every item the test made.
 */
final class LiveItems implements AutoCloseable {

    /** How long {@link #seed} and {@link #deleteFromOrigin} wait for a normal read to agree. */
    static final int ORIGIN_SETTLE_TIMEOUT_MS = 5000;

    private final DynamoDbClient origin;
    private final String table;
    private final String prefix = "eic-live-" + UUID.randomUUID();
    private final List<String> ids = new ArrayList<>();

    LiveItems(DynamoDbClient origin, String table) {
        this.origin = origin;
        this.table = table;
    }

    String table() {
        return table;
    }

    String prefix() {
        return prefix;
    }

    /** Returns an item that cleanup deletes, without writing it. */
    Map<String, AttributeValue> newItem(String suffix) {
        return newItem(suffix, Collections.emptyMap());
    }

    Map<String, AttributeValue> newItem(String suffix, Map<String, AttributeValue> attributes) {
        String id = prefix + "-" + suffix;
        ids.add(id);
        Map<String, AttributeValue> item = new LinkedHashMap<>();
        item.put("id", AttributeValue.fromS(id));
        item.put("name", AttributeValue.fromS("elasticache-integrations-widget"));
        item.put(
                "description", AttributeValue.fromS("e2e test item for ElastiCache Integrations caching"));
        item.putAll(attributes);
        return item;
    }

    Map<String, AttributeValue> seed(String suffix) {
        return seed(suffix, Collections.emptyMap());
    }

    /**
     * Writes an item straight to DynamoDB, waits until a normal read returns it, and returns it.
     *
     * <p>On a miss the cache reads DynamoDB without strong consistency, and such a read can miss an
     * item written moments earlier.
     */
    Map<String, AttributeValue> seed(String suffix, Map<String, AttributeValue> attributes) {
        Map<String, AttributeValue> item = newItem(suffix, attributes);
        origin.putItem(PutItemRequest.builder().tableName(table).item(item).build());
        waitForOrigin(item, true);
        return item;
    }

    /** Waits until a normal, eventually consistent DynamoDB read finds {@code item} or misses it. */
    private void waitForOrigin(Map<String, AttributeValue> item, boolean present) {
        long deadline = System.nanoTime() + ORIGIN_SETTLE_TIMEOUT_MS * 1_000_000L;
        while (!origin.getItem(getRequest(item)).item().isEmpty() != present) {
            if (System.nanoTime() > deadline) {
                throw new AssertionFailedError(
                        "DynamoDB did not "
                                + (present ? "return " : "stop returning ")
                                + item.get("id").s()
                                + " within "
                                + ORIGIN_SETTLE_TIMEOUT_MS
                                + " ms of the write");
            }
            try {
                Thread.sleep(10);
            } catch (InterruptedException e) {
                Thread.currentThread().interrupt();
                throw new AssertionFailedError("interrupted while waiting for DynamoDB", e);
            }
        }
    }

    /** Returns the key of an item. */
    static Map<String, AttributeValue> key(Map<String, AttributeValue> item) {
        return Collections.singletonMap("id", item.get("id"));
    }

    /** Returns a GetItem request for an item, without strong consistency. */
    GetItemRequest getRequest(Map<String, AttributeValue> item) {
        return GetItemRequest.builder().tableName(table).key(key(item)).build();
    }

    /** Returns the item as DynamoDB holds it now, read with strong consistency. Empty if absent. */
    Map<String, AttributeValue> stored(Map<String, AttributeValue> item) {
        return origin
                .getItem(
                        GetItemRequest.builder().tableName(table).key(key(item)).consistentRead(true).build())
                .item();
    }

    /**
     * Deletes an item straight from DynamoDB, so only the cache still has it.
     *
     * <p>Waits until a normal read misses the item too. A cached read that still returns it is then a
     * cache hit, not a cache miss that read stale data from DynamoDB.
     */
    void deleteFromOrigin(Map<String, AttributeValue> item) {
        origin.deleteItem(DeleteItemRequest.builder().tableName(table).key(key(item)).build());
        if (!stored(item).isEmpty()) {
            throw new AssertionFailedError(
                    "DynamoDB still contains " + item.get("id").s() + " after deleting it");
        }
        waitForOrigin(item, false);
    }

    /** Deletes every item the test created, then throws if any delete failed. */
    @Override
    public void close() {
        List<String> failures = new ArrayList<>();
        for (String id : ids) {
            try {
                origin.deleteItem(
                        DeleteItemRequest.builder()
                                .tableName(table)
                                .key(Collections.singletonMap("id", AttributeValue.fromS(id)))
                                .build());
            } catch (RuntimeException e) {
                failures.add(id + ": " + e.getMessage());
            }
        }
        if (!failures.isEmpty()) {
            throw new AssertionFailedError(
                    "could not delete "
                            + failures.size()
                            + " of "
                            + ids.size()
                            + " items from "
                            + table
                            + ":\n"
                            + String.join("\n", failures));
        }
    }
}
