// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

package software.amazon.elasticache.integrations.integ;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertInstanceOf;
import static org.junit.jupiter.api.Assertions.assertThrows;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;
import java.util.Map;
import java.util.concurrent.CompletableFuture;
import java.util.concurrent.CompletionException;
import org.junit.jupiter.api.Test;
import software.amazon.awssdk.services.dynamodb.DynamoDbAsyncClient;
import software.amazon.awssdk.services.dynamodb.model.AttributeValue;
import software.amazon.awssdk.services.dynamodb.model.GetItemRequest;
import software.amazon.awssdk.services.dynamodb.model.GetItemResponse;
import software.amazon.awssdk.services.dynamodb.model.PutItemRequest;
import software.amazon.awssdk.services.dynamodb.model.ResourceNotFoundException;

/**
 * The client from {@code installAsync}: a cache hit, concurrent reads, a write and an origin error.
 * The other scenarios run on the synchronous client only. Both clients share the session and the
 * wire protocol, and differ in the interceptor and the HTTP transport, which these tests cover.
 */
@Live
class AsyncLiveTest {

    private static final int CONCURRENCY = 16;

    @Test
    void cacheServesAnItemAfterItIsDeletedFromDynamodb(
            DynamoDbAsyncClient cachedAsync, LiveItems items) {
        Map<String, AttributeValue> item = items.seed("hit");

        assertEquals(item, cachedAsync.getItem(items.getRequest(item)).join().item());
        items.deleteFromOrigin(item);

        assertEquals(item, cachedAsync.getItem(items.getRequest(item)).join().item());
    }

    @Test
    void concurrentReadsMatchTheirKeysAndHitTheCache(
            DynamoDbAsyncClient cachedAsync, LiveItems items) {
        List<Map<String, AttributeValue>> seeded = new ArrayList<>();
        for (int index = 0; index < CONCURRENCY; index++) {
            seeded.add(items.seed("concurrent-" + index));
        }

        // A response that reached the wrong caller would carry another key's item.
        assertEquals(seeded, readAll(cachedAsync, items, seeded));
        for (Map<String, AttributeValue> item : seeded) {
            items.deleteFromOrigin(item);
        }

        assertEquals(seeded, readAll(cachedAsync, items, seeded));
    }

    @Test
    void putItemIsVisibleToAConsistentOriginRead(DynamoDbAsyncClient cachedAsync, LiveItems items) {
        Map<String, AttributeValue> item = items.newItem("write");

        cachedAsync
                .putItem(PutItemRequest.builder().tableName(items.table()).item(item).build())
                .join();

        assertEquals(item, items.stored(item));
    }

    @Test
    void originErrorReachesTheCaller(DynamoDbAsyncClient cachedAsync, LiveItems items) {
        // The test role may read eic-live-* tables, so DynamoDB, not IAM, answers this one.
        GetItemRequest missing =
                GetItemRequest.builder()
                        .tableName(items.prefix() + "-missing-table")
                        .key(Collections.singletonMap("id", AttributeValue.fromS("missing")))
                        .build();

        CompletionException failure =
                assertThrows(CompletionException.class, () -> cachedAsync.getItem(missing).join());
        assertInstanceOf(ResourceNotFoundException.class, failure.getCause());
    }

    /** Sends every read before waiting for any, so they are in flight together. */
    private static List<Map<String, AttributeValue>> readAll(
            DynamoDbAsyncClient cachedAsync, LiveItems items, List<Map<String, AttributeValue>> seeded) {
        List<CompletableFuture<GetItemResponse>> futures = new ArrayList<>();
        for (Map<String, AttributeValue> item : seeded) {
            futures.add(cachedAsync.getItem(items.getRequest(item)));
        }
        List<Map<String, AttributeValue>> found = new ArrayList<>();
        for (CompletableFuture<GetItemResponse> future : futures) {
            found.add(future.join().item());
        }
        return found;
    }
}
