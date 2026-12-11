// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

package software.amazon.elasticache.integrations.integ;

import org.junit.jupiter.api.extension.ExtensionContext;
import org.junit.jupiter.api.extension.ExtensionContext.Namespace;
import org.junit.jupiter.api.extension.ParameterContext;
import org.junit.jupiter.api.extension.ParameterResolver;
import software.amazon.awssdk.services.dynamodb.DynamoDbAsyncClient;
import software.amazon.awssdk.services.dynamodb.DynamoDbClient;

/**
 * Gives a live test the {@code DynamoDbClient} or {@code DynamoDbAsyncClient} with ElastiCache
 * Integrations installed and its own {@link LiveItems}.
 *
 * <p>The clients live in the root store, so the whole run creates them once and JUnit closes them
 * at the end. The items live in the test's store, so JUnit deletes them when the test ends, pass or
 * fail.
 */
public final class LiveExtension implements ParameterResolver {

    private static final Namespace NAMESPACE = Namespace.create(LiveExtension.class);

    @Override
    public boolean supportsParameter(ParameterContext parameter, ExtensionContext context) {
        Class<?> type = parameter.getParameter().getType();
        return type == DynamoDbClient.class
                || type == DynamoDbAsyncClient.class
                || type == LiveItems.class;
    }

    @Override
    public Object resolveParameter(ParameterContext parameter, ExtensionContext context) {
        LiveClients clients =
                context
                        .getRoot()
                        .getStore(NAMESPACE)
                        .getOrComputeIfAbsent(LiveClients.class, key -> new LiveClients(), LiveClients.class);
        Class<?> type = parameter.getParameter().getType();
        if (type == DynamoDbClient.class) {
            return clients.cached;
        }
        if (type == DynamoDbAsyncClient.class) {
            return clients.cachedAsync;
        }
        return context
                .getStore(NAMESPACE)
                .getOrComputeIfAbsent(
                        LiveItems.class,
                        key -> new LiveItems(clients.origin, clients.settings.tableName()),
                        LiveItems.class);
    }
}
