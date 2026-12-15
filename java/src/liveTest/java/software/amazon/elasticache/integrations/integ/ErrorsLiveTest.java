// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

package software.amazon.elasticache.integrations.integ;

import static org.junit.jupiter.api.Assertions.assertThrows;

import java.util.Collections;
import org.junit.jupiter.api.Test;
import software.amazon.awssdk.services.dynamodb.DynamoDbClient;
import software.amazon.awssdk.services.dynamodb.model.AttributeValue;
import software.amazon.awssdk.services.dynamodb.model.GetItemRequest;
import software.amazon.awssdk.services.dynamodb.model.ResourceNotFoundException;

/** DynamoDB errors reach the caller unchanged. */
@Live
class ErrorsLiveTest {

    @Test
    void originErrorReachesTheCaller(DynamoDbClient cached, LiveItems items) {
        // The test role may read eic-live-* tables, so DynamoDB, not IAM, answers this one.
        GetItemRequest missing =
                GetItemRequest.builder()
                        .tableName(items.prefix() + "-missing-table")
                        .key(Collections.singletonMap("id", AttributeValue.fromS("missing")))
                        .build();

        assertThrows(ResourceNotFoundException.class, () -> cached.getItem(missing));
    }
}
