// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

package software.amazon.elasticache.integrations.integ;

import java.util.Set;
import java.util.concurrent.CompletableFuture;
import org.opentest4j.AssertionFailedError;
import software.amazon.awssdk.http.ExecutableHttpRequest;
import software.amazon.awssdk.http.HttpExecuteRequest;
import software.amazon.awssdk.http.SdkHttpClient;
import software.amazon.awssdk.http.SdkHttpRequest;
import software.amazon.awssdk.http.apache.ApacheHttpClient;
import software.amazon.awssdk.http.async.AsyncExecuteRequest;
import software.amazon.awssdk.http.async.SdkAsyncHttpClient;
import software.amazon.awssdk.http.nio.netty.NettyNioAsyncHttpClient;
import software.amazon.awssdk.services.dynamodb.DynamoDbAsyncClient;
import software.amazon.awssdk.services.dynamodb.DynamoDbClient;
import software.amazon.elasticache.integrations.session.ElastiCacheIntegrationsClient;

/**
 * The DynamoDB clients of a live run. {@code origin} is a plain client that seeds and checks the
 * table. {@code cached} and {@code cachedAsync} have ElastiCache Integrations installed, through
 * {@code install} and {@code installAsync}. Installing connects, so the whole run shares one of
 * each. Both fail a GetItem, Query, Scan, BatchGetItem, PutItem, DeleteItem or BatchWriteItem that
 * reaches DynamoDB directly instead of through the cache.
 */
final class LiveClients implements AutoCloseable {

    /** Operations the live cache serves. A cached client fails one that reaches DynamoDB directly. */
    private static final Set<String> CACHED_OPERATIONS =
            Set.of("GetItem", "Query", "Scan", "BatchGetItem", "PutItem", "DeleteItem", "BatchWriteItem");

    final LiveSettings settings;
    final DynamoDbClient origin;
    final DynamoDbClient cached;
    final DynamoDbAsyncClient cachedAsync;
    private final SdkHttpClient cachedOrigin;
    private final SdkAsyncHttpClient cachedAsyncOrigin;

    LiveClients() {
        settings = LiveSettings.fromEnvironment();
        origin = DynamoDbClient.builder().region(settings.region()).build();
        cachedOrigin = refuseDirectReads(ApacheHttpClient.create());
        cachedAsyncOrigin = refuseDirectReads(NettyNioAsyncHttpClient.create());
        DynamoDbClient installed = null;
        try {
            installed =
                    ElastiCacheIntegrationsClient.builder()
                            .endpoint(settings.endpoint())
                            .cacheName(settings.cacheName())
                            .userId(settings.userId())
                            .originHttpClient(cachedOrigin)
                            .install(DynamoDbClient.builder().region(settings.region()));
            cachedAsync =
                    ElastiCacheIntegrationsClient.builder()
                            .endpoint(settings.endpoint())
                            .cacheName(settings.cacheName())
                            .userId(settings.userId())
                            .originAsyncHttpClient(cachedAsyncOrigin)
                            .installAsync(DynamoDbAsyncClient.builder().region(settings.region()));
        } catch (RuntimeException | Error e) {
            if (installed != null) {
                installed.close();
            }
            cachedAsyncOrigin.close();
            cachedOrigin.close();
            origin.close();
            throw e;
        }
        cached = installed;
    }

    /**
     * Wraps the origin HTTP client of {@code cached} so a cached operation that falls back fails. The
     * client sends a request through it only when the cache did not serve it, so a call here means
     * the client sent the request to DynamoDB itself.
     */
    private static SdkHttpClient refuseDirectReads(SdkHttpClient delegate) {
        return new SdkHttpClient() {
            @Override
            public ExecutableHttpRequest prepareRequest(HttpExecuteRequest request) {
                requireUncachedOperation(request.httpRequest());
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

    /** Wraps the origin HTTP client of {@code cachedAsync} as the synchronous overload does. */
    private static SdkAsyncHttpClient refuseDirectReads(SdkAsyncHttpClient delegate) {
        return new SdkAsyncHttpClient() {
            @Override
            public CompletableFuture<Void> execute(AsyncExecuteRequest request) {
                try {
                    requireUncachedOperation(request.request());
                } catch (AssertionFailedError e) {
                    request.responseHandler().onError(e);
                    return CompletableFuture.failedFuture(e);
                }
                return delegate.execute(request);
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

    private static void requireUncachedOperation(SdkHttpRequest request) {
        String target = request.firstMatchingHeader("X-Amz-Target").orElse("");
        String operation = target.substring(target.lastIndexOf('.') + 1);
        if (CACHED_OPERATIONS.contains(operation)) {
            throw new AssertionFailedError(
                    operation + " went to DynamoDB directly instead of through the cache");
        }
    }

    @Override
    public void close() {
        // Closes in reverse order, so each cached client closes before its origin HTTP client. The
        // clients do not close an origin HTTP client they were given.
        try (origin;
                cachedAsyncOrigin;
                cachedOrigin;
                cachedAsync;
                cached) {}
    }
}
