// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

namespace Amazon.ElastiCache.Integrations.LiveTests;

/// <summary>Gives each test the shared clients and its own <see cref="Items"/>, which it cleans up afterwards.</summary>
public abstract class LiveTestBase(Clients clients) : IAsyncDisposable
{
    internal Clients Clients { get; } = clients;

    internal Items Items { get; } = new(clients.Origin, clients.Settings.TableName);

    public ValueTask DisposeAsync() => Items.DisposeAsync();
}
