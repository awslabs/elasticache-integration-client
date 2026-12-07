// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace Amazon.ElastiCache.Integrations;

/// <summary>Base class for ElastiCache Integrations errors other than retryable cache unavailability.</summary>
public class ElastiCacheIntegrationsException : Exception
{
    /// <summary>Creates an exception with a message.</summary>
    public ElastiCacheIntegrationsException(string message) : base(message)
    {
    }

    /// <summary>Creates an exception with a message and its cause.</summary>
    public ElastiCacheIntegrationsException(string message, Exception? innerException) : base(message, innerException)
    {
    }
}

/// <summary>An option or argument is invalid.</summary>
public sealed class ElastiCacheIntegrationsConfigurationException : ElastiCacheIntegrationsException
{
    /// <summary>Creates a configuration exception with a message.</summary>
    public ElastiCacheIntegrationsConfigurationException(string message)
        : base(message)
    {
    }

    /// <summary>Creates a configuration exception with a message and its cause.</summary>
    public ElastiCacheIntegrationsConfigurationException(string message, Exception? innerException) : base(message, innerException)
    {
    }
}

/// <summary>The cache rejected the configuration overrides.</summary>
public sealed class ElastiCacheIntegrationsOverridesRejectedException : ElastiCacheIntegrationsException
{
    /// <summary>Creates the exception with a message and the cache error.</summary>
    public ElastiCacheIntegrationsOverridesRejectedException(string message, ElastiCacheIntegrationsRejectedException innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>A connection bring-up step failed, other than the cache rejecting the client config.</summary>
public class ElastiCacheIntegrationsConnectionException : ElastiCacheIntegrationsException
{
    /// <summary>Creates the exception with a message and an optional cause.</summary>
    public ElastiCacheIntegrationsConnectionException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>The cache rejected the IAM credentials during connection setup.</summary>
public sealed class ElastiCacheIntegrationsAuthException : ElastiCacheIntegrationsException
{
    /// <summary>Creates the exception with a message.</summary>
    public ElastiCacheIntegrationsAuthException(string message) : base(message)
    {
    }
}

/// <summary>No cache connection is usable within the configured reconnect wait.</summary>
/// <remarks>
/// The AWS SDK can retry this transport error according to its configured retry policy.
/// </remarks>
public sealed class ElastiCacheIntegrationsCacheUnavailableException : HttpRequestException
{
    /// <summary>Creates the exception with a message and an optional cause.</summary>
    public ElastiCacheIntegrationsCacheUnavailableException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>The connection died while a request was in flight.</summary>
public sealed class ElastiCacheIntegrationsConnectionLostException : ElastiCacheIntegrationsException
{
    /// <summary>Creates the exception with a message and an optional cause.</summary>
    public ElastiCacheIntegrationsConnectionLostException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>The request exceeded a local limit before it was sent to the cache.</summary>
public sealed class ElastiCacheIntegrationsRequestNotSentException : ElastiCacheIntegrationsException
{
    /// <summary>Creates the exception with a message and an optional cause.</summary>
    public ElastiCacheIntegrationsRequestNotSentException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>The routing predicates in the cache configuration cannot be compiled.</summary>
public sealed class ElastiCacheIntegrationsConfigUnevaluableException : ElastiCacheIntegrationsException
{
    internal ElastiCacheIntegrationsConfigUnevaluableException(string message, Exception? cause = null)
        : base(message, cause)
    {
    }
}

/// <summary>A reply was malformed or could not be decoded.</summary>
public sealed class ElastiCacheIntegrationsProtocolException : ElastiCacheIntegrationsException
{
    /// <summary>Creates the exception with a message and an optional cause.</summary>
    public ElastiCacheIntegrationsProtocolException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>A request got no reply within its timeout.</summary>
public sealed class ElastiCacheIntegrationsTimeoutException : ElastiCacheIntegrationsException
{
    /// <summary>Creates the exception with a message and an optional cause.</summary>
    public ElastiCacheIntegrationsTimeoutException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }
}

/// <summary>The cache answered with a <c>-CODE message</c> error reply.</summary>
public sealed class ElastiCacheIntegrationsRejectedException : ElastiCacheIntegrationsException
{
    internal ElastiCacheIntegrationsRejectedException(string code, string? serverMessage)
        : base(string.IsNullOrEmpty(serverMessage) ? code : $"{code} {serverMessage}")
    {
        Code = code;
        ServerMessage = serverMessage ?? string.Empty;
    }

    /// <summary>The error code without the leading <c>-</c>, for example <c>UNSUPPORTED</c>.</summary>
    public string Code { get; }

    /// <summary>The text after the code; empty when the reply has none.</summary>
    public string ServerMessage { get; }
}
