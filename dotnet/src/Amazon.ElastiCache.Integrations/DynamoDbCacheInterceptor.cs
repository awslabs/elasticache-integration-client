// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Net;
using Amazon.Runtime;

namespace Amazon.ElastiCache.Integrations;

internal sealed class DynamoDbCacheInterceptor(ElastiCacheIntegrationsCache cache, RoutingPredicates predicates, AWSCredentials credentials)
    : IElastiCacheIntegrationsRequestInterceptor
{
    private static readonly string[] AdditionalExcludedHeaders = ["host", "x-amz-content-sha256"];

    private const string TargetPrefix = "DynamoDB_20120810.";

    private const string CredentialField = "Credential=";

    private long _otherCredentialRequests;

    public async ValueTask<HttpResponseMessage?> InterceptAsync(
        HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (request.Method != HttpMethod.Post || request.RequestUri is not { IsAbsoluteUri: true } url
            || GetOperation(request) is not { } operation || request.Content is not { } content)
        {
            return null;
        }

        // DynamoDB's SDK serializes JSON into replayable byte content. Leave streams and custom
        // content untouched, even when they advertise a length, so origin still owns their reads.
        var contentType = content.GetType();
        if ((contentType != typeof(ByteArrayContent) && contentType != typeof(ReadOnlyMemoryContent)
                && contentType != typeof(StringContent))
            || content.Headers.ContentLength is not (>= 0 and < ElastiCacheIntegrationsProtocol.MaxRequestFrameBytes))
        {
            return null;
        }

        // The cache serves a request as the identity that signed in to it. A request signed with other
        // credentials, such as one from another client created from the same configuration, goes to
        // DynamoDB as signed, so IAM authorizes it for its own identity. The Java client does the same
        // for a request that overrides its credentials.
        if (!await IsSignedWithCacheCredentialsAsync(request, cancellationToken).ConfigureAwait(false))
        {
            if (CacheEventSource.ShouldReport(Interlocked.Increment(ref _otherCredentialRequests)))
            {
                CacheEventSource.Log.RequestSignedWithOtherCredentials();
            }

            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }

        try
        {
            await content.LoadIntoBufferAsync(ElastiCacheIntegrationsProtocol.MaxRequestFrameBytes).ConfigureAwait(false);
        }
        catch (HttpRequestException)
        {
            // Built-in byte content can still exceed the buffer limit if Content-Length was supplied manually.
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }

        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, values) in request.Headers.NonValidated.Concat(content.Headers.NonValidated))
        {
            var normalized = name.ToLowerInvariant();
            if (!ElastiCacheIntegrationsProtocol.IsExcludedHeader(normalized) && !AdditionalExcludedHeaders.Contains(normalized))
            {
                headers[normalized] = values.ToString();
            }
        }

        var body = await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
        var cacheRequest = new ElastiCacheIntegrationsRequest(request.Method.Method, url.AbsoluteUri, headers, body, "dynamodb", operation);
        ElastiCacheIntegrationsResponse? cached;
        try
        {
            cached = await cache.TrySendAsync(cacheRequest, config => predicates.Matches(config, cacheRequest), cancellationToken)
                .ConfigureAwait(false);
        }
        catch (ElastiCacheIntegrationsRequestNotSentException)
        {
            // This exception is only raised before the cache sees the request.
            cancellationToken.ThrowIfCancellationRequested();
            return null;
        }

        cancellationToken.ThrowIfCancellationRequested();
        return cached is null ? null : ToHttpResponse(cached, request);
    }

    private async ValueTask<bool> IsSignedWithCacheCredentialsAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (SigningAccessKey(request) is not { } accessKey)
        {
            return false;
        }

        try
        {
            // The SDK has just read the same provider to sign the request, so this is normally its cached value.
            var current = await credentials.GetCredentialsAsync().ConfigureAwait(false);
            return string.Equals(current?.AccessKey, accessKey, StringComparison.Ordinal);
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            // The SDK signed the request, so it can still send it to DynamoDB. A provider's own
            // timeout can surface as a cancellation that the caller did not request.
            return false;
        }
    }

    /// <summary>The access key ID in a SigV4 <c>Authorization</c> header, or null when there is none.</summary>
    internal static string? SigningAccessKey(HttpRequestMessage request)
    {
        // For example: AWS4-HMAC-SHA256 Credential=AKID/20261218/us-east-1/dynamodb/aws4_request, SignedHeaders=..., Signature=...
        if (!request.Headers.NonValidated.TryGetValues("authorization", out var values) || values.Count != 1)
        {
            return null;
        }

        var header = values.ToString();
        var start = header.IndexOf(CredentialField, StringComparison.Ordinal);
        if (start < 0)
        {
            return null;
        }

        start += CredentialField.Length;
        var end = header.IndexOf('/', start);
        return end > start ? header[start..end] : null;
    }

    private static string? GetOperation(HttpRequestMessage request)
    {
        if (!request.Headers.NonValidated.TryGetValues("x-amz-target", out var targets) || targets.Count != 1)
        {
            return null;
        }

        var target = targets.ToString();
        if (!target.StartsWith(TargetPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var operation = target[TargetPrefix.Length..];
        return operation.Length == 0 ? null : operation;
    }

    private static HttpResponseMessage ToHttpResponse(ElastiCacheIntegrationsResponse cached, HttpRequestMessage request)
    {
        var response = new HttpResponseMessage((HttpStatusCode)cached.StatusCode)
        {
            Content = new ReadOnlyMemoryContent(cached.Body),
            RequestMessage = request,
        };
        foreach (var (name, value) in cached.Headers)
        {
            if (!response.Headers.TryAddWithoutValidation(name, value))
            {
                response.Content.Headers.TryAddWithoutValidation(name, value);
            }
        }

        return response;
    }

    public void Dispose() => cache.Dispose();

    public ValueTask DisposeAsync() => cache.DisposeAsync();
}
