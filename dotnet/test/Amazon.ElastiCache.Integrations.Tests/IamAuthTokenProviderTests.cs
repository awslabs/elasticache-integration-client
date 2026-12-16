// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using Amazon.Runtime;

namespace Amazon.ElastiCache.Integrations.Tests;

public class IamAuthTokenProviderTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 17, 8, 30, 0, TimeSpan.Zero);

    // Reference signatures from botocore 1.43.51 at Now, also verified with Node SignatureV4.
    public static TheoryData<string, string, string, string, string, string?, string> Vectors => new()
    {
        {
            "my-cache", "my-user", "us-east-1", "AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY", "FwoGZXIvYXdzEBYaDHqa0AP",
            "my-cache/?Action=connect&User=my-user&ResourceType=ServerlessCache&X-Amz-Algorithm=AWS4-HMAC-SHA256"
            + "&X-Amz-Credential=AKIAIOSFODNN7EXAMPLE%2F20261017%2Fus-east-1%2Felasticache%2Faws4_request&X-Amz-Date=20261017T083000Z"
            + "&X-Amz-Expires=900&X-Amz-SignedHeaders=host&X-Amz-Security-Token=FwoGZXIvYXdzEBYaDHqa0AP"
            + "&X-Amz-Signature=5cd6d1367ef6a6c9c76ef37b1017b7158e33d14213bbed71a2cefab5059e3e9c"
        },
        {
            "my-cache", "default.iam-user", "eu-west-1", "AKIAIOSFODNN7EXAMPLE", "wJalrXUtnFEMI/K7MDENG/bPxRfiCYEXAMPLEKEY", null,
            "my-cache/?Action=connect&User=default.iam-user&ResourceType=ServerlessCache&X-Amz-Algorithm=AWS4-HMAC-SHA256"
            + "&X-Amz-Credential=AKIAIOSFODNN7EXAMPLE%2F20261017%2Feu-west-1%2Felasticache%2Faws4_request&X-Amz-Date=20261017T083000Z"
            + "&X-Amz-Expires=900&X-Amz-SignedHeaders=host"
            + "&X-Amz-Signature=547c1161244e4b15484a427773684cbda918d3f20975acd6d60f990330283356"
        },
    };

    [Theory]
    [MemberData(nameof(Vectors))]
    public async Task TokenMatchesReferenceVector(string cache, string user, string region, string accessKey, string secretKey, string? sessionToken, string expected)
    {
        AWSCredentials credentials = sessionToken is null
            ? new BasicAWSCredentials(accessKey, secretKey)
            : new SessionAWSCredentials(accessKey, secretKey, sessionToken);
        var provider = new IamAuthTokenProvider(cache.ToUpperInvariant(), user.ToUpperInvariant(), region, credentials, new SigningClock());

        var auth = await provider.GetAuthAsync(TestContext.Current.CancellationToken);

        Assert.Equal(user, auth.UserId);
        Assert.StartsWith($"{cache}/?", auth.Token);
        Assert.Equal(QueryParameters(expected), QueryParameters(auth.Token));
    }

    [Theory]
    [InlineData("cache", "invalid.user", "UserId", @"\A(?:default\.)?[a-z][a-z0-9-]*\z")]
    [InlineData("my--cache", "user", "CacheName", @"\A[a-z][a-z0-9]*(?:-[a-z0-9]+)*\z")]
    public void TranslatesToolkitValidation(string cache, string user, string parameter, string rule)
    {
        var error = Assert.Throws<ElastiCacheIntegrationsConfigurationException>(
            () => new IamAuthTokenProvider(cache, user, "us-east-1", new AnonymousAWSCredentials()));

        Assert.Equal($"The value must match {rule}. (Parameter '{parameter}')", error.Message);
    }

    private static string[] QueryParameters(string token) =>
        token.Split('?', 2)[1].Split('&').Select(Uri.UnescapeDataString).Order(StringComparer.Ordinal).ToArray();

    private sealed class SigningClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now.ToOffset(TimeSpan.FromHours(-9));
    }

    [Fact]
    public async Task CanceledCredentialWaitsShareOneUnfinishedSdkRead()
    {
        var token = TestContext.Current.CancellationToken;
        var credentials = new PendingCredentials();
        var provider = new IamAuthTokenProvider("cache", "user", "us-east-1", credentials);

        for (var attempt = 0; attempt < 2; attempt++)
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token);
            var auth = provider.GetAuthAsync(cancel.Token).AsTask();
            cancel.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => auth);
        }

        Assert.Equal(1, credentials.Reads);
        var next = provider.GetAuthAsync(token).AsTask();
        credentials.Complete();
        Assert.Contains("Action=connect", QueryParameters((await next).Token));
    }

    [Fact]
    public async Task FaultedCredentialReadPreservesItsCause()
    {
        var cause = new AmazonClientException("SSO session expired.");
        var credentials = new StubCredentials(Task.FromException<ImmutableCredentials>(cause));
        var provider = new IamAuthTokenProvider("cache", "user", "us-east-1", credentials);

        var error = await Assert.ThrowsAsync<ElastiCacheIntegrationsConnectionException>(
            () => provider.GetAuthAsync(TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(IamAuthTokenProvider.FailedMessage, error.Message);
        Assert.Same(cause, error.InnerException);
    }

    [Fact]
    public async Task MissingCredentialsAreReportedSeparately()
    {
        var credentials = new StubCredentials(Task.FromResult<ImmutableCredentials>(null!));
        var provider = new IamAuthTokenProvider("cache", "user", "us-east-1", credentials);

        var error = await Assert.ThrowsAsync<ElastiCacheIntegrationsConnectionException>(
            () => provider.GetAuthAsync(TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(IamAuthTokenProvider.NoCredentialsMessage, error.Message);
        Assert.Null(error.InnerException);
    }

    private sealed class StubCredentials(Task<ImmutableCredentials> read) : AWSCredentials
    {
        public override ImmutableCredentials GetCredentials() => throw new NotSupportedException();

        public override Task<ImmutableCredentials> GetCredentialsAsync() => read;
    }

    private sealed class PendingCredentials : AWSCredentials
    {
        private readonly TaskCompletionSource<ImmutableCredentials> _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int Reads { get; private set; }

        public void Complete() => _pending.SetResult(new ImmutableCredentials("TEST", "test-signing-key", null));

        public override ImmutableCredentials GetCredentials() => throw new NotSupportedException();

        public override Task<ImmutableCredentials> GetCredentialsAsync()
        {
            Reads++;
            return _pending.Task;
        }
    }
}
