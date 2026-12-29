# AGENTS.md

## Scope

- This repository contains language-specific ElastiCache Integrations client implementations.
- Keep changes within the relevant client directory unless the change affects
  shared documentation or CI.
- Read the package-specific `AGENTS.md` and `README.md` before editing code in
  `node/`, `java/` or `dotnet/`.

## Repository map

- `node/`: TypeScript/Node.js ElastiCache Integrations client.
- `java/`: Java/AWS SDK v2 ElastiCache Integrations client.
- `python/`: Python/boto3 ElastiCache Integrations client.
- `dotnet/`: C#/AWS SDK for .NET v4 ElastiCache Integrations client (preview).
- `shared/`: language-neutral client test fixtures. `protocol-vectors.json` and
  `sdk-request-cases.json` run in the Node.js, Java, Python, and .NET test suites
  and are not packaged. A change to the wire format or to how an SDK adapter
  builds a request updates the fixtures in the same change. The tests that run
  them are tagged `alignment` (a pytest marker, a JUnit tag, an xUnit trait,
  and the two Vitest files). Pull request CI runs them in
  `.github/workflows/alignment-ci.yml` and excludes them from the client CI
  workflows. The release workflows still run them before publishing.
- `README.md`: repository-wide overview and client scope.
- `.github/workflows/`: CI contracts for each client. `live-ci.yml` runs the
  live tests against a real cache and DynamoDB table on a self-hosted
  runner. It runs on pushes to `main` and `release-*` and on demand. On a pull
  request from a branch in this repository it waits until a maintainer approves
  the `AWS_ACTIONS_PR` environment. Pull requests from forks skip it. Pull
  requests trigger `pull_request_target`, so the workflow file comes from `main`
  and a change to it takes effect only after it merges. The runner's pre-job
  hook fails every job except `live-ci.yml` on `main` or `release-*`. The `ci`
  aggregate does not need it. All four clients have live tests.
- `.github/workflows/upgrade-test.yml`: a manual workflow that checks an upgrade
  between two published versions. It launches a short-lived EC2 instance in the
  cache's VPC, not the Live CI runner. The instance installs each version from
  its registry and runs the live tests from the new version's tag against both.
  The job fails when the new version fails a test. `scripts/upgrade-test/` holds
  the scripts that run on the instance, one per client. `.github/aws/upgrade-test.yml`
  is the CloudFormation template for the launch template and the two roles.

## Source of truth

- README files define user-facing behavior and supported feature scope.
- Build files, lockfiles, tests, and CI define executable toolchain and
  validation behavior.
- If this file becomes stale, follow the repository artifacts above and update
  the affected guidance as part of the same change.

## Validation

Run commands from the client directory they apply to:

- Node: use `npm ci` for clean installs, focused Vitest tests when appropriate,
  and `npm run verify` for the complete local gate. Use `npm run pack:smoke`
  when changing package metadata, exports, builds, or published contents.
- Java: use focused Gradle tests when appropriate and `./gradlew build` for the
  complete local gate. Gradle must run on JDK 21. Use `./gradlew spotlessApply`
  to fix formatting.
- .NET: follow the [validation commands](dotnet/README.md#validation) for the
  complete local gate.
- Python: use focused pytest tests when appropriate and `python -m pytest` for
  the complete local gate.
- Repository: run `scripts/check-denylist.sh < <path>` from any directory.
  `<path>` is a file of case-insensitive Perl regular expressions, one per
  line, kept outside the repository. It fails when a file that git
  tracks, or an untracked file that `.gitignore` doesn't exclude, matches one of
  them. CI runs it on pull requests from this repository and on pushes to `main`
  and `release-*` with the `DENYLIST` secret. Fork pull requests and pull request
  runs triggered by Dependabot skip it because they cannot access Actions
  secrets. The job is not in the `ci` aggregate, so a failed run does not block
  merge.
- Repository: run `scripts/check-license-headers.sh` from any directory. It
  fails when a tracked Java, TypeScript, JavaScript, Gradle Kotlin, C#, or Python
  file has no `SPDX-License-Identifier: Apache-2.0` header in its first 5
  lines. Files under `vendor/`, `node_modules/`, and `shared/` are skipped. CI
  runs it on every pull request, and the `ci` aggregate needs it.
- Before reporting completion, state which validation commands actually ran and
  which expected checks were not run.

## Shared engineering rules

- Preserve public APIs, wire/protocol behavior, connection and session
  lifecycles, and security defaults unless the change explicitly revises the
  contract.
- Add or update focused regression coverage for changed behavior.
- Prefer hermetic tests and local mocks over live AWS or cache endpoints.
- Never log or commit credentials, IAM tokens, authorization headers, or other
  secret material.
- Do not commit generated build, coverage, distribution, cache, or IDE files.
- Keep changes small, reviewable, and isolated to the intended client.
- Timeouts are whole milliseconds: an `int` in Python and Java, an integer
  `number` in Node, both in configuration and internally. Convert to seconds
  only at the call that needs them, such as `time.monotonic()`,
  `Future.result()` or a socket API. Longer periods — fallback windows,
  cache-policy lifetimes, token refresh delays — stay in seconds.

## Completion checklist

- Relevant package guidance, README, tests, and build configuration agree.
- Changed behavior has focused regression coverage.
- Appropriate formatting, static checks, tests, and packaging checks have run.
- Any validation gap or intentional contract change is called out explicitly.
