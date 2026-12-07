# ElastiCache Integrations for .NET

This `net8.0` library provides the AWS SDK for .NET v4 DynamoDB HTTP interceptor seam and a standalone cache runtime. The interceptor still preserves the original signed SDK request when it declines interception. Synchronous HTTP calls follow the SDK origin path.

`Install` and `Attach` accept the AWS SDK's `ClientConfig` base type. DynamoDB is the service covered by the SDK tests. `CreateDynamoDBClient` provides a DynamoDB client that owns its integration handle.

## Cache runtime

The .NET SDK adapter for automatic cache routing is pending. `ElastiCacheIntegrationsCache` is public so callers can use the standalone runtime directly with their own routing policy.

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

`Reconnect.AttemptTimeoutMs` sets one deadline for startup, including IAM token generation, `HELLO 3 AUTH`, initial `aws.config`, retries of connection failures, and backoff. During an outage, requests wait only until the shared deadline measured from connection loss. Later requests fail immediately while the cache is still disconnected. The exception includes the last reconnect error when available. Background reconnect gets a fresh deadline for each attempt and keeps trying with exponential backoff, capped before applying jitter. Within a connection attempt, `ConnectTimeoutMs` also bounds TCP and TLS. Once connected, `CacheRequestTimeoutMs` bounds cache requests, reauthentication, and config refresh.

Config refresh and reauthentication run on independent jittered schedules for the lifetime of the session. Each tick uses the current connection when one is available. A successful refresh, including a null reply, renews the config's freshness. A failed refresh keeps using the last confirmed config until the staleness window expires. Each `CONFIG_INVALID` refresh emits the `ConfigRefreshRejected` error event from the `Amazon-ElastiCache-Integrations` .NET `EventSource`. Rejected reauthentication or a credential provider failure retries with backoff on the live connection.

The runtime accepts up to 100 concurrent requests and up to 16 MiB per RESP frame. Requests above the concurrency limit fail before encoding. Connection loss, an invalid frame, or cancellation or timeout while waiting for an in-band reply can close the connection and fail pending requests. A timed-out deferred request releases its slot and the runtime discards its late push. The runtime never replays a failed request.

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

CI runs the unit suite on .NET 8 and .NET 10 across Linux, Windows and macOS. Runtime tests use a loopback TLS server and synthetic AWS credentials. The coverage gate requires 95% line and 90% branch coverage for the library. The separate alignment job runs the conformance tests against `shared/protocol-vectors.json`, including the authenticated handshake.

NuGet audits the locked direct and transitive dependencies during restore. When changing dependency versions, run `dotnet restore` and commit the updated lockfiles. The package check runs SDK package validation, compares the packaged payload and portable PDB across two clean builds, and restores and exercises the package from a standalone consumer.
