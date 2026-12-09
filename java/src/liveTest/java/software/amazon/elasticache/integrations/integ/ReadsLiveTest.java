// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

package software.amazon.elasticache.integrations.integ;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertTrue;

import java.security.SecureRandom;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Comparator;
import java.util.HashMap;
import java.util.List;
import java.util.Map;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.Future;
import org.junit.jupiter.api.Test;
import software.amazon.awssdk.core.SdkBytes;
import software.amazon.awssdk.services.dynamodb.DynamoDbClient;
import software.amazon.awssdk.services.dynamodb.model.AttributeValue;
import software.amazon.awssdk.services.dynamodb.model.BatchGetItemRequest;
import software.amazon.awssdk.services.dynamodb.model.BatchGetItemResponse;
import software.amazon.awssdk.services.dynamodb.model.KeysAndAttributes;
import software.amazon.awssdk.services.dynamodb.model.QueryRequest;
import software.amazon.awssdk.services.dynamodb.model.ScanRequest;
import software.amazon.awssdk.services.dynamodb.model.ScanResponse;

/** Reads through the cache: GetItem, Query, BatchGetItem and Scan. */
@Live
class ReadsLiveTest {

    private static final int CONCURRENCY = 16;

    @Test
    void cacheServesAnItemAfterItIsDeletedFromDynamodb(DynamoDbClient cached, LiveItems items) {
        Map<String, AttributeValue> item = items.seed("hit");

        assertEquals(item, cached.getItem(items.getRequest(item)).item());
        items.deleteFromOrigin(item);

        assertEquals(item, cached.getItem(items.getRequest(item)).item());
    }

    @Test
    void concurrentReadsMatchTheirKeysAndHitTheCache(DynamoDbClient cached, LiveItems items)
            throws Exception {
        List<Map<String, AttributeValue>> seeded = new ArrayList<>();
        for (int index = 0; index < CONCURRENCY; index++) {
            seeded.add(items.seed("concurrent-" + index));
        }

        ExecutorService pool = Executors.newFixedThreadPool(CONCURRENCY);
        try {
            // A response that reached the wrong caller would carry another key's item.
            assertEquals(seeded, readAll(cached, items, pool, seeded));
            for (Map<String, AttributeValue> item : seeded) {
                items.deleteFromOrigin(item);
            }

            assertEquals(seeded, readAll(cached, items, pool, seeded));
        } finally {
            pool.shutdownNow();
        }
    }

    @Test
    void queryReturnsTheSeededItem(DynamoDbClient cached, LiveItems items) {
        Map<String, AttributeValue> item = items.seed("query");

        List<Map<String, AttributeValue>> found =
                cached
                        .query(
                                QueryRequest.builder()
                                        .tableName(items.table())
                                        .keyConditionExpression("id = :id")
                                        .expressionAttributeValues(Collections.singletonMap(":id", item.get("id")))
                                        .build())
                        .items();

        assertEquals(Collections.singletonList(item), found);
    }

    @Test
    void largeBinaryItemSurvivesAMissAndAHitByteForByte(DynamoDbClient cached, LiveItems items) {
        // DynamoDB caps an item at 400 KB, so this stays just under the limit.
        byte[] payload = new byte[380_000];
        new SecureRandom().nextBytes(payload);
        Map<String, AttributeValue> attributes = new HashMap<>();
        attributes.put("payload", AttributeValue.fromB(SdkBytes.fromByteArray(payload)));
        // The text is "café ✓ 日本語 🚀". Escapes keep the source independent of the compiler encoding.
        attributes.put(
                "text", AttributeValue.fromS("caf\u00e9 \u2713 \u65e5\u672c\u8a9e \ud83d\ude80"));
        Map<String, AttributeValue> item = items.seed("large", attributes);

        assertEquals(item, cached.getItem(items.getRequest(item)).item());
        items.deleteFromOrigin(item);

        assertEquals(item, cached.getItem(items.getRequest(item)).item());
    }

    @Test
    void batchGetItemAndScanReturnEverySeededItem(DynamoDbClient cached, LiveItems items) {
        List<Map<String, AttributeValue>> seeded = new ArrayList<>();
        for (int index = 0; index < 3; index++) {
            seeded.add(items.seed("batch-" + index));
        }
        List<Map<String, AttributeValue>> keys = new ArrayList<>();
        for (Map<String, AttributeValue> item : seeded) {
            keys.add(LiveItems.key(item));
        }

        BatchGetItemResponse batch =
                cached.batchGetItem(
                        BatchGetItemRequest.builder()
                                .requestItems(
                                        Collections.singletonMap(
                                                items.table(), KeysAndAttributes.builder().keys(keys).build()))
                                .build());
        // A Scan page covers at most 1 MB before the filter runs, and the shared table is larger.
        List<Map<String, AttributeValue>> scanned = new ArrayList<>();
        Map<String, AttributeValue> startKey = null;
        do {
            ScanResponse page =
                    cached.scan(
                            ScanRequest.builder()
                                    .tableName(items.table())
                                    .filterExpression("begins_with(id, :prefix)")
                                    .expressionAttributeValues(
                                            Collections.singletonMap(
                                                    ":prefix", AttributeValue.fromS(items.prefix() + "-batch-")))
                                    .exclusiveStartKey(startKey)
                                    .build());
            scanned.addAll(page.items());
            startKey = page.lastEvaluatedKey().isEmpty() ? null : page.lastEvaluatedKey();
        } while (startKey != null);

        assertTrue(batch.unprocessedKeys().isEmpty());
        assertEquals(seeded, byId(batch.responses().get(items.table())));
        assertEquals(seeded, byId(scanned));
    }

    private static List<Map<String, AttributeValue>> readAll(
            DynamoDbClient cached,
            LiveItems items,
            ExecutorService pool,
            List<Map<String, AttributeValue>> seeded)
            throws Exception {
        List<Future<Map<String, AttributeValue>>> futures = new ArrayList<>();
        for (Map<String, AttributeValue> item : seeded) {
            futures.add(pool.submit(() -> cached.getItem(items.getRequest(item)).item()));
        }
        List<Map<String, AttributeValue>> found = new ArrayList<>();
        for (Future<Map<String, AttributeValue>> future : futures) {
            found.add(future.get());
        }
        return found;
    }

    private static List<Map<String, AttributeValue>> byId(List<Map<String, AttributeValue>> found) {
        List<Map<String, AttributeValue>> sorted = new ArrayList<>(found);
        sorted.sort(Comparator.comparing(item -> item.get("id").s()));
        return sorted;
    }
}
