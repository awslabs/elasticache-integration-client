// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

package software.amazon.elasticache.integrations.integ;

import java.net.InetAddress;
import java.net.UnknownHostException;
import java.util.ArrayList;
import java.util.List;
import org.opentest4j.AssertionFailedError;
import software.amazon.awssdk.regions.Region;

/**
 * The live test settings. The variable names match {@code .env.example}.
 *
 * <p>An empty value counts as unset. {@code userId} is null when unset, which selects the client's
 * default. Java uses the JVM trust store, so {@code ELASTICACHE_CA_CERT} does not apply.
 */
record LiveSettings(
        String host,
        String port,
        String cacheName,
        String userId,
        String tableName,
        Region region,
        String tunnelHost) {

    /**
     * Reads the settings from the environment. A missing required variable fails, because running
     * {@code ./gradlew liveTest} means the caller expects a cache.
     */
    static LiveSettings fromEnvironment() {
        List<String> missing = new ArrayList<>();
        for (String name : new String[] {"ELASTICACHE_CACHE_HOST", "ELASTICACHE_CACHE_NAME"}) {
            if (env(name) == null) {
                missing.add(name);
            }
        }
        if (!missing.isEmpty()) {
            throw new AssertionFailedError(
                    "set " + String.join(" and ", missing) + " to run the live tests");
        }
        LiveSettings settings =
                new LiveSettings(
                        env("ELASTICACHE_CACHE_HOST"),
                        orDefault(env("ELASTICACHE_CACHE_PORT"), "6379"),
                        env("ELASTICACHE_CACHE_NAME"),
                        env("ELASTICACHE_CACHE_USER_ID"),
                        orDefault(env("ELASTICACHE_TABLE_NAME"), "ElastiCacheIntegrationsTestTable"),
                        Region.of(orDefault(env("AWS_REGION"), "us-east-1")),
                        env("ELASTICACHE_TUNNEL_HOST"));
        settings.requireTunnelResolution();
        return settings;
    }

    String endpoint() {
        return host + ":" + port;
    }

    /**
     * Fails when {@code ELASTICACHE_TUNNEL_HOST} is set but the cache host does not resolve to it.
     * {@code TunnelResolverProvider} from the examples output does the resolving, so only the cache
     * host goes to the tunnel and TLS still checks the cache's name.
     */
    private void requireTunnelResolution() {
        if (tunnelHost == null) {
            return;
        }
        try {
            if (!InetAddress.getByName(host).equals(InetAddress.getByName(tunnelHost))) {
                throw new AssertionFailedError(
                        host + " did not resolve to ELASTICACHE_TUNNEL_HOST " + tunnelHost);
            }
        } catch (UnknownHostException e) {
            throw new AssertionFailedError("cannot resolve " + host + " or " + tunnelHost, e);
        }
    }

    private static String env(String name) {
        String value = System.getenv(name);
        return value == null || value.isEmpty() ? null : value;
    }

    private static String orDefault(String value, String fallback) {
        return value == null ? fallback : value;
    }
}
