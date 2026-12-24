// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Reflection;
using System.Security.Cryptography.X509Certificates;

namespace Amazon.ElastiCache.Integrations.Tests;

public sealed class SdkCaBundleTests
{
    private const string Setting = "/etc/ssl/bundle.pem";

    [Fact]
    public void FindsTheSdkMethodWheneverTheSdkSupportsTheSetting()
    {
        // The compatibility workflow runs this against the newest AWSSDK.Core.
        Assert.Equal(SdkCaBundle.SdkSupportsCaBundle, SdkCaBundle.SdkApply is not null);
    }

    [Theory]
    [InlineData("4.0.102.11", false)]
    [InlineData("4.1.0.1", false)]
    [InlineData("4.1.1.0", true)]
    [InlineData("4.1.100.1", true)]
    [InlineData(null, true)]
    public void TreatsAWSSDKCore411AndLaterAsReadingTheSetting(string? fileVersion, bool supported) =>
        Assert.Equal(supported, SdkCaBundle.SupportsCaBundle(fileVersion));

    [Fact]
    public void AppliesTheSettingWithTheSdkMethod()
    {
        using var handler = new SocketsHttpHandler();
        SdkCaBundle.Apply(handler, Method(nameof(TrustCustomRoots)), sdkSupportsCaBundle: true, () => null);
        Assert.Equal(X509ChainTrustMode.CustomRootTrust, handler.SslOptions.CertificateChainPolicy!.TrustMode);
    }

    [Fact]
    public void SdkFailuresKeepTheirType()
    {
        using var handler = new SocketsHttpHandler();
        var error = Assert.Throws<FileNotFoundException>(
            () => SdkCaBundle.Apply(handler, Method(nameof(FailToRead)), sdkSupportsCaBundle: true, () => null));
        Assert.Equal(Setting, error.FileName);
    }

    [Theory]
    [InlineData(false, Setting)]
    [InlineData(true, null)]
    public void DoesNothingWithoutSdkSupportOrASetting(bool sdkSupportsCaBundle, string? setting)
    {
        using var handler = new SocketsHttpHandler();
        SdkCaBundle.Apply(handler, sdkApply: null, sdkSupportsCaBundle, () => setting);
        Assert.Null(handler.SslOptions.CertificateChainPolicy);
    }

    [Fact]
    public void RefusesASettingItCannotApply()
    {
        using var handler = new SocketsHttpHandler();
        var error = Assert.Throws<ElastiCacheIntegrationsConfigurationException>(
            () => SdkCaBundle.Apply(handler, sdkApply: null, sdkSupportsCaBundle: true, () => Setting));
        Assert.StartsWith("AWS_CA_BUNDLE is set, but the integration cannot apply it", error.Message);
    }

    private static MethodInfo Method(string name) =>
        typeof(SdkCaBundleTests).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static)!;

    private static void TrustCustomRoots(SocketsHttpHandler handler) =>
        handler.SslOptions.CertificateChainPolicy = new X509ChainPolicy { TrustMode = X509ChainTrustMode.CustomRootTrust };

    private static void FailToRead(SocketsHttpHandler _) => throw new FileNotFoundException("The bundle is missing.", Setting);
}
