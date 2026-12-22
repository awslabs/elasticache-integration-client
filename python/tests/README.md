# ElastiCacheIntegrations client tests

How to run the Python client's tests locally and what each part covers. Run everything from the
`python/` directory (the project root for this package).

## Prerequisites

- Python >= 3.10
- Install the package with its test extras (editable install recommended):

  ```bash
  cd python
  pip install -e '.[test]'
  ```

  This installs the test tools (`pytest`, `pytest-cov`) and `cryptography` (used by the in-process
  mock cache to mint a self-signed cert) plus the package's runtime dependencies (`boto3`,
  `botocore`). The transport is **pure-Python** — there are no native or optional dependencies, and
  no external services are required: the end-to-end test runs against an in-process mock cache.

## Running

From `python/`:

```bash
python -m pytest                       # run the whole suite (coverage is reported automatically)
python -m pytest -q                    # quieter output
python -m pytest --no-cov              # skip coverage for a faster inner loop
python -m pytest --no-cov tests/unit/test_protocol.py         # one file
python -m pytest --no-cov tests/unit/test_connection.py       # connector unit + integration tests
```

## Layout

- `tests/unit/` holds every hermetic test, including the end-to-end test against the in-process
  mock cache. These tests need no AWS account or network.
- `tests/integ/` holds the live tests, which run against a real ElastiCache Serverless cache and
  DynamoDB table. Each test module there sets `pytestmark = pytest.mark.live`, and
  `tests/integ/conftest.py` provides the `settings`, `origin`, `cached` and `items` fixtures.
  See [Live tests](#live-tests).
- `tests/mock.py` holds the test doubles that the unit tests import.

Coverage (`--cov=aws_elasticache_integration_client --cov-report=term-missing`) is enabled by default via `pyproject.toml`,
and the run fails if combined line and branch coverage drops below `fail_under` in
`[tool.coverage.report]`. A subset of the suite never reaches that floor, so pass `--no-cov`
when running individual files.

### Fast loop vs. end-to-end

Most tests are fast and hermetic. The end-to-end test lives in `tests/unit/test_ddb.py`; it always runs
(no optional dependency to skip on).

```bash
python -m pytest --ignore=tests/unit/test_ddb.py   # everything except the e2e
python -m pytest tests/unit/test_ddb.py            # just the end-to-end test
```

## What the tests cover

The files below are in `tests/unit/`.

| File | Kind | Covers |
|---|---|---|
| `test_scaffolding.py` | smoke | package imports cleanly and exposes `__version__` |
| `test_resp.py` | component | `aws_elasticache_integration_client.resp` RESP3 wire codec (encode/decode, all prefixes, `IncompleteFrame` truncation, `ElastiCacheIntegrationsProtocolError` garbage) |
| `test_protocol.py` | component | `aws_elasticache_integration_client.protocol` (command building, header normalization, request arg-list serialization, config/request response parsing) |
| `test_connection.py` | component + integration | `aws_elasticache_integration_client.connection` `_SocketReader`/`_PendingRequests` (in-memory `MockSocket`) **and** the real `ElastiCacheIntegrationsConnector` vs `MockCache` over a plaintext loopback (config/request, FIFO concurrency, timeout, error/drop) |
| `test_session.py` | component | `aws_elasticache_integration_client.session.ElastiCacheIntegrationsSession` sync API, driven by the `mock_connector()` autospec double |
| `test_hooks.py` | component | `aws_elasticache_integration_client.hooks` + boto3 `before-send` hook, driven by the `mock_session()` autospec double |
| `test_mock.py` | component | the contract logic in `tests/mock.py` (`MockCache.handle` shape validation) |
| `test_ddb.py` | **end-to-end** | the full path `aws_elasticache_integration_client.client → boto3 GetItem → hook → ElastiCacheIntegrationsSession → real ElastiCacheIntegrationsConnector (TLS) → MockCache` |

All test doubles live in one module, `tests/mock.py` (imported by tests, not collected as test cases):

- `MockCache` — an in-process, synchronous, threaded RESP mock of the cache that answers
  `aws.config` and `aws.request`. Its pure `handle()` method is the contract engine
  (command-shape validation, reply selection); a thin threaded server wraps
  it. **Plaintext by default** (`tls=False`); pass `tls=True` for a verifying TLS server (mints a
  self-signed cert, exposed via `cert_path`). Replies are configured with `Reply.ok`/`Reply.error`,
  a `response_fn` callable (e.g. reflect), or the `response_*` defaults; `failure="hang"|"drop"`
  drives the network failure modes. Call `start()`/`stop()` to manage the server.
- `MockSocket` — an in-memory, scriptable socket for the `_SocketReader` unit tests.
- `MockClient` — a botocore client stand-in exposing the real `.meta.events` emitter the hooks
  register on.
- `mock_connector()` / `mock_session()` — `create_autospec` factory functions bound to the real
  `ElastiCacheIntegrationsConnector` / `ElastiCacheIntegrationsSession`, with sensible default replies, for the session and hooks
  tests.

## The end-to-end test (`test_ddb.py`)

`test_ddb.py` exercises the **real** `ElastiCacheIntegrationsConnector` over TLS (not a double), validating the
actual transport + protocol framing together:

- It starts `MockCache(tls=True)` in-process with a **self-signed** certificate, and the client
  performs real (verifying) TLS against it — `aws_elasticache_integration_client.ElastiCacheIntegrationsConnector` is patched to inject
  `ca_certs=cache.cert_path`; no real cache or DynamoDB is contacted.
- The transport is pure stdlib, so there is no optional dependency — the e2e always runs.

> Note: `tests/mock.py` is an import-only module of test doubles (no test cases).

## Live tests

The live tests in `tests/integ/` run against a real cache and table:

| File | Covers |
|---|---|
| `test_reads.py` | GetItem cache hits, concurrent reads, Query, a 380 KB binary item, BatchGetItem and Scan |
| `test_writes.py` | PutItem, DeleteItem and BatchWriteItem reach DynamoDB |
| `test_errors.py` | a DynamoDB error reaches the caller |

The `items` fixture gives each test its own ID prefix and deletes that test's items when the test
ends, and its deletions wait until DynamoDB stops returning the item, so a later read of it is a
cache hit. The `cached` client fails any GetItem, Query, Scan, BatchGetItem, PutItem, DeleteItem or
BatchWriteItem that goes to DynamoDB directly instead of through the cache. The `settings` fixture
reads the `ELASTICACHE_*` variables, whose names match `.env.example`.

```bash
python -m pytest -m live --no-cov    # needs AWS credentials and the ELASTICACHE_* variables
```

When the cache is reachable only through a tunnel, such as an SSM port forward, set
`ELASTICACHE_TUNNEL_HOST` to the tunnel's local address, for example `127.0.0.1`. The tests then
resolve only the cache host to the tunnel, so TLS still checks the cache's name.

Without `ELASTICACHE_CACHE_HOST` and `ELASTICACHE_CACHE_NAME`, a plain `python -m pytest` skips the
live tests and `-m live` fails. See `python/DEVELOPER.md` for every variable.
