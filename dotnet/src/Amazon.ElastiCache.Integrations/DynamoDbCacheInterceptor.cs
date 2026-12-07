// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Net;

namespace Amazon.ElastiCache.Integrations;

internal sealed class DynamoDbCacheInterceptor(ElastiCacheIntegrationsCache cache, RoutingPredicates predicates)
    : IElastiCacheIntegrationsRequestInterceptor
{
    private const string TargetPrefix = "DynamoDB_20120810.";

    private static readonly HashSet<string> SupportedOperations = new(StringComparer.Ordinal)
    {
        "GetItem", "BatchGetItem", "Query", "Scan", "TransactGetItems",
        "PutItem", "UpdateItem", "DeleteItem", "BatchWriteItem", "TransactWriteItems",
    };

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
            if (!ElastiCacheIntegrationsProtocol.IsExcludedHeader(normalized) && normalized is not ("host" or "x-amz-content-sha256"))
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
        return SupportedOperations.Contains(operation) ? operation : null;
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
