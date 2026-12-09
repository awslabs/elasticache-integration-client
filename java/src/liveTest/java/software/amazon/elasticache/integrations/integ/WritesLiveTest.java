// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

package software.amazon.elasticache.integrations.integ;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertTrue;

import java.util.Arrays;
import java.util.Collections;
import java.util.Map;
import org.junit.jupiter.api.Test;
import software.amazon.awssdk.services.dynamodb.DynamoDbClient;
import software.amazon.awssdk.services.dynamodb.model.AttributeValue;
import software.amazon.awssdk.services.dynamodb.model.BatchWriteItemRequest;
import software.amazon.awssdk.services.dynamodb.model.DeleteItemRequest;
import software.amazon.awssdk.services.dynamodb.model.DeleteRequest;
import software.amazon.awssdk.services.dynamodb.model.PutItemRequest;
import software.amazon.awssdk.services.dynamodb.model.PutRequest;
import software.amazon.awssdk.services.dynamodb.model.WriteRequest;

/** Writes through the cache reach DynamoDB. */
@Live
class WritesLiveTest {

    @Test
    void putItemIsVisibleToAConsistentOriginRead(DynamoDbClient cached, LiveItems items) {
        Map<String, AttributeValue> item = items.newItem("write");

        cached.putItem(PutItemRequest.builder().tableName(items.table()).item(item).build());

        assertEquals(item, items.stored(item));
    }

    @Test
    void deleteItemAndBatchWriteItemChangeDynamodb(DynamoDbClient cached, LiveItems items) {
        Map<String, AttributeValue> deleted = items.seed("delete");
        Map<String, AttributeValue> batchDeleted = items.seed("batch-delete");
        Map<String, AttributeValue> batchPut = items.newItem("batch-put");

        cached.deleteItem(
                DeleteItemRequest.builder().tableName(items.table()).key(LiveItems.key(deleted)).build());
        cached.batchWriteItem(
                BatchWriteItemRequest.builder()
                        .requestItems(
                                Collections.singletonMap(
                                        items.table(),
                                        Arrays.asList(
                                                WriteRequest.builder()
                                                        .putRequest(PutRequest.builder().item(batchPut).build())
                                                        .build(),
                                                WriteRequest.builder()
                                                        .deleteRequest(
                                                                DeleteRequest.builder().key(LiveItems.key(batchDeleted)).build())
                                                        .build())))
                        .build());

        assertTrue(items.stored(deleted).isEmpty());
        assertTrue(items.stored(batchDeleted).isEmpty());
        assertEquals(batchPut, items.stored(batchPut));
    }
}
