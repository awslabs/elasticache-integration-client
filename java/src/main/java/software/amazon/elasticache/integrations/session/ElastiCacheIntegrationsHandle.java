// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

package software.amazon.elasticache.integrations.session;

import java.io.Closeable;
import java.security.NoSuchAlgorithmException;
import java.util.ArrayList;
import java.util.List;
import java.util.Map;
import java.util.function.Supplier;
import javax.net.ssl.SSLContext;
import software.amazon.awssdk.http.SdkHttpClient;
import software.amazon.awssdk.http.apache.ApacheHttpClient;
import software.amazon.elasticache.integrations.auth.AuthCredentials;
import software.amazon.elasticache.integrations.auth.IamAuthTokenProvider;
import software.amazon.elasticache.integrations.connection.ElastiCacheIntegrationsConnector;
import software.amazon.elasticache.integrations.exception.ElastiCacheIntegrationsError;

/**
 * Owns the session, interceptor and transport that {@link ElastiCacheIntegrationsClient} installs
 * into a synchronous SDK client builder.
 *
 * <p>Closing the handle closes the transport, which closes the session, then the IAM token manager,
 * then the origin transport if the handle created it. The SDK client closes the transport when the
 * application closes the client.
 */
class ElastiCacheIntegrationsHandle implements Closeable {

    private final ElastiCacheIntegrationsSessionPool pool;
    private final ElastiCacheIntegrationsInterceptor interceptor;
    private final ElastiCacheIntegrationsHttpClient httpClient;
    private final ManagedIamAuthProvider ownedAuthProvider;
    private boolean opened = false;
    private boolean closed = false;

    private ElastiCacheIntegrationsHandle(
            ElastiCacheIntegrationsSessionPool pool,
            SdkHttpClient originClient,
            boolean ownsOriginClient,
            ManagedIamAuthProvider ownedAuthProvider) {
        this.pool = pool;
        this.interceptor =
                new ElastiCacheIntegrationsInterceptor(
                        pool, originClient, ownsOriginClient, true, ownedAuthProvider);
        this.httpClient = interceptor.getHttpClient();
        this.ownedAuthProvider = ownedAuthProvider;
    }

    /**
     * Get the interceptor to add to the SDK client builder's override configuration.
     *
     * @return the interceptor
     */
    public ElastiCacheIntegrationsInterceptor getInterceptor() {
        return interceptor;
    }

    /**
     * Get the transport that attempts Cache and falls back to the origin service.
     *
     * @return the HTTP client
     */
    public ElastiCacheIntegrationsHttpClient getHttpClient() {
        return httpClient;
    }

    /**
     * Get the first session in the pool, the only one when the pool size is 1.
     *
     * @return the first session
     */
    public ElastiCacheIntegrationsSession getSession() {
        return pool.sessions().get(0);
    }

    /**
     * Open the Cache session (connect, HELLO/authenticate, config exchange).
     *
     * <p>This must be called before using the SDK client.
     *
     * @throws ElastiCacheIntegrationsError if opening fails
     */
    public void open() {
        if (opened) {
            throw new ElastiCacheIntegrationsError("Handle already opened");
        }
        if (closed) {
            throw new ElastiCacheIntegrationsError("Handle already closed");
        }
        pool.open();
        opened = true;
    }

    /** Get the IAM token manager adapter this handle owns, or null when auth is caller-owned. */
    ManagedIamAuthProvider getOwnedAuthProvider() {
        return ownedAuthProvider;
    }

    /** Close the transport, session, token manager and owned origin transport. Idempotent. */
    @Override
    public void close() {
        if (closed) {
            return;
        }
        closed = true;
        httpClient.close();
    }

    /**
     * Check if the handle is open and ready.
     *
     * @return true after a successful {@link #open()} and before {@link #close()}, while the session
     *     is open
     */
    public boolean isOpen() {
        return opened && !closed && pool.isOpen();
    }

    /**
     * Create a new builder.
     *
     * @return a new builder
     */
    public static Builder builder() {
        return new Builder();
    }

    /** Builder for ElastiCacheIntegrationsHandle. */
    public static final class Builder {
        private String host;
        private int port = 6379;
        private SSLContext sslContext;
        private Supplier<AuthCredentials> authProvider;
        private IamAuthTokenProvider iamAuthProvider;
        private ManagedIamAuthProvider managedAuthProvider;
        private Map<String, Object> overrides;
        private int requestTimeoutMs = ElastiCacheIntegrationsConnector.DEFAULT_REQUEST_TIMEOUT_MS;
        private ReconnectPolicy reconnectPolicy = ReconnectPolicy.defaults();
        private int connectionPoolSize = 1;
        private long stalenessDurationSeconds =
                ElastiCacheIntegrationsSession.DEFAULT_STALENESS_DURATION_SECONDS;
        private SdkHttpClient originHttpClient;

        private Builder() {}

        /**
         * Set the cache host (required).
         *
         * @param host the cache host
         * @return this builder
         */
        public Builder host(String host) {
            this.host = host;
            return this;
        }

        /**
         * Set the cache port (default: 6379).
         *
         * @param port the cache port
         * @return this builder
         */
        public Builder port(int port) {
            this.port = port;
            return this;
        }

        /**
         * Set the SSL context (optional, uses default if not specified).
         *
         * @param sslContext the TLS context for the cache connection
         * @return this builder
         */
        public Builder sslContext(SSLContext sslContext) {
            this.sslContext = sslContext;
            return this;
        }

        /**
         * Set the auth provider (required).
         *
         * <p>Other caller-supplied providers remain caller-owned.
         *
         * @param authProvider supplies AUTH credentials for each handshake
         * @return this builder
         */
        public Builder authProvider(Supplier<AuthCredentials> authProvider) {
            if (authProvider instanceof IamAuthTokenProvider) {
                return authProvider((IamAuthTokenProvider) authProvider);
            }
            this.authProvider = authProvider;
            this.iamAuthProvider = null;
            return this;
        }

        /**
         * Set an IAM provider whose auto-refresh manager is owned by this handle.
         *
         * @param authProvider the IAM token provider
         * @return this builder
         */
        public Builder authProvider(IamAuthTokenProvider authProvider) {
            this.iamAuthProvider = authProvider;
            this.authProvider = null;
            return this;
        }

        /** Set a token manager adapter whose lifecycle this handle owns. */
        Builder managedAuthProvider(ManagedIamAuthProvider managedAuthProvider) {
            this.managedAuthProvider = managedAuthProvider;
            this.authProvider = null;
            this.iamAuthProvider = null;
            return this;
        }

        /**
         * Set static auth credentials (convenience for non-IAM auth).
         *
         * @param userId the user ID for AUTH
         * @param authToken the password or token for AUTH
         * @return this builder
         */
        public Builder authCredentials(String userId, String authToken) {
            this.authProvider = () -> new AuthCredentials(userId, authToken);
            this.iamAuthProvider = null;
            return this;
        }

        /**
         * Set optional settings that change what Cache caches: which tables and operations to cache,
         * and the cache entry lifetimes.
         *
         * <p>{@code cached_tables} and {@code cached_operations} are allowlists. Each empty or absent
         * means everything, so keeping a table out of the cache means naming the tables that should be
         * cached rather than naming the one that should not. The lifetimes ({@code item_ttl}, {@code
         * item_negative_ttl}, {@code query_ttl}, {@code scan_ttl}) and {@code item_write_behavior}
         * apply connection-wide, or per table under {@code table_overrides}. The settings are sent
         * through the internal {@code aws.config} command.
         *
         * <p>The map is sent as given. A field name the cache does not recognise is ignored, so a typo
         * or a stale key is dropped without an error.
         *
         * @param overrides the cache policy overrides
         * @return this builder
         */
        public Builder overrides(Map<String, Object> overrides) {
            this.overrides = overrides;
            return this;
        }

        /**
         * Set the maximum time, in milliseconds, to wait for each Cache request response (default:
         * 5000).
         *
         * @param requestTimeoutMs the request timeout in milliseconds
         * @return this builder
         */
        public Builder requestTimeoutMs(int requestTimeoutMs) {
            this.requestTimeoutMs = requestTimeoutMs;
            return this;
        }

        /**
         * Set reconnect and origin-fallback behavior.
         *
         * @param reconnectPolicy the reconnect policy
         * @return this builder
         * @throws NullPointerException if {@code reconnectPolicy} is null
         */
        public Builder reconnectPolicy(ReconnectPolicy reconnectPolicy) {
            if (reconnectPolicy == null) {
                throw new NullPointerException("reconnectPolicy");
            }
            this.reconnectPolicy = reconnectPolicy;
            return this;
        }

        /**
         * Set how long, in seconds, the client may use the resolved config without confirmation from
         * the cache. After this time, the client reconnects to get a current config. Defaults to 3600
         * seconds and must be a positive whole number.
         *
         * @param stalenessDurationSeconds the staleness window in seconds
         * @return this builder
         */
        public Builder stalenessDurationSeconds(long stalenessDurationSeconds) {
            this.stalenessDurationSeconds = stalenessDurationSeconds;
            return this;
        }

        /**
         * Set how many sessions, each with its own connection, requests are spread across (default: 1).
         *
         * @param connectionPoolSize the number of sessions, at least 1
         * @return this builder
         */
        public Builder connectionPoolSize(int connectionPoolSize) {
            this.connectionPoolSize = connectionPoolSize;
            return this;
        }

        /**
         * Set a caller-managed HTTP client for origin fallback.
         *
         * <p>Cache does not close a caller-provided client.
         *
         * @param originHttpClient the HTTP client for origin requests
         * @return this builder
         */
        public Builder originHttpClient(SdkHttpClient originHttpClient) {
            this.originHttpClient = originHttpClient;
            return this;
        }

        /**
         * Build the handle.
         *
         * @return the handle, not yet opened
         * @throws ElastiCacheIntegrationsError if required fields are missing
         */
        public ElastiCacheIntegrationsHandle build() {
            if (host == null || host.isEmpty()) {
                throw new ElastiCacheIntegrationsError("host is required");
            }
            if (authProvider == null && iamAuthProvider == null && managedAuthProvider == null) {
                throw new ElastiCacheIntegrationsError("authProvider is required");
            }

            SSLContext ssl = sslContext;
            if (ssl == null) {
                try {
                    ssl = SSLContext.getDefault();
                } catch (NoSuchAlgorithmException e) {
                    throw new ElastiCacheIntegrationsError("Failed to get default SSLContext", e);
                }
            }

            ManagedIamAuthProvider ownedAuthProvider =
                    managedAuthProvider != null
                            ? managedAuthProvider
                            : iamAuthProvider != null ? new ManagedIamAuthProvider(iamAuthProvider) : null;
            Supplier<AuthCredentials> resolvedAuthProvider =
                    ownedAuthProvider != null ? ownedAuthProvider : authProvider;
            SdkHttpClient origin = null;
            boolean ownsOrigin = originHttpClient == null;
            try {
                SSLContext resolvedSsl = ssl;
                List<ElastiCacheIntegrationsSession> sessions = new ArrayList<>(connectionPoolSize);
                for (int i = 0; i < connectionPoolSize; i++) {
                    sessions.add(
                            new ElastiCacheIntegrationsSession(
                                    () ->
                                            new ElastiCacheIntegrationsConnector(
                                                    host,
                                                    port,
                                                    resolvedSsl,
                                                    Math.toIntExact(reconnectPolicy.getConnectionTimeoutMs()),
                                                    requestTimeoutMs,
                                                    ElastiCacheIntegrationsConnector.DEFAULT_MAX_PENDING),
                                    resolvedAuthProvider,
                                    overrides,
                                    reconnectPolicy,
                                    stalenessDurationSeconds));
                }
                ElastiCacheIntegrationsSessionPool pool = new ElastiCacheIntegrationsSessionPool(sessions);
                origin = ownsOrigin ? ApacheHttpClient.create() : originHttpClient;
                return new ElastiCacheIntegrationsHandle(pool, origin, ownsOrigin, ownedAuthProvider);
            } catch (RuntimeException failure) {
                if (ownsOrigin && origin != null) {
                    origin.close();
                }
                if (ownedAuthProvider != null) {
                    ownedAuthProvider.close();
                }
                throw failure;
            }
        }
    }
}
