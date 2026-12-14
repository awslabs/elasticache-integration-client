# ElastiCache Integrations for .NET

This preview library routes eligible DynamoDB requests from the AWS SDK for .NET v4 through ElastiCache Integrations.

## Requirements

- .NET 8 SDK to build the examples. The library targets `net8.0` and CI exercises it on .NET 8 and .NET 10.
- AWS SDK for .NET v4. The preview package requires `AWSSDK.DynamoDBv2` 4.0.107.3 or later and `AWSSDK.Core` 4.0.102.11 or later. NuGet restores both as dependencies.

## Prerequisites and IAM

- Use an ElastiCache Serverless for Valkey cache with DynamoDB caching enabled. Run the app from a network that can reach the cache's TLS endpoint and the DynamoDB endpoint. [Set up DynamoDB caching](https://docs.aws.amazon.com/AmazonElastiCache/latest/dg/ddb-caching-getting-started.html)
- Use an IAM-enabled ElastiCache user in the user group associated with the cache. The client defaults to `default.iam-user`. For a different user, set `UserId` to that ElastiCache user ID. [ElastiCache IAM authentication](https://docs.aws.amazon.com/AmazonElastiCache/latest/dg/auth-iam.html)
- Make AWS credentials available to the SDK's default credential chain, for example through a configured AWS profile or the workload's IAM role. The same credential provider signs requests to both the cache and DynamoDB. [AWS SDK for .NET v4 credential resolution](https://docs.aws.amazon.com/sdk-for-net/v4/developer-guide/creds-assign.html)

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
      "Resource": "arn:aws:dynamodb:us-east-1:123456789012:table/ExampleItems"
    }
  ]
}
```

## Install the preview package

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

## Basic example

Use a table named `ExampleItems` with a string partition key named `Id` and no sort key. Add an item with `Id` set to `example-1`, or change the request to match an existing table and key. Set `AWS_REGION` to the table's Region. Each example is a complete `Program.cs` for the console project above.

### Before

Create a standard DynamoDB client.

```csharp
using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime.Credentials;

var region = Environment.GetEnvironmentVariable("AWS_REGION") ?? "us-east-1";
var credentials = DefaultAWSCredentialsIdentityResolver.GetCredentials();
var config = new AmazonDynamoDBConfig { RegionEndpoint = RegionEndpoint.GetBySystemName(region) };

using var dynamodb = new AmazonDynamoDBClient(credentials, config);

var response = await dynamodb.GetItemAsync(new GetItemRequest
{
    TableName = "ExampleItems",
    Key = new Dictionary<string, AttributeValue> { ["Id"] = new() { S = "example-1" } },
});
Console.WriteLine(response.Item is { Count: > 0 } item ? item["Id"].S : "Item not found.");
```

### After

Create the client with `CreateDynamoDBClientAsync` and supply the cache options. The `GetItemAsync` call is the same. To route that call through the cache, use a cache policy that permits `GetItem` for the table.

```csharp
using Amazon;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.ElastiCache.Integrations;
using Amazon.Runtime.Credentials;

var region = Environment.GetEnvironmentVariable("AWS_REGION") ?? "us-east-1";
var credentials = DefaultAWSCredentialsIdentityResolver.GetCredentials();
var config = new AmazonDynamoDBConfig { RegionEndpoint = RegionEndpoint.GetBySystemName(region) };

var cacheOptions = new ElastiCacheIntegrationsClientOptions
{
    Endpoint = Environment.GetEnvironmentVariable("CACHE_ENDPOINT")
        ?? throw new InvalidOperationException("Set CACHE_ENDPOINT to the cache host:port."),
    CacheName = Environment.GetEnvironmentVariable("CACHE_NAME")
        ?? throw new InvalidOperationException("Set CACHE_NAME to the ElastiCache cache name."),
    Region = region,
};

await using var dynamodb = await ElastiCacheIntegrationsClient.CreateDynamoDBClientAsync(
    credentials, config, cacheOptions);

var response = await dynamodb.GetItemAsync(new GetItemRequest
{
    TableName = "ExampleItems",
    Key = new Dictionary<string, AttributeValue> { ["Id"] = new() { S = "example-1" } },
});
Console.WriteLine(response.Item is { Count: > 0 } item ? item["Id"].S : "Item not found.");
```

For the cache-enabled example, substitute your cache endpoint and name. Use the same Region for the table and cache.

```sh
export CACHE_ENDPOINT=my-cache-abc123.serverless.use1.cache.amazonaws.com:6379
export CACHE_NAME=my-cache
```

Run either example with `dotnet run --no-restore`. It prints `example-1` when the item exists. Reuse the client for subsequent requests. Disposing the cache-enabled client closes the cache session.

## Configuration

| Setting | Purpose and default |
| --- | --- |
| `Endpoint` | Required cache endpoint as `host:port`. |
| `CacheName` | Required ElastiCache resource name used for IAM signing. |
| `Region` | Required AWS Region for the cache and IAM signing. Set the DynamoDB client's Region separately in `AmazonDynamoDBConfig`. |
| `UserId` | IAM-enabled ElastiCache user ID. Defaults to `default.iam-user`. |
| `CachePolicyOverrides` | Optional allowlists (`CachedTables` and `CachedOperations`), TTLs, write behavior, and per-table overrides. Unset fields use the server defaults. |
| `ConnectTimeoutMs` | TCP and TLS timeout within a connection attempt. Defaults to 5,000 ms. |
| `CacheRequestTimeoutMs` | Time to send a cache request and receive its reply. Defaults to 5,000 ms. |
| `ReauthIntervalSeconds` | Interval between successful IAM authentications. Defaults to 900 s. |
| `CachePolicyTimeoutSeconds` | How long the client uses config that the cache has stopped confirming. Defaults to 3,600 s. |
| `Reconnect.AttemptTimeoutMs` | Startup and per-attempt reconnect deadline, and maximum wait for eligible requests measured from connection loss. Defaults to 5,000 ms. |
| `Reconnect.FallbackDurationSeconds` | Controls [fallback after a cache failure](#reconnection-and-fallback). Defaults to `null`. |

TLS is required and the client verifies the endpoint hostname and certificate using the system trust store. For a custom trust setup, `CaCertificates` replaces the system trust store and `TlsServerName` sets the name used for certificate verification and SNI.

## Request routing

The cache supplies CEL predicates that determine which DynamoDB operations and requests it serves. One predicate must match. The client ignores policy variables that reuse a request field name (`service`, `operation`, `method`, `url`, `headers`, or `body`). An evaluation error makes that predicate a non-match. An invalid predicate causes startup to fail or leaves the last confirmed config in force during refresh. Cache misses are resolved by ElastiCache and delivered to the SDK as deferred responses.

Predicate declines, requests with non-bufferable content, and requests that exceed the 16 MiB cache frame limit go directly to DynamoDB as originally signed. Direct synchronous HTTP calls also use the SDK's origin path. These routing decisions apply regardless of the fallback setting.

## Reconnection and fallback

The factory must finish connecting to the cache, authenticating, and loading its policy before it returns a client. Startup errors reach the caller, including `ElastiCacheIntegrationsAuthException` when the cache rejects IAM authentication. Fallback applies after successful startup.

After a disconnect, the client reconnects in the background. It uses the last confirmed policy to identify requests that can go straight to DynamoDB. Eligible requests wait only for the time remaining in `Reconnect.AttemptTimeoutMs`, measured from the disconnect. If the cache reconnects in time, the client checks its current policy before sending.

Once that wait expires, `Reconnect.FallbackDurationSeconds` controls whether eligible requests go directly to DynamoDB.

| Value | Behavior during the outage |
| --- | --- |
| `null` (default) or negative | Allow fallback for the rest of the outage. |
| Positive | Allow fallback for that many seconds after the reconnect deadline. |
| `0` | Disable fallback for cache failures. |

If fallback is disabled or the window has expired, a request that times out waiting for reconnect fails with `ElastiCacheIntegrationsCacheUnavailableException`. A write sent directly to DynamoDB during fallback can leave cached data stale until its TTL expires.

- If cache capacity is exhausted, eligible requests wait for a slot while reserving a quarter of `CacheRequestTimeoutMs` for the reply. If a request runs out of time before it can send, it goes directly to DynamoDB unless `FallbackDurationSeconds` is `0`.
- An `AUTH_ERROR` reply to a DynamoDB request starts reconnection and allows that rejected request to go directly to DynamoDB immediately if the fallback policy permits it.
- A cache request timeout after sending, connection loss while waiting for capacity or a reply, or `ORIGIN_ERROR` or `INTERNAL_ERROR` on a healthy connection reaches the AWS SDK as a retryable transport error. The SDK owns any retry. A retried write may be applied twice if the first attempt reached DynamoDB.

## Errors

To continue with a plain DynamoDB client if the cache connection fails during startup, replace the client creation in the [After example](#after) with the following. This example catches `ElastiCacheIntegrationsConnectionException` and leaves other startup errors for the caller to handle. Calls to DynamoDB go through the client returned by `CreateClientAsync`.

```csharp
using var dynamodb = await CreateClientAsync();

async Task<AmazonDynamoDBClient> CreateClientAsync()
{
    try
    {
        return await ElastiCacheIntegrationsClient.CreateDynamoDBClientAsync(
            credentials, config, cacheOptions);
    }
    catch (ElastiCacheIntegrationsConnectionException)
    {
        Console.Error.WriteLine("Could not connect to ElastiCache. Using DynamoDB directly.");
        return new AmazonDynamoDBClient(credentials, config);
    }
}
```

## Cache runtime

`ElastiCacheIntegrationsCache` is public so callers can use the standalone runtime directly with their own routing policy.

`Install`, `Attach`, and `CreateDynamoDBClient` also support caller-supplied interceptors.

Open an `ElastiCacheIntegrationsCache` with `ElastiCacheIntegrationsClientOptions` and an AWS SDK `AWSCredentials` provider. Supply the cache endpoint (`host:port`), cache name, and AWS region. `UserId` defaults to `default.iam-user`. Use the same credential provider and region as the origin SDK client so cache traffic runs under the intended identity.

The runtime verifies the cache certificate and host name over TLS. `CaCertificates` can supply custom trusted roots and `TlsServerName` can supply the verified host name. It signs a fresh IAM token for `HELLO 3 AUTH`, then sends the configured policy overrides with `aws.config`. An IAM rejection during startup raises `ElastiCacheIntegrationsAuthException`. Reauthentication signs a fresh token and sends `AUTH` on the open connection. `CurrentConfig` exposes the latest server config. The server's refresh interval controls when the runtime checks for new config.

`SendAsync` accepts an `ElastiCacheIntegrationsRequest` containing the HTTP method, URL, headers, body, service and operation. The runtime drops origin signing headers and returns the HTTP status, headers and body from either an in-band reply or a deferred RESP3 reply. The caller owns routing decisions and can use the existing SDK interception seam to integrate its own policy.

`Reconnect.AttemptTimeoutMs` sets one deadline for startup, including IAM token generation, `HELLO 3 AUTH`, initial `aws.config`, retries of connection failures, and backoff. During an outage, standalone `SendAsync` calls wait until the shared deadline measured from connection loss and then fail while the cache is still disconnected. The exception includes the last reconnect error when available. Background reconnect gets a fresh deadline for each attempt and keeps trying with exponential backoff, capped before applying jitter. Within a connection attempt, `ConnectTimeoutMs` also bounds TCP and TLS. Once connected, `CacheRequestTimeoutMs` bounds cache requests, reauthentication, and config refresh.

Config refresh and reauthentication run on independent jittered schedules for the lifetime of the session. Each tick uses the current connection when one is available. A successful refresh, including a null reply, renews the config's freshness. A failed refresh keeps using the last confirmed config until the staleness window expires. Each `CONFIG_INVALID` refresh emits the `ConfigRefreshRejected` error event from the `Amazon-ElastiCache-Integrations` .NET `EventSource`. An unevaluable CEL predicate emits `RefreshConfigUnevaluable` during refresh or `ReconnectConfigUnevaluable` during reconnect. Rejected reauthentication or a credential provider failure retries with backoff on the live connection.

The runtime accepts up to 100 concurrent requests and up to 16 MiB per RESP frame. Standalone `SendAsync` calls above the concurrency limit fail before encoding. Connection loss, an invalid frame, or cancellation or timeout while waiting for an in-band reply can close the connection and fail pending requests. A timed-out deferred request releases its slot and the runtime discards its late push. The runtime never replays a failed request.

The SDK interceptor seam lets callers supply their own routing policy. `ElastiCacheIntegrationsCacheUnavailableException` derives from `HttpRequestException`, so the AWS SDK can retry it according to its configured policy. If retries are exhausted, the SDK propagates the named cache exception. An interceptor can decline the request to send the original signed request to the origin.

Both `Dispose()` and `DisposeAsync()` close the connection immediately and fail pending requests. `await using` also waits for background work to finish.

## Validation

Run from this directory.

```sh
dotnet restore --locked-mode
dotnet format --verify-no-changes --no-restore
dotnet build -c Release -warnaserror --no-restore
dotnet test -c Release --no-build --no-restore
dotnet test -c Release --no-build --no-restore --filter 'Category!=alignment' -p:CollectCoverage=true
python3 test/verify_package.py
```

CI runs the unit suite on .NET 8 and .NET 10 on Ubuntu. Runtime and SDK routing tests use a loopback TLS server and synthetic AWS credentials. The coverage gate requires 95% line and 90% branch coverage for the library. The separate alignment job runs the conformance tests against `shared/protocol-vectors.json` and `shared/sdk-request-cases.json`.

NuGet audits the locked direct and transitive dependencies during restore. When changing dependency versions, run `dotnet restore` and commit the updated lockfiles. The package check runs SDK package validation, compares the packaged payload and portable PDB across two clean builds, and restores and exercises the package from a standalone consumer.
