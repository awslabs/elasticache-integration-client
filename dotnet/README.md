# ElastiCache Integrations for .NET

This `net8.0` library routes eligible AWS SDK for .NET v4 DynamoDB requests through ElastiCache Integrations.

```csharp
await using var dynamodb = await ElastiCacheIntegrationsClient.CreateDynamoDBClientAsync(
    credentials,
    new AmazonDynamoDBConfig { RegionEndpoint = RegionEndpoint.USEast1 },
    new ElastiCacheIntegrationsClientOptions
    {
        Endpoint = "my-cache-abc123.serverless.use1.cache.amazonaws.com:6379",
        CacheName = "my-cache",
        Region = "us-east-1",
    });
```

The client owns the cache session and closes it on disposal. See [DynamoDB authorization](#dynamodb-authorization) for credential selection on each path.

The cache supplies CEL predicates that determine which DynamoDB operations and requests it serves. One predicate must match. The client ignores policy variables that reuse a request field name (`service`, `operation`, `method`, `url`, `headers`, or `body`). An evaluation error makes that predicate a non-match. An invalid predicate causes startup to fail or leaves the last confirmed config in force during refresh. Cache misses are resolved by ElastiCache and delivered to the SDK as deferred responses.

Predicate declines, requests with non-bufferable content, and requests that exceed the 16 MiB cache frame limit use the original signed request on the SDK origin path. Direct synchronous HTTP calls also use the origin path. If cache capacity is exhausted, an eligible request waits for a slot and reserves a quarter of `CacheRequestTimeoutMs` for the reply. A capacity timeout uses the origin path unless `Reconnect.FallbackDurationSeconds` is `0`.

### Reconnection and fallback

During an outage, the client uses the last confirmed policy to identify requests that can go straight to the origin. Oversized requests also bypass the reconnect wait. Eligible requests wait until `Reconnect.AttemptTimeoutMs` has elapsed since the connection dropped. If the cache reconnects in time, the client checks the new policy before sending.

If the wait expires, `Reconnect.FallbackDurationSeconds` determines how long eligible requests can go directly to DynamoDB. `null` (the default) allows fallback for the rest of the outage, a positive value allows that many seconds after the reconnect deadline, and `0` disables fallback for cache failures. A write sent directly to DynamoDB during fallback can leave cached data stale until its TTL expires.

An `AUTH_ERROR` reply causes immediate reconnect and allows the rejected request to use the origin within the fallback policy. A timeout, connection loss while waiting for capacity or a reply, or `ORIGIN_ERROR` or `INTERNAL_ERROR` on a healthy connection is surfaced as an SDK-retryable transport error. The adapter never directly replays an ambiguous request to DynamoDB. The SDK owns any retry.

`Install`, `Attach`, and `CreateDynamoDBClient` also support caller-supplied interceptors.

## DynamoDB authorization

| SDK configuration | Cache path | Direct DynamoDB path |
| --- | --- | --- |
| `CreateDynamoDBClientAsync(credentials, config, options)` | The supplied `AWSCredentials` provider signs the cache IAM token for `UserId`. ElastiCache uses the authenticated session for cache requests and the corresponding identity for DynamoDB calls it makes on the caller's behalf. | The SDK signs with the same explicitly supplied provider. The constructor credentials take precedence over `config.DefaultAWSCredentials` and the configured SDK identity resolver. |
| `Install` or `Attach` with a caller-supplied interceptor | The interceptor owns its authorization and any cache session. Use the same effective identity as the SDK. | Credentials supplied to the SDK constructor take precedence. Without constructor credentials, the SDK uses `DefaultAWSCredentials` when set, or resolves credentials using its configured identity resolver and defaults. |
| `CreateDynamoDBClient(credentials, config, interceptor)` with a caller-supplied interceptor | The interceptor owns its authorization and any cache session. | The SDK uses the explicit constructor credentials. |

The SDK v4 DynamoDB request models expose no per-operation credential override. Use a separate client and cache session for each effective identity, including sessions with different policies or tags. With a refreshable provider, use credentials that renew the same effective identity. The SDK resolves credentials for signing independently of cache authentication, which runs on connection setup and reauthentication. Changing the effective identity behind a running client can leave the cache and direct paths using different permissions until the cache session is refreshed.

On the built-in cache path, `aws.request` omits the SDK's `Authorization`, `X-Amz-Date`, `X-Amz-Security-Token`, and `X-Amz-Content-Sha256` headers. The ElastiCache IAM token is sent during TLS-protected connection authentication and reauthentication. Direct bypass and fallback pass the original signed SDK request through to DynamoDB. A DynamoDB `AccessDeniedException` returned by the cache is delivered to the SDK as a service error. The cache protocol's `AUTH_ERROR` signals a cache session failure and follows the reconnection and fallback policy above.

### Authorization verification

The .NET authorization regression suite compares a plain AWS SDK client with the integration using a local TLS cache and an in-memory DynamoDB origin. Both test endpoints evaluate the same synthetic policy using the identity observed on their respective path. The suite covers allow and deny decisions for in-band and deferred cache replies, predicate bypass, and cache-authentication fallback. It also verifies SDK credential precedence after `Install`, checks the cache session identity, and checks that the cache request frame omits the SDK signing headers.

The current .NET suite uses simulated authorization decisions. Live verification is required before claiming IAM authorization parity in a release. Give two test principals permission to connect to the cache and grant DynamoDB access to only one. With policies designed to produce the same decision through either endpoint, compare direct requests and cache misses for both principals. Use separate cache sessions. Warm an item with the allowed principal, confirm a cache hit, then request the same item through the denied principal's cache session. Include session-policy or key-scoped denials if those are part of the release scope. A denied request that returns cached data is release-blocking. Policies that use path-dependent IAM conditions can legitimately produce different decisions through ElastiCache and direct DynamoDB.

## Cache runtime

`ElastiCacheIntegrationsCache` is public so callers can use the standalone runtime directly with their own routing policy.

Open an `ElastiCacheIntegrationsCache` with `ElastiCacheIntegrationsClientOptions` and an AWS SDK `AWSCredentials` provider. Supply the cache endpoint (`host:port`), cache name, and AWS region. `UserId` defaults to `default.iam-user`. Use the same credential provider and region as the origin SDK client so cache traffic runs under the intended identity.

The runtime verifies the cache certificate and host name over TLS. `CaCertificates` can supply custom trusted roots and `TlsServerName` can supply the verified host name. It signs a fresh IAM token for `HELLO 3 AUTH`, then sends the configured policy overrides with `aws.config`. An IAM rejection during startup raises `ElastiCacheIntegrationsAuthException`. Reauthentication signs a fresh token and sends `AUTH` on the open connection. `CurrentConfig` exposes the latest server config. The server's refresh interval controls when the runtime checks for new config.

`SendAsync` accepts an `ElastiCacheIntegrationsRequest` containing the HTTP method, URL, headers, body, service and operation. The runtime drops origin signing headers and returns the HTTP status, headers and body from either an in-band reply or a deferred RESP3 reply. The caller owns routing decisions and can use the existing SDK interception seam to integrate its own policy.

| Setting | Default |
| --- | ---: |
| `ConnectTimeoutMs` | 5,000 ms |
| `CacheRequestTimeoutMs` | 5,000 ms |
| `ReauthIntervalSeconds` | 900 s |
| `CachePolicyTimeoutSeconds` | 3,600 s |
| `Reconnect.AttemptTimeoutMs` | 5,000 ms |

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
