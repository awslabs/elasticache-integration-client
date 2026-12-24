// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

package software.amazon.elasticache.integrations.examples;

import software.amazon.awssdk.core.exception.ApiCallTimeoutException;
import software.amazon.awssdk.http.ExecutableHttpRequest;
import software.amazon.awssdk.http.HttpExecuteRequest;
import software.amazon.awssdk.http.SdkHttpClient;
import software.amazon.awssdk.http.SdkHttpRequest;
import software.amazon.awssdk.http.async.AsyncExecuteRequest;
import software.amazon.awssdk.http.async.SdkAsyncHttpClient;
import software.amazon.awssdk.regions.Region;
import software.amazon.awssdk.services.dynamodb.DynamoDbClient;
import software.amazon.awssdk.services.dynamodb.model.AttributeValue;
import software.amazon.awssdk.services.dynamodb.model.DeleteItemRequest;
import software.amazon.awssdk.services.dynamodb.model.GetItemRequest;
import software.amazon.awssdk.services.dynamodb.model.PutItemRequest;
import software.amazon.elasticache.integrations.session.ElastiCacheIntegrationsClient;

import java.net.InetAddress;
import java.net.UnknownHostException;
import java.time.Duration;
import java.util.Collections;
import java.util.LinkedHashMap;
import java.util.Map;
import java.util.UUID;
import java.util.concurrent.CompletableFuture;

/**
 * Configuration and the DynamoDB origin steps shared by the sync and async examples.
 * Closing it deletes the example item and closes the origin client.
 */
final class E2eSupport implements AutoCloseable {

    private static final int ORIGIN_SETTLE_TIMEOUT_MS = 5000;

    final String cacheHost = requiredEnv("ELASTICACHE_CACHE_HOST");
    final String cachePort = env("ELASTICACHE_CACHE_PORT", "6379");
    final String cacheName = requiredEnv("ELASTICACHE_CACHE_NAME");
    // Null selects the client's default IAM user.
    final String cacheUserId = env("ELASTICACHE_CACHE_USER_ID", null);
    final Region region = Region.of(env("AWS_REGION", "us-east-1"));
    final String tableName = env("ELASTICACHE_TABLE_NAME", "ElastiCacheIntegrationsTestTable");

    // A fresh ID makes the first read a cache miss.
    private final Map<String, AttributeValue> key = Collections.singletonMap(
            "id", AttributeValue.builder().s("elasticache-integrations-example-" + UUID.randomUUID()).build());
    private final Map<String, AttributeValue> item = newItem(key);
    private final DynamoDbClient origin = DynamoDbClient.builder().region(region).build();

    ElastiCacheIntegrationsClient.Builder elastiCacheIntegrationsBuilder() {
        return ElastiCacheIntegrationsClient.builder()
                .endpoint(cacheHost + ":" + cachePort)
                .cacheName(cacheName)
                .userId(cacheUserId);
    }

    /**
     * Wraps the origin HTTP client of a cached client so a GetItem that falls back fails. The
     * client sends a request through it only when the cache did not serve it, so a GetItem here
     * means the client sent the read to DynamoDB itself.
     */
    static SdkHttpClient refuseDirectReads(SdkHttpClient delegate) {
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

    /** Wraps the origin HTTP client of a cached async client as the synchronous overload does. */
    static SdkAsyncHttpClient refuseDirectReads(SdkAsyncHttpClient delegate) {
        return new SdkAsyncHttpClient() {
            @Override
            public CompletableFuture<Void> execute(AsyncExecuteRequest request) {
                try {
                    requireUncachedOperation(request.request());
                } catch (IllegalStateException e) {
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
        if (request.firstMatchingHeader("X-Amz-Target").orElse("").endsWith(".GetItem")) {
            throw new IllegalStateException(
                    "GetItem went to DynamoDB directly instead of through the cache");
        }
    }

    /**
     * Fails fast when ELASTICACHE_TUNNEL_HOST is set but {@link TunnelResolverProvider}
     * is not active, for example on a JDK older than 18.
     */
    static void requireTunnelResolution() throws UnknownHostException {
        String tunnelHost = env("ELASTICACHE_TUNNEL_HOST", null);
        if (tunnelHost == null) {
            return;
        }
        String cacheHost = requiredEnv("ELASTICACHE_CACHE_HOST");
        InetAddress resolved = InetAddress.getByName(cacheHost);
        if (!resolved.equals(InetAddress.getByName(tunnelHost))) {
            throw new IllegalStateException(cacheHost + " resolved to " + resolved
                    + " instead of ELASTICACHE_TUNNEL_HOST " + tunnelHost
                    + ". Run the example on JDK 18 or later.");
        }
    }

    GetItemRequest getRequest() {
        return GetItemRequest.builder().tableName(tableName).key(key).build();
    }

    /** Writes the item to DynamoDB and waits until a normal read returns it. */
    void seed() throws InterruptedException {
        origin.putItem(PutItemRequest.builder().tableName(tableName).item(item).build());
        // A normal read right after a write can miss the item, and so can the cache's.
        waitForOrigin(true);
    }

    /**
     * Deletes the item from DynamoDB and waits until a normal read misses it. A cached read that
     * still returns the item is then a cache hit, not a stale read from DynamoDB.
     */
    void deleteFromOrigin() throws InterruptedException {
        origin.deleteItem(DeleteItemRequest.builder().tableName(tableName).key(key).build());
        waitForOrigin(false);
    }

    /**
     * Waits until a normal, eventually consistent DynamoDB read finds the item or misses it. Each
     * read, retries included, is bounded by the time left, and a read that returns after the
     * deadline fails, even when it matches.
     */
    private void waitForOrigin(boolean present) throws InterruptedException {
        long deadline = System.nanoTime() + ORIGIN_SETTLE_TIMEOUT_MS * 1_000_000L;
        while (true) {
            // The SDK rounds apiCallTimeout down to whole ms and treats 0 as no timeout.
            long remainingMs = (deadline - System.nanoTime()) / 1_000_000L;
            if (remainingMs < 1) {
                throw originDidNotSettle(present, null);
            }
            GetItemRequest request = getRequest().toBuilder()
                    .overrideConfiguration(o -> o.apiCallTimeout(Duration.ofMillis(remainingMs)))
                    .build();
            boolean found;
            try {
                found = !origin.getItem(request).item().isEmpty();
            } catch (ApiCallTimeoutException e) {
                throw originDidNotSettle(present, e);
            }
            if (System.nanoTime() > deadline) {
                throw originDidNotSettle(present, null);
            }
            if (found == present) {
                return;
            }
            Thread.sleep(10);
        }
    }

    private IllegalStateException originDidNotSettle(boolean present, Throwable cause) {
        String state = present ? "return" : "stop returning";
        return new IllegalStateException("DynamoDB did not " + state + " " + key.get("id").s()
                + " within " + ORIGIN_SETTLE_TIMEOUT_MS + " ms of the write", cause);
    }

    void requireItem(Map<String, AttributeValue> found) {
        if (!item.equals(found)) {
            throw new IllegalStateException("Expected the cache to return the deleted item, got " + found);
        }
    }

    static void printTimedGet(String label, long startedNanos) {
        System.out.printf("%s: %.1f ms%n", label, (System.nanoTime() - startedNanos) / 1_000_000.0);
    }

    @Override
    public void close() {
        try {
            origin.deleteItem(DeleteItemRequest.builder().tableName(tableName).key(key).build());
        } finally {
            origin.close();
        }
    }

    private static Map<String, AttributeValue> newItem(Map<String, AttributeValue> key) {
        Map<String, AttributeValue> item = new LinkedHashMap<>(key);
        item.put("name", AttributeValue.builder().s("elasticache-integrations-widget").build());
        return item;
    }

    private static String requiredEnv(String name) {
        String value = env(name, null);
        if (value == null) {
            throw new IllegalStateException("Set " + name + ". See .env.example.");
        }
        return value;
    }

    private static String env(String name, String defaultValue) {
        String value = System.getenv(name);
        return value == null || value.isEmpty() ? defaultValue : value;
    }
}
