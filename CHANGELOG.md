# Changelog

## Unreleased

### Features

* Java: The client now opens 32 connections to the cache by default instead of 1, so throughput grows with the number of application threads. Set `connectionPoolSize(1)` to keep a single connection. See [Connections](java/README.md#connections) ([#330](https://github.com/awslabs/elasticache-integration-client/pull/330))
* Python: Add `connection_pool_size` to `ElastiCacheIntegrationsClientConfiguration`, 1 by default. More connections let a small request wait behind a large reply less often, but don't raise throughput. See [Connections](python/README.md#connections) ([#331](https://github.com/awslabs/elasticache-integration-client/pull/331))
* Node.js: Add `connectionPoolSize` to `clientConfiguration`, 1 by default. More connections don't raise throughput or shorten the wait behind a large reply, because one event loop thread runs every connection. See [Connections](node/README.md#connections) ([#333](https://github.com/awslabs/elasticache-integration-client/pull/333))
* .NET: Add the `net8.0` project scaffold and the AWS SDK for .NET DynamoDB interception point. It does not cache yet: there is no cache protocol, transport, authentication or routing, and no published package ([#295](https://github.com/awslabs/elasticache-integration-client/pull/295))

### Fixes

* Java, Node.js, and Python: The client now decodes a large reply once all its bytes have arrived, instead of after every socket read. Node.js decoded a 507 KB reply about 170 times. With one Node.js connection and four readers of a 380 KB item, a small read now takes 18 ms at the median instead of 30 ms ([#371](https://github.com/awslabs/elasticache-integration-client/issues/371)).
* .NET: Cancelling a request after it is sent, for example with `HttpClient.Timeout` or an ASP.NET `RequestAborted` token, no longer closes the cache connection and fails the other requests on it. The client discards the reply when it arrives, as Java and Node.js do.
* .NET: The cache now serves only requests signed with the credentials passed to `CreateDynamoDBClientAsync`. Before, another client created from the same `AmazonDynamoDBConfig`, or attached with `Handle.Attach`, was served with the first client's identity. Its requests now go directly to DynamoDB, as Java does for a request that overrides its credentials ([#294](https://github.com/awslabs/elasticache-integration-client/pull/294)).
* .NET: `CreateDynamoDBClientAsync` now throws `ElastiCacheIntegrationsConfigurationException` when `ElastiCacheIntegrationsClientOptions.Region` differs from the DynamoDB client's `RegionEndpoint`. The other clients take the cache Region from the DynamoDB client.
* .NET: A slow credential provider during reauthentication no longer closes a healthy connection. Credentials have their own `CacheRequestTimeoutMs` budget, as in Java.
* .NET: Config refresh and reauthentication keep running after an unexpected exception. Before, one such exception stopped config refresh for the rest of the session and made `DisposeAsync` throw.
* .NET: Requests that go directly to DynamoDB now trust `AWS_CA_BUNDLE` with AWSSDK.Core 4.1.1 or later, as the SDK's own HTTP client does.
* .NET: New `EventSource` events report connection loss, reconnect and reauthentication failures, config refresh failures, stale-policy drops, and requests signed with other credentials. See [Logging](dotnet/README.md#logging).
* .NET: The NuGet package now includes the repository `NOTICE` file.
* Java, Node.js, and .NET now decode negative RESP push counts as empty pushes and array counts below `-1` as empty arrays, matching Python ([#327](https://github.com/awslabs/elasticache-integration-client/issues/327)).
* Java and Node.js: A cache policy variable with the same name as a request field no longer replaces that field in CEL predicates. The request value and its CEL type are kept, matching Python ([#357](https://github.com/awslabs/elasticache-integration-client/pull/357))
* Java: A request that sets its own credentials provider or credentials identity provider in `overrideConfiguration` now goes straight to DynamoDB, even when `fallbackDurationSeconds` is `0`. Before, the cache served it with the `DynamoDbClient`'s credentials, so a request whose credentials IAM denies could still read and change items ([#294](https://github.com/awslabs/elasticache-integration-client/pull/294))
* Java: When a request times out and the client drops the connection, the requests queued behind it now fail with `ElastiCacheIntegrationsConnectionLost` instead of the timed-out request's timeout error. The SDK can now retry those queued writes according to its configured retry policy, as in Python and Node.js ([#291](https://github.com/awslabs/elasticache-integration-client/pull/291))
* Node.js: An idle cache client no longer keeps the process running. The idle cache connection and the waits between reconnect attempts no longer hold the event loop open, so a script exits when its work finishes. In-flight requests still keep it running. Call `destroy()` to disconnect immediately ([#314](https://github.com/awslabs/elasticache-integration-client/pull/314))
* Node.js: A request whose reply already arrived no longer times out because the event loop was blocked. Before the client rejects an expired request, it reads replies that are waiting on the socket ([#369](https://github.com/awslabs/elasticache-integration-client/pull/369))
* Node.js and Python: `install()` now raises `ElastiCacheIntegrationsConfigError` for a missing, non-string or badly formatted endpoint or cache name, as Java does. Before, Node.js threw a raw `TypeError` for a missing endpoint ([#346](https://github.com/awslabs/elasticache-integration-client/pull/346))
* Node.js and Python: A second `install()` on a DynamoDB client while the first is still starting now raises `ElastiCacheIntegrationsConfigError`. Before, Python opened a second cache session. Closing the client during `install()` no longer leaves the cache attached ([#358](https://github.com/awslabs/elasticache-integration-client/pull/358))
* Python: A RESP bulk string whose two bytes after the body aren't CRLF now raises `ElastiCacheIntegrationsProtocolError`, as Java and Node.js do. Before, the client returned the body without its last byte and the next reply on the connection failed to decode ([#289](https://github.com/awslabs/elasticache-integration-client/pull/289))

## 1.0.0 (2026-11-17)

First public release of the ElastiCache integration clients for Java, Python and Node.js. The clients route DynamoDB requests to an ElastiCache Serverless for Valkey cache with DynamoDB caching enabled.

See the [release notes](https://github.com/awslabs/elasticache-integration-client/releases/tag/v1.0.0) and the [README](README.md) for more information.
