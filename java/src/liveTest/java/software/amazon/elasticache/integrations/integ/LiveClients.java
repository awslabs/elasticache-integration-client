// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

package software.amazon.elasticache.integrations.integ;

import java.util.Set;
import org.opentest4j.AssertionFailedError;
import software.amazon.awssdk.http.ExecutableHttpRequest;
import software.amazon.awssdk.http.HttpExecuteRequest;
import software.amazon.awssdk.http.SdkHttpClient;
import software.amazon.awssdk.http.apache.ApacheHttpClient;
import software.amazon.awssdk.services.dynamodb.DynamoDbClient;
import software.amazon.elasticache.integrations.session.ElastiCacheIntegrationsClient;

/**
 * The two DynamoDB clients of a live run. {@code origin} is a plain client that seeds and checks
 * the table. {@code cached} has ElastiCache Integrations installed. Installing connects, so the
 * whole run shares one {@code cached} client. {@code cached} fails a GetItem, Query, Scan or
 * BatchGetItem that reaches DynamoDB directly instead of through the cache.
 */
final class LiveClients implements AutoCloseable {

    /** Operations the live cache serves. {@code cached} fails one that reaches DynamoDB directly. */
    private static final Set<String> CACHED_OPERATIONS =
            Set.of("GetItem", "Query", "Scan", "BatchGetItem");

    final LiveSettings settings;
    final DynamoDbClient origin;
    final DynamoDbClient cached;
    private final SdkHttpClient cachedOrigin;

    LiveClients() {
        settings = LiveSettings.fromEnvironment();
        origin = DynamoDbClient.builder().region(settings.region()).build();
        cachedOrigin = refuseDirectReads(ApacheHttpClient.create());
        try {
            cached =
                    ElastiCacheIntegrationsClient.builder()
                            .endpoint(settings.endpoint())
                            .cacheName(settings.cacheName())
                            .userId(settings.userId())
                            .originHttpClient(cachedOrigin)
                            .install(DynamoDbClient.builder().region(settings.region()));
        } catch (RuntimeException | Error e) {
            cachedOrigin.close();
            origin.close();
            throw e;
        }
    }

    /**
     * Wraps the origin HTTP client of {@code cached} so a cached operation that falls back fails. The
     * client sends a request through it only when the cache did not serve it, so a call here means
     * the client sent the request to DynamoDB itself. Writes still go through.
     */
    private static SdkHttpClient refuseDirectReads(SdkHttpClient delegate) {
        return new SdkHttpClient() {
            @Override
            public ExecutableHttpRequest prepareRequest(HttpExecuteRequest request) {
                String target = request.httpRequest().firstMatchingHeader("X-Amz-Target").orElse("");
                String operation = target.substring(target.lastIndexOf('.') + 1);
                if (CACHED_OPERATIONS.contains(operation)) {
                    throw new AssertionFailedError(
                            operation + " went to DynamoDB directly instead of through the cache");
                }
                return delegate.prepareRequest(request);
            }

            @Override
            public String clientName() {
                return delegate.clientName();
            }

            @Override
            public void close() {
                delegate.close();
            }
        };
    }

    @Override
    public void close() {
        try {
            cached.close();
        } finally {
            try {
                // The client does not close an origin HTTP client it was given.
                cachedOrigin.close();
            } finally {
                origin.close();
            }
        }
    }
}
