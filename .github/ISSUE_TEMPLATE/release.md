---
name: Release tracking
about: Track one release from the code freeze to the announcement.
title: "Release vX.Y.Z"
---

<!--
Open one issue for each release and assign it to the release owner. Replace X.Y.Z with the
version and set each status as the release goes on. Link the evidence for each step, such as a
workflow run, a pull request, an issue or a registry page.
-->

Publish version `X.Y.Z` of the Python, Java and Node.js clients from `release-X.Y`.

- **Release owner:** @<!-- GitHub user -->
- **Version type:** <!-- patch, minor or major -->
- **Previous release:** <!-- vX.Y.Z -->

## Before the RC

| Status | Step | Evidence |
| --- | --- | --- |
| | Code freeze commit chosen and `release-X.Y` branch created from it | |
| | Fixes merged to `main` after the code freeze cherry-picked to `release-X.Y` | |
| | `CHANGELOG.md` has an `X.Y.Z` section with every user-facing change, on `main` and `release-X.Y` | |
| | Version-type check: for a patch, each fix has a test that fails without it. For a minor, the API diff shows no breaking change and the changelog lists changed defaults. For a major, each breaking change has a migration note. | |
| | Each new dependency has an allowed license and an entry in `THIRD-PARTY-LICENSES` | |

## Release candidate vX.Y.Z-rc.1

<!-- Copy this section for each new RC. Any fix after an RC needs a new RC. -->

| Status | Step | Evidence |
| --- | --- | --- |
| | `vX.Y.Z-rc.1` tagged on `release-X.Y`, and the Python, Java and Node.js release workflows passed | |
| | Live CI passed on the RC commit | |
| | The release workflows' smoke tests passed before and after publishing | |
| | Upgrade test from the previous release passed (patch and minor) | |
| | Release notes written on the GitHub prerelease and reviewed by a second maintainer | |
| | The cache service supports every feature that the release uses | |
| | Bug bash against a real cache, with findings in one issue (minor and major) | |
| | Performance test against the previous release (minor and major) | |
| | Security review (minor and major, and a patch that touches auth, credentials, TLS, request routing or dependencies) | |
| | No fixes landed on `release-X.Y` after this RC | |

## Release

| Status | Step | Evidence |
| --- | --- | --- |
| | `vX.Y.Z` tagged on the last RC commit, and the release workflows passed | |
| | PyPI, Maven Central and npm list `X.Y.Z` | |
| | npm `latest` points to `X.Y.Z` | |
| | Internal package imports done | |
| | GitHub release notes copied from the last RC, with versions and links updated, and marked as latest | |
| | Docs that depend on the client updated | |
| | Every commit on `release-X.Y` is also on `main` | |
| | Release announced (minor and major) | |

## Builds

| Tag | PyPI | Maven Central | npm |
| --- | --- | --- | --- |
| [vX.Y.Z-rc.1](https://github.com/awslabs/elasticache-integration-client/releases/tag/vX.Y.Z-rc.1) | [X.Y.Zrc1](https://pypi.org/project/aws-elasticache-integration-client/X.Y.Zrc1/) | [X.Y.Z-rc.1](https://central.sonatype.com/artifact/software.amazon.elasticache/aws-elasticache-integration-client/X.Y.Z-rc.1) | [X.Y.Z-rc.1](https://www.npmjs.com/package/@aws-sdk/aws-elasticache-integration-client/v/X.Y.Z-rc.1) |
| [vX.Y.Z](https://github.com/awslabs/elasticache-integration-client/releases/tag/vX.Y.Z) | [X.Y.Z](https://pypi.org/project/aws-elasticache-integration-client/X.Y.Z/) | [X.Y.Z](https://central.sonatype.com/artifact/software.amazon.elasticache/aws-elasticache-integration-client/X.Y.Z) | [X.Y.Z](https://www.npmjs.com/package/@aws-sdk/aws-elasticache-integration-client/v/X.Y.Z) |

## Pull requests

Pull requests merged into `release-X.Y`, in order:

1.

## Issues

Issues found during the release:

-

## Status symbols

- ✅ done or passed
- ❌ not done or failed
- 🏳️ not applicable
