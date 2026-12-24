# ElastiCache integration client for Python

ElastiCache Integrations provides a caching layer for AWS SDK for Python (Boto3) DynamoDB requests. It connects your DynamoDB client to an ElastiCache Serverless cache, sends supported requests through the cache, and serves cacheable responses.

## Requirements

- Python 3.10 or later.
- boto3 and botocore 1.43 or later.

## Installation

The client is published to PyPI as [`aws-elasticache-integration-client`](https://pypi.org/project/aws-elasticache-integration-client/). The import package is `aws_elasticache_integration_client`.

```bash
pip install aws-elasticache-integration-client
```

## Basic Example

Before:

```python
import boto3

ddb = boto3.client("dynamodb", region_name="us-east-1")

ddb.get_item(TableName="Users", Key={"id": {"S": "42"}})
ddb.close()
```

After:

```python
import boto3
import aws_elasticache_integration_client

ddb = boto3.client("dynamodb", region_name="us-east-1")
aws_elasticache_integration_client.install(
    client=ddb,
    endpoint="my-cache-abc123.serverless.use1.cache.amazonaws.com:6379",
    cache_name="my-cache",
)

ddb.get_item(TableName="Users", Key={"id": {"S": "42"}})  # unchanged
ddb.close()  # also disconnects the cache
```

The only change to your application is the call to `install(...)`; see [Configuration](#configuration) for its options. It changes the client you pass in place and returns nothing. Everything else stays the same: you call DynamoDB exactly as before, and the ElastiCache Integrations layer in front of it serves what it can from the cache.

`install` connects to the cache before it returns. If it cannot connect or [authenticate](#authentication), it raises instead of leaving a client that never caches.

A second `install()` on the same client raises `ElastiCacheIntegrationsConfigError` while installation is in progress or the cache is attached. Calling `close()` during cache startup closes the opening connections, interrupts startup retries, and causes `install()` to raise `ElastiCacheIntegrationsConnectionError` without attaching the cache hook.

## How it works

- **You choose what is cached.** Requests for the tables and operations you choose go through the cache; everything else goes to DynamoDB as it would without ElastiCache Integrations. See [Request routing](#request-routing).
- **The cache going down does not take your application down.** If the connection to the cache is lost, the client reconnects in the background, and meanwhile requests go to DynamoDB as they would without ElastiCache Integrations in the middle. Once the connection is back, so is the caching layer. See [Reconnection and fallback](#reconnection-and-fallback) for the full details, and [Configuration](#configuration) to change how long requests wait and fall back.
- **Closing the client also disconnects the cache.**

## Examples

### Your own session and settings for DynamoDB

`install` keeps everything about the client you pass: its profile, credentials, endpoint and `botocore.config.Config`, including timeouts, retries and connection pool. Set those on the client as usual:

```python
import boto3
from botocore.config import Config
import aws_elasticache_integration_client

session = boto3.Session(profile_name="prod", region_name="us-east-1")
ddb = session.client(
    "dynamodb",
    config=Config(connect_timeout=1, read_timeout=2, max_pool_connections=50),
)

aws_elasticache_integration_client.install(
    client=ddb,
    endpoint="my-cache-abc123.serverless.use1.cache.amazonaws.com:6379",
    cache_name="my-cache",
)
```

The client is synchronous; there is no asynchronous client. A boto3 client can have the cache installed only once.

## Configuration

The docstrings of `install` and `ElastiCacheIntegrationsClientConfiguration` have the full details.

Arguments of `install(...)`, all keyword-only:

| Argument | Default | Meaning |
|---|---|---|
| `client` | required | The boto3 client to route through the cache. |
| `endpoint` | required | The cache endpoint, as `host:port`. |
| `cache_name` | required | The ElastiCache Serverless cache name. |
| `user_id` | `default.iam-user` | The ElastiCache IAM user. See [Authentication](#authentication). |
| `ca_certs` | system trust store | The path to a CA bundle to verify the cache's certificate with. |
| `client_configuration` | all defaults | An `ElastiCacheIntegrationsClientConfiguration` with the options below. |

Fields of `aws_elasticache_integration_client.ElastiCacheIntegrationsClientConfiguration(...)`, all keyword-only:

| Field | Default | Meaning |
|---|---|---|
| `cache_request_timeout` | 5000 | How long to wait for the cache to answer a request, in whole milliseconds. See [Errors](#errors) for what a timeout looks like. |
| `connection_timeout` | 5000 | How long to try connecting at startup, and how long a request waits for a lost connection to come back, in whole milliseconds. See [Reconnection and fallback](#reconnection-and-fallback). |
| `fallback_duration` | `None` (no limit) | How long requests may go to DynamoDB while the cache is unreachable, in whole seconds. `0` means never. See [Reconnection and fallback](#reconnection-and-fallback). |
| `cache_policy_overrides` | `None` | What to cache and for how long, as a `dict`. See [Cache policy overrides](#cache-policy-overrides). |
| `cache_policy_timeout` | 3600 | How long the client keeps using a cache policy the cache has not confirmed, in whole seconds. See [Cache policy timeout](#cache-policy-timeout). |
| `iam_token_refresh_delay` | `None` (300) | How long after a token is issued a replacement is signed in the background, in whole seconds. 1 to 879. See [Authentication](#authentication). |
| `connection_pool_size` | 1 | How many connections to the cache the client opens, as a whole number of at least 1. See [Connections](#connections). |

### Cache policy overrides

| Key | Meaning |
|---|---|
| `cached_tables` | The tables to cache. Empty or absent means all tables. |
| `cached_operations` | The operations to cache, such as `GetItem` or `Query`. Empty or absent means all of them. |
| `item_ttl`, `item_negative_ttl`, `query_ttl`, `scan_ttl` | How long each kind of entry lives. `item_negative_ttl` covers "this item does not exist". |
| `item_write_behavior` | How a write updates the cached item. |
| `table_overrides` | The settings above for one table, keyed by table name. |

### Example

```python
import boto3
from botocore.config import Config
import aws_elasticache_integration_client
from aws_elasticache_integration_client import (
    ElastiCacheIntegrationsClientConfiguration,
    ElastiCacheIntegrationsError,
)

# Your DynamoDB client, configured as usual. install keeps all of it.
session = boto3.Session(profile_name="prod", region_name="us-east-1")
ddb = session.client("dynamodb", config=Config(read_timeout=3))

try:
    aws_elasticache_integration_client.install(
        client=ddb,
        endpoint="my-cache-abc123.serverless.use1.cache.amazonaws.com:6379",
        cache_name="my-cache",
        client_configuration=ElastiCacheIntegrationsClientConfiguration(
            cache_request_timeout=2000,  # wait at most 2 s for the cache
            fallback_duration=60,  # requests may go to DynamoDB for 60 s while the cache is unreachable
            # Cache only the Users and Sessions tables, and set their item lifetime.
            cache_policy_overrides={"cached_tables": ["Users", "Sessions"], "item_ttl": 60},
        ),
    )
except ElastiCacheIntegrationsError as e:
    # The cache could not be reached or rejected the credentials. ddb is unchanged: run without it.
    print(f"Starting without the cache: {e}")

ddb.get_item(TableName="Users", Key={"id": {"S": "42"}})
ddb.close()
```

## Request routing

Requests for the tables and operations you choose in [`cache_policy_overrides`](#cache-policy-overrides) go through the cache. Without overrides, all of them do. Every other request goes straight to DynamoDB, with no round trip to the cache.

## Connections

The client opens [`connection_pool_size`](#configuration) connections to the cache, 1 by default. Each request goes to the less busy of two connections picked at random, and a connection that is connected beats one that is not. Each connection allows 100 requests in flight, so the client allows `connection_pool_size` × 100 in total. When the connection picked is full, the request goes to the least busy connection that is connected.

More connections do not raise throughput in Python. One core runs the client, so more connections add threads, TLS connections and IAM sign-ins without adding capacity.

Raise `connection_pool_size` when small requests wait behind large replies. On one connection, a small request waits behind a large reply that is still being read. With several connections, it can use another one. A request takes the less busy of two connections, so it usually avoids one that is reading a large reply. It can still land on one when both are busy.

Each connection reconnects, refreshes its [cache policy](#cache-policy-timeout) and signs in again on its own, and each has two background threads for the refresh and the sign-in. A request goes to a connection that is down only when every connection is down, and then follows [Reconnection and fallback](#reconnection-and-fallback). A change to the cache policy reaches each connection at its next refresh, so for a short time some connections may use the old policy.

`install` opens all the connections at the same time. If any one of them fails, `install` closes them all and raises that failure, as [at startup](#reconnection-and-fallback) with one connection.

## Cache policy timeout

The client confirms its cache policy with the cache periodically. If those confirmations fail, the client keeps using the last policy the cache confirmed. [`cache_policy_timeout`](#configuration) limits how long: once a refresh fails after that much time without a confirmation, the client drops the connection and reconnects, which fetches a fresh policy. Meanwhile requests follow [Reconnection and fallback](#reconnection-and-fallback). A successful refresh restarts the window, so a healthy connection is never dropped.

## Reconnection and fallback

**When the connection is lost.** The client starts reconnecting at once, in the background, even if the application is idle. Each attempt opens a new TLS connection, signs in with the current [IAM token](#authentication) and gets the current [cache policy](#request-routing). Attempts back off and continue until one succeeds or the client is closed.

The periodic cache policy and authentication schedules continue across reconnects and skip work while there is no live connection. If the cache supplies a different policy refresh interval during reconnect, it applies to delays scheduled after the current wait.

**Requests during an outage.** A request the cache would serve first waits for the connection to come back, up to [`connection_timeout`](#configuration). This wait is per outage, not per request: a request that arrives later in the same outage waits only for what is left of it. If the connection comes back in time, the request is served from the cache.

**After the wait.** If the connection is still down, the request goes to DynamoDB for as long as [`fallback_duration`](#configuration) allows, counted from the end of the wait. The default has no limit, a positive value allows that many seconds, and `0` never allows it. Once the window ends, the request fails with a [retryable error](#errors) for the SDK to handle. A write sent to DynamoDB this way can leave a stale entry in the cache until its [TTL](#cache-policy-overrides) expires.

**A request already sent when the connection drops.** It fails with a [retryable error](#errors), whatever its operation, the same as when the connection to DynamoDB drops without the cache. Your SDK retry settings decide whether it is sent again, and the retry goes through the same wait and fallback window as any other request. As without the cache, a retried write may be applied twice if the first attempt reached DynamoDB.

**At startup.** `install` keeps trying to connect until [`connection_timeout`](#configuration) has passed, then raises the last attempt's failure: `ElastiCacheIntegrationsConnectionError` if it could not connect, `ElastiCacheIntegrationsAuthError` if the cache rejected its credentials, or `ElastiCacheIntegrationsOverridesRejected` if the cache rejected the [cache policy overrides](#cache-policy-overrides). It never leaves a client that is not connected to the cache.

## Errors

Retries work as they do without the cache: your botocore retry configuration decides whether, and how many times, a request is retried. A request that times out or fails because the cache could not complete it can be retried, for any operation. As without the cache, a retried write may be applied twice if the first attempt reached DynamoDB.

Your application handles these failures as it does without the cache: once botocore's retries run out, you get the same botocore error. That includes the cache being unreachable when requests may not go to DynamoDB (see [`fallback_duration`](#configuration)).

Errors specific to the cache all extend `ElastiCacheIntegrationsError`. For example, `install` raises one when it cannot connect to the cache:

```python
from aws_elasticache_integration_client import ElastiCacheIntegrationsError

try:
    aws_elasticache_integration_client.install(
        client=ddb,
        endpoint="my-cache-abc123.serverless.use1.cache.amazonaws.com:6379",
        cache_name="my-cache",
    )
except ElastiCacheIntegrationsError:
    pass  # ddb is unchanged: it runs without the cache
```

Before it connects, `install` raises `ElastiCacheIntegrationsConfigError`, which extends `ElastiCacheIntegrationsError` and `ValueError`, when an argument is missing or not usable, such as an `endpoint` or `cache_name` that is `None` or empty.

## Authentication

The client signs in to the cache with an IAM authentication token, using the region and credentials of the boto3 client you pass to `install`. See the [Configuration example](#example) for a client with its own profile. The cache is accessed as the same identity as your DynamoDB requests, and credential rotation (SSO, assumed roles, container and instance credentials) keeps working.

That identity needs the `elasticache:Connect` permission on the cache and on the ElastiCache user ([`user_id`](#configuration), `default.iam-user` by default).

Tokens are valid for 15 minutes. The client signs a replacement in the background before the current one expires, and about every 15 minutes authenticates each live connection again with the current token. If the cache rejects it, the connection stays open with its current authentication, and the client signs another token and tries again, with backoff. If the cache does not answer the `AUTH` in time, or replies with neither `OK` nor an error, the client drops the connection and [reconnects](#reconnection-and-fallback). Set [`iam_token_refresh_delay`](#configuration) to change when the replacement is signed.

Token signing and refresh come from the [ElastiCache developer toolkit](https://pypi.org/project/developer-toolkit-elasticache/).

## Who can read cached data

Cached DynamoDB responses are stored in your cache. Any client that can connect and authenticate to the cache can read them, whatever its DynamoDB permissions. DynamoDB checks permissions only when the cache calls DynamoDB, on a miss or a write.

- An entry stays readable until its TTL expires. The TTL is the value the client set in `item_ttl`, `item_negative_ttl`, `query_ttl` or `scan_ttl`, or the default when it set none: 300 seconds for items, and 60 seconds for missing items, Query pages and Scan pages. A TTL can be up to 2147483647 seconds (about 68 years). One client's TTL applies to every client that reads the entry.
- Revoking a principal's DynamoDB access does not remove entries already cached. Changes made to the table without going through the cache also stay hidden until the entry expires.
- IAM conditions such as `dynamodb:LeadingKeys` and `dynamodb:Attributes` are checked only when the cache calls DynamoDB, not when it serves a cached entry.

If principals with different DynamoDB access share a cache, use a separate cache for each group. Keep TTLs as short as your workload allows.

## Logging

The client logs through the standard `logging` module, under the `aws_elasticache_integration_client` logger.

## Development

See [DEVELOPER.md](DEVELOPER.md) for building, testing and releasing the client.
