# ElastiCache integration client for .NET

ElastiCache Integrations provides a caching layer for AWS SDK for .NET v4 DynamoDB requests. It connects your DynamoDB client to an ElastiCache Serverless cache, sends supported requests through the cache, and serves cacheable responses. The .NET client is in preview.

## Requirements

- .NET 8 SDK to build the examples. The library targets `net8.0` and CI exercises it on .NET 8 and .NET 10.
- SDK 8.0.426 or a later patch in the 8.0.4xx feature band to run `dotnet pack` or the package verifier from `dotnet/`. [`global.json`](global.json) selects the SDK with `latestPatch`. An installation with only the .NET 9 or 10 SDK fails SDK selection in this directory.
- AWS SDK for .NET v4. The preview package requires `AWSSDK.DynamoDBv2` 4.0.107.3 or later and `AWSSDK.Core` 4.0.102.11 or later. NuGet restores both as dependencies.

## Installation

Use the directory containing the validated `Amazon.ElastiCache.Integrations.0.0.1-preview.nupkg` as a local NuGet feed. To build a candidate from this checkout, run the package validation and pack the library from the `dotnet/` directory.

```sh
python3 test/verify_package.py
dotnet pack src/Amazon.ElastiCache.Integrations -c Release -o /absolute/path/to/package-feed
```

From a separate directory, create a clean console project and restore the exact candidate version. The local feed supplies the preview and NuGet.org supplies its dependencies.

```sh
dotnet new console -n CacheExample -f net8.0 --no-restore
cd CacheExample
dotnet add package Amazon.ElastiCache.Integrations --version '[0.0.1-preview]' --no-restore
dotnet restore --source /absolute/path/to/package-feed --source https://api.nuget.org/v3/index.json
```

## Basic Example

Use a DynamoDB table named `Users` in `us-east-1` with a string partition key named `id` and no sort key. Add an item with `id` set to `42`, or adjust the request to match an existing item. Each example is a complete `Program.cs` for the console project above. See [Authentication](#authentication) for AWS credentials and permissions.

### Before

Create a standard DynamoDB client.

```csharp
using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime.Credentials;

var credentials = DefaultAWSCredentialsIdentityResolver.GetCredentials();
var config = new AmazonDynamoDBConfig { RegionEndpoint = RegionEndpoint.USEast1 };

using var dynamodb = new AmazonDynamoDBClient(credentials, config);

var response = await dynamodb.GetItemAsync(new GetItemRequest
{
    TableName = "Users",
    Key = new Dictionary<string, AttributeValue> { ["id"] = new() { S = "42" } },
});
Console.WriteLine(response.Item is { Count: > 0 } item ? item["id"].S : "Item not found.");
```

### After

Create the client with `CreateDynamoDBClientAsync` and supply the cache options. Use an ElastiCache Serverless for Valkey cache with DynamoDB caching enabled and a policy that permits `GetItem` for the table. Run the app from a network that can reach the cache's TLS endpoint and DynamoDB. [Set up DynamoDB caching](https://docs.aws.amazon.com/AmazonElastiCache/latest/dg/ddb-caching-getting-started.html)

```csharp
using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.ElastiCache.Integrations;
using Amazon.Runtime.Credentials;

var credentials = DefaultAWSCredentialsIdentityResolver.GetCredentials();
var config = new AmazonDynamoDBConfig { RegionEndpoint = RegionEndpoint.USEast1 };

var cacheOptions = new ElastiCacheIntegrationsClientOptions
{
    Endpoint = "my-cache-abc123.serverless.use1.cache.amazonaws.com:6379",
    CacheName = "my-cache",
    Region = "us-east-1",
};

await using var dynamodb = await ElastiCacheIntegrationsClient.CreateDynamoDBClientAsync(
    credentials, config, cacheOptions);

var response = await dynamodb.GetItemAsync(new GetItemRequest
{
    TableName = "Users",
    Key = new Dictionary<string, AttributeValue> { ["id"] = new() { S = "42" } },
});
Console.WriteLine(response.Item is { Count: > 0 } item ? item["id"].S : "Item not found.");
```

Replace the example endpoint and cache name with your own. Keep `Region` and `RegionEndpoint` set to the Region of the cache and table.

Run either example with `dotnet run --no-restore`. It prints `42` when the item exists.

## How it works

- **You choose what is cached.** The cache policy determines which tables and operations use the cache. Other requests go directly to DynamoDB. See [Request routing](#request-routing).
- **The client reconnects in the background.** If the cache connection is lost, eligible requests can go to DynamoDB according to the configured fallback window. See [Reconnection and fallback](#reconnection-and-fallback).
- **Closing the client also disconnects the cache.** Reuse the client for subsequent requests and dispose it when the application no longer needs it.

## Configuration

| Option | Default | Meaning |
| --- | --- | --- |
| `Endpoint` | required | Cache endpoint as `host:port`. |
| `CacheName` | required | ElastiCache resource name used for IAM signing. |
| `Region` | required | AWS Region of the cache and the table. `CreateDynamoDBClientAsync` throws `ElastiCacheIntegrationsConfigurationException` if `AmazonDynamoDBConfig.RegionEndpoint` is a different Region. |
| `UserId` | `default.iam-user` | IAM-enabled ElastiCache user ID. See [Authentication](#authentication). |
| `CaCertificates` | system trust store | Custom trusted root certificates for cache TLS. These replace the system trust store. |
| `TlsServerName` | endpoint host | Name used for TLS SNI and certificate verification. |
| `CachePolicyOverrides` | none | What to cache and for how long. See [Cache policy overrides](#cache-policy-overrides). |
| `ConnectTimeoutMs` | 5000 | TCP and TLS timeout in milliseconds within a connection attempt. |
| `CacheRequestTimeoutMs` | 5000 | Time in milliseconds to send a cache request and receive its reply. |
| `ReauthIntervalSeconds` | 900 | Interval in seconds between successful IAM authentications. |
| `CachePolicyTimeoutSeconds` | 3600 | Time in seconds to keep using a policy that the cache has stopped confirming. See [Cache policy timeout](#cache-policy-timeout). |
| `Reconnect.AttemptTimeoutMs` | 5000 | Time in milliseconds for startup, each reconnect attempt, and the shared outage wait. |
| `Reconnect.FallbackDurationSeconds` | `null` (no limit) | How long in seconds eligible requests can go directly to DynamoDB after the reconnect wait. See [Reconnection and fallback](#reconnection-and-fallback). |
| `Reconnect.BaseDelayMs` | 100 | Initial reconnect backoff delay in milliseconds. |
| `Reconnect.MaxDelayMs` | 3200 | Maximum reconnect backoff delay in milliseconds before jitter. |
| `Reconnect.Jitter` | 0.2 | Fraction of each delay used for random jitter. |

### Cache policy overrides

Set these properties on `ElastiCacheIntegrationsOverrides` and pass it as `CachePolicyOverrides`. Unset properties use server defaults.

| Key | .NET property | Meaning |
| --- | --- | --- |
| `cached_tables` | `CachedTables` | Tables to cache. Empty or absent means all tables. |
| `cached_operations` | `CachedOperations` | Operations to cache, such as `GetItem` and `Query`. Empty or absent means all operations. |
| `item_ttl` | `ItemTtl` | Lifetime of a cached item in seconds. |
| `item_negative_ttl` | `ItemNegativeTtl` | Lifetime in seconds of a cached response for a missing item. `0` disables negative caching. |
| `query_ttl` | `QueryTtl` | Lifetime of a cached Query page in seconds. |
| `scan_ttl` | `ScanTtl` | Lifetime of a cached Scan page in seconds. |
| `item_write_behavior` | `ItemWriteBehavior` | How a write updates cached items. Values are `InvalidateOnly`, `UpdateCached`, and `UpdateCachedAndStoreFullItem`. |
| `table_overrides` | `TableOverrides` | Per-table TTLs and write behavior, keyed by table name. Use `CachedTables` to set the table allowlist. |

## Request routing

The cache supplies CEL predicates that determine which DynamoDB operations and requests it serves. One predicate must match. An evaluation error makes that predicate a non-match. An invalid predicate causes startup to fail or leaves the last confirmed config in force during refresh. Cache misses are resolved by ElastiCache and delivered to the SDK as deferred responses.

CEL routing predicates reserve `service`, `operation`, `method`, `url`, `headers`, and `body` for request values. The client logs a warning when it ignores a policy variable with a reserved name. The event is `ReservedPredicateVariable`.

Predicate declines, requests with non-bufferable content, and requests that exceed the 16 MiB cache frame limit go directly to DynamoDB as originally signed. Direct synchronous HTTP calls also use the SDK's origin path. These routing decisions apply regardless of the fallback setting.

The cache serves requests as the identity that signed in to it, so it serves only requests signed with the access key of the `credentials` passed to `CreateDynamoDBClientAsync`. The integration stays installed on the `AmazonDynamoDBConfig`. Another client created from that configuration, or from one passed to `Handle.Attach`, uses the cache only for requests signed with the same access key. Requests signed with other credentials go directly to DynamoDB, where IAM authorizes them, and the client writes a `RequestSignedWithOtherCredentials` warning. A request also goes directly to DynamoDB when reading those `credentials` to compare the key fails.

Requests that go directly to DynamoDB use an HTTP handler built from these `AmazonDynamoDBConfig` settings: `GetWebProxy()`, `ProxyCredentials`, `ConnectTimeout`, `MaxConnectionsPerServer`, and `AllowAutoRedirect`. With AWSSDK.Core 4.1.1 or later, the handler also trusts the certificates in `AWS_CA_BUNDLE`, as the SDK's own HTTP client does. If a later AWSSDK.Core version changes how it applies `AWS_CA_BUNDLE`, those requests fail with `ElastiCacheIntegrationsConfigurationException` while the variable is set. They do not fall back to the system trust store.

## Cache policy timeout

The client periodically confirms its policy with the cache. A successful refresh renews the policy, including when the cache replies that there is no update. If a refresh fails, the client uses the last confirmed policy. When a refresh fails after `CachePolicyTimeoutSeconds` without confirmation, the client drops the connection and reconnects to obtain a fresh policy. Requests during that outage follow [Reconnection and fallback](#reconnection-and-fallback).

## Reconnection and fallback

**When the connection is lost.** The client starts reconnecting in the background. Each attempt opens a new TLS connection, authenticates with a fresh IAM token, and fetches the current cache policy. Attempts back off and continue until one succeeds or the client closes.

**Requests during an outage.** The client uses the last confirmed policy to identify requests that can go straight to DynamoDB. Requests eligible for caching wait up to `Reconnect.AttemptTimeoutMs` from the time the connection dropped. A request that arrives later waits only for the remaining time. If the connection returns in time, the client checks the new policy before sending.

**After the wait.** If the connection is still down, `Reconnect.FallbackDurationSeconds` controls how long eligible requests go directly to DynamoDB. The default `null` and negative values allow fallback for the rest of the outage. A positive value allows that many seconds from the end of the wait. `0` disables fallback for cache failures. When fallback is unavailable, the SDK receives `ElastiCacheIntegrationsCacheUnavailableException` and can retry it. A write sent directly to DynamoDB during fallback can leave cached data stale until its TTL expires.

**A request already sent when the connection drops.** The SDK receives a retryable transport error. SDK retry settings decide whether to send the request again. A retried write may be applied twice if the first attempt reached DynamoDB. The SDK also receives a retryable transport error for a cache request timeout after sending, connection loss while waiting for capacity, or an `ORIGIN_ERROR` or `INTERNAL_ERROR` reply on a healthy connection.

**At startup.** `CreateDynamoDBClientAsync` connects to the cache, authenticates, and loads its policy before returning. It retries connection failures within `Reconnect.AttemptTimeoutMs` and throws `ElastiCacheIntegrationsConnectionException` if it runs out of time. An IAM rejection raises `ElastiCacheIntegrationsAuthException`. A cache policy overrides rejection raises `ElastiCacheIntegrationsOverridesRejectedException`.

Each SDK configuration can have one installation in progress. An overlapping installation on the same configuration throws `ElastiCacheIntegrationsConfigurationException` before opening another cache connection. You can retry with the same configuration after startup fails. After a successful installation, use a fresh configuration to create another cache session.

## Errors

If the cache has no free slot, a request can wait for capacity while reserving a quarter of `CacheRequestTimeoutMs` for the reply. If it runs out of time before it can send, it goes directly to DynamoDB unless `Reconnect.FallbackDurationSeconds` is `0`. An `AUTH_ERROR` reply to a DynamoDB request starts reconnection. That rejected request can go directly to DynamoDB immediately if the fallback policy permits it.

To continue with a plain DynamoDB client after an ElastiCache startup error, replace the client creation in the [After example](#after) with the following. The base exception covers connection failures, IAM rejections, and overrides rejections. It also covers invalid configuration and unevaluable routing predicates.

The factory throws `ElastiCacheIntegrationsConfigurationException` before connecting for invalid options, such as a malformed `Endpoint`, when `Region` differs from the SDK configuration's `RegionEndpoint`, or when the SDK configuration already has an `HttpClientFactory`. It throws `ElastiCacheIntegrationsConfigUnevaluableException` if the cache supplies a policy whose routing predicates cannot be compiled. The catch below logs these errors and continues without caching.

```csharp
using var dynamodb = await CreateClientAsync();

async Task<AmazonDynamoDBClient> CreateClientAsync()
{
    try
    {
        return await ElastiCacheIntegrationsClient.CreateDynamoDBClientAsync(
            credentials, config, cacheOptions);
    }
    catch (ElastiCacheIntegrationsException error)
    {
        Console.Error.WriteLine($"Could not initialize ElastiCache ({error.GetType().Name}). Using DynamoDB directly.");
        if (error is ElastiCacheIntegrationsConfigurationException or ElastiCacheIntegrationsConfigUnevaluableException)
        {
            Console.Error.WriteLine(error.Message);
        }

        return new AmazonDynamoDBClient(credentials, config);
    }
}
```

## Authentication

Make AWS credentials available to the SDK's default credential chain, for example through a configured AWS profile or the workload's IAM role. The client uses the supplied credential provider for DynamoDB requests and to sign IAM tokens for the cache. Use an IAM-enabled ElastiCache user from the group associated with the cache. The client defaults to `default.iam-user`. Set `UserId` if you use a different ElastiCache user. [AWS SDK credential resolution](https://docs.aws.amazon.com/sdk-for-net/v4/developer-guide/creds-assign.html) · [ElastiCache IAM authentication](https://docs.aws.amazon.com/AmazonElastiCache/latest/dg/auth-iam.html)

Grant the application's IAM identity `elasticache:Connect` on both the cache and the ElastiCache user. Also grant the DynamoDB permissions for the operations the app calls, including direct requests during fallback. The following policy covers the example. Replace the Region, account ID, and resource names with yours.

```json
{
  "Version": "2012-10-17",
  "Statement": [
    {
      "Effect": "Allow",
      "Action": "elasticache:Connect",
      "Resource": [
        "arn:aws:elasticache:us-east-1:123456789012:serverlesscache:my-cache",
        "arn:aws:elasticache:us-east-1:123456789012:user:default.iam-user"
      ]
    },
    {
      "Effect": "Allow",
      "Action": "dynamodb:GetItem",
      "Resource": "arn:aws:dynamodb:us-east-1:123456789012:table/Users"
    }
  ]
}
```

The client verifies the cache's TLS certificate and hostname before signing in. It signs a fresh token for the initial authentication and for each reauthentication. If reauthentication is rejected, or the credential provider fails or takes longer than `CacheRequestTimeoutMs`, the client retries with backoff on the open connection. The connection closes only when the cache does not answer `AUTH` within `CacheRequestTimeoutMs` or sends an unexpected reply.

## Who can read cached data

Cached DynamoDB responses are stored in your cache. Any client that can connect and authenticate to the cache can read them, whatever its DynamoDB permissions. DynamoDB checks permissions only when the cache calls DynamoDB, on a miss or a write.

- An entry stays readable until its TTL expires. The TTL is the value the client set in `ItemTtl`, `ItemNegativeTtl`, `QueryTtl` or `ScanTtl`, or the default when it set none: 300 seconds for items, and 60 seconds for missing items, Query pages and Scan pages. A TTL can be up to 2147483647 seconds (about 68 years). One client's TTL applies to every client that reads the entry.
- Revoking a principal's DynamoDB access does not remove entries already cached. Changes made to the table without going through the cache also stay hidden until the entry expires.
- IAM conditions such as `dynamodb:LeadingKeys` and `dynamodb:Attributes` are checked only when the cache calls DynamoDB, not when it serves a cached entry.

If principals with different DynamoDB access share a cache, use a separate cache for each group. Keep TTLs as short as your workload allows.

## Logging

The client emits diagnostic events through the `Amazon-ElastiCache-Integrations` .NET `EventSource`. Use an `EventListener` or `dotnet-trace` to capture them. A server error reply contributes only its code to a payload, because its text can echo what the client sent. Other failures appear as their exception message, which can come from the credential provider or the operating system. `ReauthenticationFailed` is written for the 1st, 100th, 200th, and so on consecutive failure, as in the other clients.

| Event | Level | Written when |
| --- | --- | --- |
| `ConfigRefreshRejected` | Error | The cache rejects the overrides during a config refresh. |
| `RefreshConfigUnevaluable` | Error | A config refresh supplies an unevaluable CEL predicate. |
| `ReconnectConfigUnevaluable` | Error | A reconnect supplies an unevaluable CEL predicate. |
| `ReconnectConfigRejected` | Error | The cache rejects the overrides during a reconnect. |
| `ReservedPredicateVariable` | Warning | A predicate variable uses a reserved name and is ignored. |
| `RequestSignedWithOtherCredentials` | Warning | A request signed with other credentials goes directly to DynamoDB. Written for the 1st, 100th, 200th, and so on such request. |
| `ConnectionLost` | Warning | The cache connection closes. The payload is the reason. |
| `ReauthenticationFailed` | Warning | Reauthentication fails. The payload is the error and the number of consecutive failures. |
| `ConfigRefreshFailed` | Warning | A config refresh fails for a reason other than the error events above. The payload is the error. |
| `StaleConfigDropped` | Warning | The client drops the connection because `CachePolicyTimeoutSeconds` passed without a confirmed policy. |
| `Reconnected` | Informational | A reconnect succeeds. The payload is the number of attempts it took. |
| `ReconnectFailed` | Verbose | A reconnect attempt fails. The payload is the attempt number, the error, and the delay in seconds before the next attempt. |

## Cache runtime

`ElastiCacheIntegrationsCache` is public so callers can use the standalone runtime directly with their own routing policy.

`Install`, `Attach`, and `CreateDynamoDBClient` also support caller-supplied interceptors.

Open an `ElastiCacheIntegrationsCache` with `ElastiCacheIntegrationsClientOptions` and an AWS SDK `AWSCredentials` provider. Supply the cache endpoint (`host:port`), cache name, and AWS region. `UserId` defaults to `default.iam-user`. Use the same credential provider and region as the origin SDK client so cache traffic runs under the intended identity.

The runtime verifies the cache certificate and host name over TLS. `CaCertificates` can supply custom trusted roots and `TlsServerName` can supply the verified host name. The ElastiCache developer toolkit validates the cache name and user ID and normalizes them to lowercase. It signs a fresh IAM token for `HELLO 3 AUTH`, then sends the configured policy overrides with `aws.config`. An IAM rejection during startup raises `ElastiCacheIntegrationsAuthException`. Reauthentication signs a fresh token and sends `AUTH` on the open connection. `CurrentConfig` exposes the latest server config. The server's refresh interval controls when the runtime checks for new config.

`SendAsync` accepts an `ElastiCacheIntegrationsRequest` containing the HTTP method, URL, headers, body, service and operation. The runtime drops origin signing headers and returns the HTTP status, headers and body from either an in-band reply or a deferred RESP3 reply. The caller owns routing decisions and can use the existing SDK interception seam to integrate its own policy.

`Reconnect.AttemptTimeoutMs` sets one deadline for startup, including IAM token generation, `HELLO 3 AUTH`, initial `aws.config`, retries of connection failures, and backoff. During an outage, standalone `SendAsync` calls wait until the shared deadline measured from connection loss and then fail while the cache is still disconnected. The exception includes the last reconnect error when available. Background reconnect gets a fresh deadline for each attempt and keeps trying with exponential backoff, capped before applying jitter. Within a connection attempt, `ConnectTimeoutMs` also bounds TCP and TLS. Once connected, `CacheRequestTimeoutMs` bounds cache requests, reauthentication, and config refresh. Both refresh and reauthentication run on independent jittered schedules for the life of the session.

The runtime accepts up to 100 concurrent requests and up to 16 MiB per RESP frame. Standalone `SendAsync` calls above the concurrency limit fail before encoding. Connection loss, an invalid frame, a timeout while waiting for an in-band reply, or cancellation while a command is being written closes the connection and fails pending requests. If the caller cancels a request after it is sent, the connection stays open: the runtime reads the reply in order and discards it, as the Java and Node.js clients do. The request holds its connection slot until that reply arrives. A timed-out or cancelled deferred request releases its slot and the runtime discards its late push. The runtime never replays a failed request.

The SDK interceptor seam lets callers supply their own routing policy. `ElastiCacheIntegrationsCacheUnavailableException` derives from `HttpRequestException`, so the AWS SDK can retry it according to its configured policy. If retries are exhausted, the SDK propagates the named cache exception. An interceptor can decline the request to send the original signed request to the origin.

Both `Dispose()` and `DisposeAsync()` close the connection immediately and fail pending requests. `await using` also waits for background work to finish.

## Validation

Run from this directory. The preview builds the ElastiCache developer toolkit from a pinned Git submodule and includes its assembly in the client package. Switch to a NuGet dependency when `AWS.DeveloperToolkit.ElastiCache` is published.

The client build uses the checked-in `Amazon.ElastiCache.Integrations.snk` for its strong-name identity. Keep this key across releases to preserve the public key token. The bundled Toolkit uses its own strong-name key.

The client and test `.snk` files contain key pairs and are intentionally checked in so anyone can reproduce the signed builds. `InternalsVisibleTo` records the test assembly's public key in the client metadata. The smoke test pins the client's public key token, a public assembly identifier, to catch accidental key rotation. Strong names provide assembly identity. Publisher authentication requires a separate signing credential.

```sh
git submodule update --init -- vendor/developer-toolkit-elasticache
dotnet restore --locked-mode
dotnet format --verify-no-changes --no-restore
dotnet build -c Release -warnaserror --no-restore
dotnet test -c Release --no-build --no-restore
dotnet test -c Release --no-build --no-restore --filter 'Category!=alignment' -p:CollectCoverage=true
python3 test/verify_package.py
python3 -B -m unittest discover -s test -p test_verify_package.py
```

CI runs the unit suite on .NET 8 and .NET 10 on Ubuntu. Runtime and SDK routing tests use a loopback TLS server and synthetic AWS credentials. The coverage gate requires 95% line and 90% branch coverage for the library. The separate alignment job runs the conformance tests against `shared/protocol-vectors.json` and `shared/sdk-request-cases.json`.

### Live tests

The live tests in `test/Amazon.ElastiCache.Integrations.LiveTests/` run against a real ElastiCache Serverless cache and a DynamoDB table with a string key named `id`. They need AWS credentials and the `ELASTICACHE_CACHE_HOST` and `ELASTICACHE_CACHE_NAME` variables from [`.env.example`](../.env.example). They read `ELASTICACHE_CACHE_PORT`, `ELASTICACHE_CACHE_USER_ID`, `ELASTICACHE_CA_CERT`, `ELASTICACHE_TABLE_NAME`, `ELASTICACHE_TUNNEL_HOST` and `AWS_REGION` when set. With `ELASTICACHE_TUNNEL_HOST`, the client connects to the tunnel and still checks the certificate against `ELASTICACHE_CACHE_HOST`.

```sh
dotnet run -c Release --project test/Amazon.ElastiCache.Integrations.LiveTests
```

`Clients` opens the cached client once per run. Its origin handler fails any GetItem, Query, Scan, BatchGetItem, PutItem, DeleteItem or BatchWriteItem that goes to DynamoDB directly instead of through the cache. `Items.DeleteFromOriginAsync` waits until DynamoDB stops returning the item, so a later read of it is a cache hit. The run fails when a required variable is missing. `dotnet test` does not run these tests, and `dotnet build` compiles them. The `Live CI` workflow runs them on a self-hosted runner in the cache's VPC, and the .NET CI workflow compiles them but never runs them.

NuGet audits the locked direct and transitive dependencies during restore. When changing dependency versions, run `dotnet restore` and commit the updated lockfiles. The package check runs SDK package validation, compares the packaged payload and portable PDB across two clean builds, and restores and builds a standalone strong-named .NET 8 consumer with warnings treated as errors. The smoke test checks the strong names of the assemblies supplied by the package and exercises the SDK interceptor and bundled Toolkit.
