// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

package software.amazon.elasticache.integrations.examples;

import software.amazon.awssdk.http.async.SdkAsyncHttpClient;
import software.amazon.awssdk.http.nio.netty.NettyNioAsyncHttpClient;
import software.amazon.awssdk.services.dynamodb.DynamoDbAsyncClient;
import software.amazon.awssdk.services.dynamodb.model.GetItemResponse;

/**
 * Shows ElastiCache Integrations serving a DynamoDB read from a live cache with the asynchronous
 * client.
 *
 * <p>The scenario matches {@link LocalE2e}: write one item, read it through the cache, delete it
 * from DynamoDB, and read it again from the cache.
 */
public final class LocalE2eAsync {

    private LocalE2eAsync() {}

    public static void main(String[] args) throws Exception {
        E2eSupport.requireTunnelResolution();
        try (E2eSupport e2e = new E2eSupport();
             SdkAsyncHttpClient originHttp = E2eSupport.refuseDirectReads(NettyNioAsyncHttpClient.create());
             DynamoDbAsyncClient cached = e2e.elastiCacheIntegrationsBuilder()
                     .originAsyncHttpClient(originHttp)
                     .installAsync(DynamoDbAsyncClient.builder().region(e2e.region))) {
            e2e.seed();

            timedGet(e2e, cached, "Read 1, cache miss");
            e2e.deleteFromOrigin();
            e2e.requireItem(
                    timedGet(e2e, cached, "Read 2, after deleting the item from DynamoDB").item());

            System.out.println("SUCCESS: the cache returned the item after it was deleted from DynamoDB.");
        }
    }

    private static GetItemResponse timedGet(
            E2eSupport e2e, DynamoDbAsyncClient cached, String label) {
        long started = System.nanoTime();
        GetItemResponse response = cached.getItem(e2e.getRequest()).join();
        E2eSupport.printTimedGet(label, started);
        return response;
    }
}
