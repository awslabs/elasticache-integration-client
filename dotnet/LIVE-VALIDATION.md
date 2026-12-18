# .NET live AWS validation

On December 18, 2026, Live CI ran the .NET suite against ElastiCache Serverless and DynamoDB in the repository's `AWS_ACTIONS` environment. The job ran on the self-hosted runner in the cache's VPC, assumed the test role through GitHub OIDC, and used an AWS Serverless cache endpoint. The fixture opened the cache client with IAM credentials and used a separate DynamoDB SDK client to seed items and verify writes.

| Revision | Environment | xUnit result |
| --- | --- | --- |
| [`c299b576267e06bb6e2db0a0c0d9136775d73916`](https://github.com/awslabs/elasticache-integration-client/commit/c299b576267e06bb6e2db0a0c0d9136775d73916) | `AWS_ACTIONS` | 8 passed, 0 failed, 0 skipped, 2.083 s. [Job](https://github.com/awslabs/elasticache-integration-client/actions/runs/50328792699/job/155250786137) · [xUnit XML](https://github.com/awslabs/elasticache-integration-client/actions/runs/50328792699/artifacts/17241371149) |
| [`961e7f1dc008f8a7d0c70038ed9b86eeef2d9a12`](https://github.com/awslabs/elasticache-integration-client/commit/961e7f1dc008f8a7d0c70038ed9b86eeef2d9a12) (parity PR) | `AWS_ACTIONS_PR` | Same 8 passed, 0 failed, 0 skipped, 2.153 s. [Job](https://github.com/awslabs/elasticache-integration-client/actions/runs/50355815697/job/155344856636) · [xUnit XML](https://github.com/awslabs/elasticache-integration-client/actions/runs/50355815697/artifacts/17253216646) |

The main revision built `Amazon.ElastiCache.Integrations` version `0.0.1-preview` with .NET SDK 8.0.428, targeting `net8.0`, with locked AWSSDK.Core 4.0.102.11 and AWSSDK.DynamoDBv2 4.0.107.3. Both live runs used .NET runtime 8.0.34 on Linux ARM64 and xUnit v3 4.0.2. The main revision also passed NuGet reproducibility and clean-consumer checks in separate CI. The live suite uses a project reference, so installation from the exact `.nupkg` and execution against AWS remain separate validation results. [Package CI](https://github.com/awslabs/elasticache-integration-client/actions/runs/50328792748/job/155250786714)

## Results by scenario

| Scenario | Live evidence |
| --- | --- |
| Initial IAM authentication | Passed. The fixture established the TLS cache connection and served requests. |
| IAM refresh | Unverified. The suite does not assert reauthentication or credential rotation. |
| Cache miss and hit | Passed. Fresh keys read through to DynamoDB. Repeated reads returned cached items after the fixture deleted the originals and verified their absence in DynamoDB. The suite included 16 concurrent reads and a 380,000-byte binary payload. |
| Read and write behavior with the cache available | Passed. The suite covered GetItem, Query, Scan and BatchGetItem, checked PutItem, DeleteItem and BatchWriteItem with strongly consistent DynamoDB reads, and verified that a missing-table error reaches the caller. |
| Direct-origin bypass | Unverified. The fixture rejects any direct DynamoDB call from the cached client for the seven tested operations, so their passing results demonstrate cache routing. The suite contains no positive bypass case. |
| Reads and writes during cache loss and after recovery | Unverified. The suite keeps the cache available and does not exercise fallback, reconnect, or resumed routing. |

Both runs passed the scenarios they exercised. If release sign-off requires live evidence for IAM refresh, direct-origin bypass, reads and writes during cache loss and recovery, or the exact NuGet artifact, those checks remain open.

## Repeat the live suite

Run [Live CI](../.github/workflows/live-ci.yml) on `main` or a release branch containing the .NET job, or use the maintainer-approved job for a same-repository pull request. Check the `dotnet` job and its `test-results-live-dotnet` artifact for the checked-out SHA, test outcomes and skipped count. GitHub retains the XML for seven days. To run the same test executable from an approved environment that can reach both AWS services, follow the [live test instructions](README.md#live-tests).
