// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

package software.amazon.elasticache.integrations.integ;

import software.amazon.awssdk.services.dynamodb.DynamoDbClient;
import software.amazon.elasticache.integrations.session.ElastiCacheIntegrationsClient;

/**
 * The two DynamoDB clients of a live run. {@code origin} is a plain client that seeds and checks
 * the table. {@code cached} has ElastiCache Integrations installed. Installing connects, so the
 * whole run shares one {@code cached} client.
 */
final class LiveClients implements AutoCloseable {

    final LiveSettings settings;
    final DynamoDbClient origin;
    final DynamoDbClient cached;

    LiveClients() {
        settings = LiveSettings.fromEnvironment();
        origin = DynamoDbClient.builder().region(settings.region()).build();
        try {
            cached =
                    ElastiCacheIntegrationsClient.builder()
                            .endpoint(settings.endpoint())
                            .cacheName(settings.cacheName())
                            .userId(settings.userId())
                            .install(DynamoDbClient.builder().region(settings.region()));
        } catch (RuntimeException | Error e) {
            origin.close();
            throw e;
        }
    }

    @Override
    public void close() {
        try {
            cached.close();
        } finally {
            origin.close();
        }
    }
}
