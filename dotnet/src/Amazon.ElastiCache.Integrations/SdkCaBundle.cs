// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

using System.Reflection;
using System.Runtime.ExceptionServices;
using Amazon.Runtime;

namespace Amazon.ElastiCache.Integrations;

/// <summary>
/// Applies <c>AWS_CA_BUNDLE</c> to the origin handler the way the SDK applies it to its own HTTP client.
/// AWSSDK.Core 4.1.1 added the setting and does not apply it to a custom <see cref="HttpClientFactory"/>.
/// </summary>
internal static class SdkCaBundle
{
    internal const string EnvironmentVariable = "AWS_CA_BUNDLE";

    // The SDK applies the bundle in a private method that 4.1.1 added.
    internal static readonly MethodInfo? SdkApply = typeof(HttpRequestMessageFactory).GetMethod(
        "ApplyCABundle", BindingFlags.NonPublic | BindingFlags.Static, [typeof(SocketsHttpHandler)]);

    // Detected by version rather than by member, so an SDK that renames the method still refuses the setting.
    internal static readonly bool SdkSupportsCaBundle = SupportsCaBundle(
        typeof(HttpRequestMessageFactory).Assembly.GetCustomAttribute<AssemblyFileVersionAttribute>()?.Version);

    /// <summary>Whether an AWSSDK.Core file version reads the setting. An unreadable version counts as one that does.</summary>
    internal static bool SupportsCaBundle(string? fileVersion) =>
        !Version.TryParse(fileVersion, out var version) || version >= new Version(4, 1, 1, 0);

    public static void Apply(SocketsHttpHandler handler) =>
        Apply(handler, SdkApply, SdkSupportsCaBundle, () => Environment.GetEnvironmentVariable(EnvironmentVariable));

    internal static void Apply(SocketsHttpHandler handler, MethodInfo? sdkApply, bool sdkSupportsCaBundle, Func<string?> readSetting)
    {
        if (sdkApply is null)
        {
            // Ignoring the setting would trust a different set of roots than the SDK does.
            if (sdkSupportsCaBundle && !string.IsNullOrEmpty(readSetting()))
            {
                throw new ElastiCacheIntegrationsConfigurationException(
                    $"{EnvironmentVariable} is set, but the integration cannot apply it with this AWSSDK.Core version. "
                    + "Use an AWSSDK.Core version that the integration supports.");
            }

            return;
        }

        try
        {
            sdkApply.Invoke(null, [handler]);
        }
        catch (TargetInvocationException error) when (error.InnerException is not null)
        {
            // An unreadable bundle fails the same way as for an SDK-created client.
            ExceptionDispatchInfo.Throw(error.InnerException);
        }
    }
}
