// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

package software.amazon.elasticache.integrations.examples;

import software.amazon.awssdk.http.SdkHttpClient;
import software.amazon.awssdk.http.apache.ApacheHttpClient;
import software.amazon.awssdk.services.dynamodb.DynamoDbClient;
import software.amazon.awssdk.services.dynamodb.model.GetItemResponse;

/**
 * Shows ElastiCache Integrations serving a DynamoDB read from a live cache with the synchronous
 * client.
 *
 * <p>The example writes one item to DynamoDB, reads it through the cache, deletes it from
 * DynamoDB, and reads it again. The second read still returns the item, because the cache serves
 * it. The full set of live scenarios is in {@code src/liveTest}. Run them with
 * {@code ./gradlew liveTest}.
 */
public final class LocalE2e {

    private LocalE2e() {}

    public static void main(String[] args) throws Exception {
        E2eSupport.requireTunnelResolution();
        try (E2eSupport e2e = new E2eSupport();
             SdkHttpClient originHttp = E2eSupport.refuseDirectReads(ApacheHttpClient.create());
             DynamoDbClient cached = e2e.elastiCacheIntegrationsBuilder()
                     .originHttpClient(originHttp)
                     .install(DynamoDbClient.builder().region(e2e.region))) {
            e2e.seed();

            timedGet(e2e, cached, "Read 1, cache miss");
            e2e.deleteFromOrigin();
            e2e.requireItem(
                    timedGet(e2e, cached, "Read 2, after deleting the item from DynamoDB").item());

            System.out.println("SUCCESS: the cache returned the item after it was deleted from DynamoDB.");
        }
    }

    private static GetItemResponse timedGet(E2eSupport e2e, DynamoDbClient cached, String label) {
        long started = System.nanoTime();
        GetItemResponse response = cached.getItem(e2e.getRequest());
        E2eSupport.printTimedGet(label, started);
        return response;
    }
}
