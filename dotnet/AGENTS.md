# AGENTS.md

## Scope

- This directory contains the C# ElastiCache Integrations library, targeting `net8.0` and AWS SDK for .NET v4.
- The SDK integration ends at the raw HTTP interception seam. The RESP codec handles framing and leaves cache commands and routing policy to higher layers.

## Layout

- `Amazon.ElastiCache.Integrations.sln`: library and focused test projects.
- `src/Amazon.ElastiCache.Integrations/`: SDK installation, interception, and
  lifecycle ownership, and RESP encoding and decoding.
- `test/Amazon.ElastiCache.Integrations.Tests/`: hermetic SDK and codec tests.

## Validation

Run from this directory:

- `dotnet restore`
- `dotnet format --verify-no-changes`
- `dotnet build -warnaserror`
- `dotnet test`

## Engineering rules

- Preserve the original signed `HttpRequestMessage` when an interceptor passes
  a request through to the SDK's origin handler.
- Keep the integration thread safe and make ownership of interceptors and
  origin handlers explicit.
- Reject a `ClientConfig` that already has an `HttpClientFactory`.
- Do not classify operations or interpret SDK request bodies in the interceptor seam.
- Prefer focused, hermetic tests with in-memory handlers.
