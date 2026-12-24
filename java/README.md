# ElastiCache integration client for Java

ElastiCache Integrations provides a caching layer for AWS SDK for Java v2 DynamoDB requests. It connects your DynamoDB client to an ElastiCache Serverless cache, sends supported requests through the cache, and serves cacheable responses.

## Requirements

- JDK 8 or later. **JDK 11 or later is recommended.**
- AWS SDK for Java v2 version 2.21.0 or later.

## Installation

The client is published to Maven Central as [`software.amazon.elasticache:aws-elasticache-integration-client`](https://central.sonatype.com/artifact/software.amazon.elasticache/aws-elasticache-integration-client).

Maven:

```xml
<dependency>
  <groupId>software.amazon.elasticache</groupId>
  <artifactId>aws-elasticache-integration-client</artifactId>
  <version>VERSION</version>
</dependency>
```

Gradle:

```kotlin
implementation("software.amazon.elasticache:aws-elasticache-integration-client:VERSION")
```

## Java modules

The jar is an automatic module named `software.amazon.elasticache.integrations`:

```java
module my.app {
    requires software.amazon.elasticache.integrations;
    requires software.amazon.awssdk.services.dynamodb;
}
```

## Basic Example

Before:

```java
import java.util.Collections;
import software.amazon.awssdk.regions.Region;
import software.amazon.awssdk.services.dynamodb.DynamoDbClient;
import software.amazon.awssdk.services.dynamodb.model.AttributeValue;

public class Main {
    public static void main(String[] args) {
        DynamoDbClient ddb = DynamoDbClient.builder()
                .region(Region.US_EAST_1)
                .build();

        ddb.getItem(r -> r.tableName("Users").key(Collections.singletonMap("id", AttributeValue.fromS("42"))));
        ddb.close();
    }
}
```

After:

```java
import java.util.Collections;
import software.amazon.awssdk.regions.Region;
import software.amazon.awssdk.services.dynamodb.DynamoDbClient;
import software.amazon.awssdk.services.dynamodb.model.AttributeValue;
import software.amazon.elasticache.integrations.session.ElastiCacheIntegrationsClient;

public class Main {
    public static void main(String[] args) {
        DynamoDbClient ddb = ElastiCacheIntegrationsClient.builder()
                .endpoint("my-cache-abc123.serverless.use1.cache.amazonaws.com:6379")
                .cacheName("my-cache")
                .install(DynamoDbClient.builder()
                        .region(Region.US_EAST_1));

        ddb.getItem(r -> r.tableName("Users").key(Collections.singletonMap("id", AttributeValue.fromS("42")))); // unchanged
        ddb.close(); // also disconnects the cache
    }
}
```

The only change to your application is building the client through `install(...)`; see [Configuration](#configuration) for its options. Everything else stays the same: you call DynamoDB exactly as before, and the ElastiCache Integrations layer in front of it serves what it can from the cache.

`install` connects to the cache before it returns. If it cannot connect or [authenticate](#authentication), it throws instead of returning a client that never caches.

Each call to `install` or `installAsync` builds a new SDK client with its own cache session. You can reuse the SDK builder after the call returns or throws. Use separate builders for concurrent installations because AWS SDK builders are mutable and single-threaded.

## How it works

- **You choose what is cached.** Requests for the tables and operations you choose go through the cache; everything else goes to DynamoDB as it would without ElastiCache Integrations. See [Request routing](#request-routing).
- **The cache going down does not take your application down.** If the connection to the cache is lost, the client reconnects in the background, and meanwhile requests go to DynamoDB as they would without ElastiCache Integrations in the middle. Once the connection is back, so is the caching layer. See [Reconnection and fallback](#reconnection-and-fallback) for the full details, and [Configuration](#configuration) to change how long requests wait and fall back.
- **Closing the client also disconnects the cache.**

## Examples

### Asynchronous client

Use `installAsync` with an asynchronous builder. Its own options are in [Configuration](#configuration):

```java
DynamoDbAsyncClient ddb = ElastiCacheIntegrationsClient.builder()
        .endpoint("my-cache-abc123.serverless.use1.cache.amazonaws.com:6379")
        .cacheName("my-cache")
        .installAsync(DynamoDbAsyncClient.builder().region(Region.US_EAST_1));

CompletableFuture<GetItemResponse> item = ddb.getItem(r -> r.tableName("Users").key(Collections.singletonMap("id", AttributeValue.fromS("42"))));
```

### Your own HTTP settings for DynamoDB

Requests that do not go to the cache use an HTTP client to reach DynamoDB. To set its timeouts or connection pool, build it yourself and pass it as [`originHttpClient`](#configuration), not on the DynamoDB builder. This needs the `software.amazon.awssdk:apache-client` dependency:

```java
SdkHttpClient http = ApacheHttpClient.builder()
        .connectionTimeout(Duration.ofSeconds(1))
        .socketTimeout(Duration.ofSeconds(2))
        .build();

DynamoDbClient ddb = ElastiCacheIntegrationsClient.builder()
        .endpoint("my-cache-abc123.serverless.use1.cache.amazonaws.com:6379")
        .cacheName("my-cache")
        .originHttpClient(http)
        .install(DynamoDbClient.builder().region(Region.US_EAST_1));
```

## Configuration

The Javadoc of each builder method has the full details.

Options on `ElastiCacheIntegrationsClient.builder()`:

| Option | Default | Meaning |
|---|---|---|
| `endpoint(String)` | required | The cache endpoint, as `host:port`. |
| `cacheName(String)` | required | The ElastiCache Serverless cache name. |
| `userId(String)` | `default.iam-user` | The ElastiCache IAM user. See [Authentication](#authentication). |
| `caCerts(Path)` | system trust store | A CA bundle to verify the cache's certificate with. |
| `originHttpClient(SdkHttpClient)` | SDK default | The HTTP client for requests that go to DynamoDB. |
| `originAsyncHttpClient(SdkAsyncHttpClient)` | SDK default | The same, for `installAsync`. |
| `asyncExecutor(Executor)` | 100 daemon threads | Runs the cache requests of `installAsync`, which block, off the SDK's event-loop threads. |
| `asyncMaxBufferedRequestBytes(int)` | 16 MiB | The largest request body `installAsync` buffers for the cache. A larger one goes to DynamoDB. |
| `asyncMaxConcurrentBodyCollectors(int)` | 8 | How many request bodies `installAsync` buffers at once. |
| `clientConfiguration(...)` | all defaults | The options below. |

Options on `ElastiCacheIntegrationsClientConfiguration.builder()`:

| Option | Default | Meaning |
|---|---|---|
| `cacheRequestTimeoutMs(long)` | 5000 | How long to wait for the cache to answer a request. See [Errors](#errors) for what a timeout looks like. |
| `connectionTimeoutMs(long)` | 5000 | How long to try connecting at startup, and how long a request waits for a lost connection to come back. See [Reconnection and fallback](#reconnection-and-fallback). |
| `fallbackDurationSeconds(long)` | no limit | How long cache-routed requests may fall back to DynamoDB while the cache is unreachable. `0` disables fallback. See [Reconnection and fallback](#reconnection-and-fallback). |
| `cachePolicyOverrides(Map)` | none | What to cache and for how long. See [Cache policy overrides](#cache-policy-overrides). |
| `cachePolicyTimeoutSeconds(long)` | 3600 | How long the client keeps using a cache policy the cache has not confirmed. See [Cache policy timeout](#cache-policy-timeout). |
| `iamTokenRefreshDelaySeconds(long)` | 300 | How long after a token is issued a replacement is signed in the background. 1 to 879. See [Authentication](#authentication). |
| `connectionPoolSize(int)` | 32 | How many connections to the cache the client opens. At least 1. See [Connections](#connections). |

### Cache policy overrides

| Key | Meaning |
|---|---|
| `cached_tables` | The tables to cache. Empty or absent means all tables. |
| `cached_operations` | The operations to cache, such as `GetItem` or `Query`. Empty or absent means all of them. |
| `item_ttl`, `item_negative_ttl`, `query_ttl`, `scan_ttl` | How long each kind of entry lives. `item_negative_ttl` covers "this item does not exist". |
| `item_write_behavior` | How a write updates the cached item. |
| `table_overrides` | The settings above for one table, keyed by table name. |

### Example

```java
import java.time.Duration;
import java.util.Arrays;
import java.util.Collections;
import java.util.HashMap;
import java.util.Map;
import software.amazon.awssdk.auth.credentials.ProfileCredentialsProvider;
import software.amazon.awssdk.regions.Region;
import software.amazon.awssdk.services.dynamodb.DynamoDbClient;
import software.amazon.awssdk.services.dynamodb.DynamoDbClientBuilder;
import software.amazon.awssdk.services.dynamodb.model.AttributeValue;
import software.amazon.elasticache.integrations.exception.ElastiCacheIntegrationsError;
import software.amazon.elasticache.integrations.session.ElastiCacheIntegrationsClient;
import software.amazon.elasticache.integrations.session.ElastiCacheIntegrationsClientConfiguration;

public class Main {
    public static void main(String[] args) {
        // Your DynamoDB client, configured as usual. install keeps all of it.
        DynamoDbClientBuilder dynamoDb = DynamoDbClient.builder()
                .region(Region.US_EAST_1)
                .credentialsProvider(ProfileCredentialsProvider.create("prod"))
                .overrideConfiguration(o -> o.apiCallTimeout(Duration.ofSeconds(3)));

        // Cache only the Users and Sessions tables, and set their item lifetime.
        Map<String, Object> overrides = new HashMap<>();
        overrides.put("cached_tables", Arrays.asList("Users", "Sessions"));
        overrides.put("item_ttl", 60);

        DynamoDbClient ddb;
        try {
            ddb = ElastiCacheIntegrationsClient.builder()
                    .endpoint("my-cache-abc123.serverless.use1.cache.amazonaws.com:6379")
                    .cacheName("my-cache")
                    .clientConfiguration(ElastiCacheIntegrationsClientConfiguration.builder()
                            .cacheRequestTimeoutMs(2_000)   // wait at most 2 s for the cache
                            .fallbackDurationSeconds(60)    // requests may go to DynamoDB for 60 s while the cache is unreachable
                            .cachePolicyOverrides(overrides)
                            .build())
                    .install(dynamoDb);
        } catch (ElastiCacheIntegrationsError e) {
            // The cache could not be reached or rejected the credentials. Run without it.
            System.err.println("Starting without the cache: " + e.getMessage());
            ddb = dynamoDb.build();
        }

        ddb.getItem(r -> r.tableName("Users").key(Collections.singletonMap("id", AttributeValue.fromS("42"))));
        ddb.close();
    }
}
```

## Request routing

Requests for the tables and operations you choose in [`cachePolicyOverrides`](#cache-policy-overrides) go through the cache. Without overrides, all of them do. Every other request goes straight to DynamoDB, with no round trip to the cache.

CEL routing predicates reserve `service`, `operation`, `method`, `url`, `headers`, and `body` for request values. The client logs a warning when it ignores a policy variable with a reserved name.

Requests with a request-level credentials provider or credentials identity provider in `overrideConfiguration` always go straight to DynamoDB, even when `fallbackDurationSeconds` is `0`. The cache connection uses the client-level identity, so bypassing the cache lets the AWS SDK sign and authorize the request with its overridden identity.

## Connections

The client opens [`connectionPoolSize`](#configuration) connections to the cache, 32 by default. Each request goes to the less busy of two connections picked at random, and a connection that is connected beats one that is not, so requests from many threads are sent at the same time. Each connection allows 100 requests in flight, so the client allows `connectionPoolSize` × 100 in total. When the connection picked is full, the request goes to the least busy connection that is connected. With `installAsync`, the [`asyncExecutor`](#configuration) also limits how many requests are in flight: the default has 100 threads.

Each connection reconnects, refreshes its [cache policy](#cache-policy-timeout) and signs in again on its own, and each has a reader thread and two background threads for the refresh and the sign-in. A request goes to a connection that is down only when every connection is down, and then follows [Reconnection and fallback](#reconnection-and-fallback). A change to the cache policy reaches each connection at its next refresh, so for a short time some connections may use the old policy.

`install` opens all the connections at the same time. If any one of them fails, `install` closes them all and throws, as [at startup](#reconnection-and-fallback) with one connection.

## Cache policy timeout

The client confirms its cache policy with the cache periodically. If those confirmations fail, the client keeps using the last policy the cache confirmed. [`cachePolicyTimeoutSeconds`](#configuration) limits how long: once a refresh fails after that much time without a confirmation, the client drops the connection and reconnects, which fetches a fresh policy. Meanwhile requests follow [Reconnection and fallback](#reconnection-and-fallback). A successful refresh restarts the window, so a healthy connection is never dropped.

## Reconnection and fallback

**When the connection is lost.** The client starts reconnecting at once, in the background, even if the application is idle. Each attempt opens a new TLS connection, signs in with the current [IAM token](#authentication) and gets the current [cache policy](#request-routing). Attempts back off and continue until one succeeds or the client is closed.

The periodic cache policy and authentication schedules continue across reconnects and skip work while there is no live connection. If the cache supplies a different policy refresh interval during reconnect, it applies to delays scheduled after the current wait.

**Requests during an outage.** A request the cache would serve first waits for the connection to come back, up to [`connectionTimeoutMs`](#configuration). This wait is per outage, not per request: a request that arrives later in the same outage waits only for what is left of it. If the connection comes back in time, the request is served from the cache.

**After the wait.** If the connection is still down, the request goes to DynamoDB for as long as [`fallbackDurationSeconds`](#configuration) allows, counted from the end of the wait. The default has no limit, a positive value allows that many seconds, and `0` never allows it. Once the window ends, the request fails with a [retryable error](#errors) for the SDK to handle. A write sent to DynamoDB this way can leave a stale entry in the cache until its [TTL](#cache-policy-overrides) expires.

**A request already sent when the connection drops.** It fails with a [retryable error](#errors), whatever its operation, the same as when the connection to DynamoDB drops without the cache. Your SDK retry settings decide whether it is sent again, and the retry goes through the same wait and fallback window as any other request. As without the cache, a retried write may be applied twice if the first attempt reached DynamoDB.

**At startup.** `install` keeps trying to connect until [`connectionTimeoutMs`](#configuration) has passed, then throws the last attempt's failure: `ElastiCacheIntegrationsConnectionError` if it could not connect, `ElastiCacheIntegrationsAuthError` if the cache rejected its credentials, or `ElastiCacheIntegrationsOverridesRejected` if the cache rejected the [cache policy overrides](#cache-policy-overrides). It never returns a client that is not connected to the cache.

## Errors

Retries work as they do without the cache: your SDK retry settings decide whether, and how many times, a request is retried. A request that times out or fails because the cache could not complete it can be retried, for any operation. As without the cache, a retried write may be applied twice if the first attempt reached DynamoDB.

Your application handles these failures as it does without the cache: once the SDK's retries run out, you get the same `SdkClientException`. That includes the cache being unreachable when requests may not go to DynamoDB (see [`fallbackDurationSeconds`](#configuration)).

Errors specific to the cache all extend `ElastiCacheIntegrationsError`. For example, `install` throws one when it cannot connect to the cache:

```java
try {
    ddb = ElastiCacheIntegrationsClient.builder()
            .endpoint("my-cache-abc123.serverless.use1.cache.amazonaws.com:6379")
            .cacheName("my-cache")
            .install(dynamoDb);
} catch (ElastiCacheIntegrationsError e) {
    ddb = dynamoDb.build(); // run without the cache
}
```

Before it connects, `install` throws `ElastiCacheIntegrationsConfigError`, which extends `ElastiCacheIntegrationsError`, when an option is missing or not usable, such as an unset `endpoint` or `cacheName`.

## Authentication

The client signs in to the cache with an IAM authentication token, using the region and credentials of the DynamoDB client you pass to `install`. See the [Configuration example](#example) for a client with its own credentials provider. The cache is accessed as the same identity as your DynamoDB requests, and credential rotation (SSO, assumed roles, container and instance credentials) keeps working.

That identity needs the `elasticache:Connect` permission on the cache and on the ElastiCache user ([`userId`](#configuration), `default.iam-user` by default).

Tokens are valid for 15 minutes. The client signs a replacement in the background before the current one expires. About every 15 minutes, it also authenticates each live connection again with the current token. If the cache rejects the new token, the connection stays open with its current authentication, and the client signs another token and tries again, with backoff. If the cache does not answer the `AUTH` in time, or replies with neither `OK` nor an error, the client drops the connection and [reconnects](#reconnection-and-fallback). Set [`iamTokenRefreshDelaySeconds`](#configuration) to change when the replacement is signed.

Token signing and refresh come from the [ElastiCache developer toolkit](https://central.sonatype.com/artifact/software.amazon.elasticache/developer-toolkit-elasticache).

## Who can read cached data

Cached DynamoDB responses are stored in your cache. Any client that can connect and authenticate to the cache can read them, whatever its DynamoDB permissions. DynamoDB checks permissions only when the cache calls DynamoDB, on a miss or a write.

- An entry stays readable until its TTL expires. The TTL is the value the client set in `item_ttl`, `item_negative_ttl`, `query_ttl` or `scan_ttl`, or the default when it set none: 300 seconds for items, and 60 seconds for missing items, Query pages and Scan pages. A TTL can be up to 2147483647 seconds (about 68 years). One client's TTL applies to every client that reads the entry.
- Revoking a principal's DynamoDB access does not remove entries already cached. Changes made to the table without going through the cache also stay hidden until the entry expires.
- IAM conditions such as `dynamodb:LeadingKeys` and `dynamodb:Attributes` are checked only when the cache calls DynamoDB, not when it serves a cached entry.

If principals with different DynamoDB access share a cache, use a separate cache for each group. Keep TTLs as short as your workload allows.

## Logging

The client logs through `java.util.logging`, under `software.amazon.elasticache.integrations`.

## Development

See [DEVELOPER.md](DEVELOPER.md) for building, testing and releasing the client.
