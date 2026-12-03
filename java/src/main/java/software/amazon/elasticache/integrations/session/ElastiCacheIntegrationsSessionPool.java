// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

package software.amazon.elasticache.integrations.session;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;
import java.util.concurrent.atomic.AtomicInteger;
import software.amazon.elasticache.integrations.exception.ElastiCacheIntegrationsConnectionError;

/**
 * Sessions that requests are spread across, each with its own connection, reconnect loop, config
 * refresh and re-AUTH. A connection writes one request to its socket at a time, so more connections
 * let more callers send at once.
 */
final class ElastiCacheIntegrationsSessionPool {
    private static final AtomicInteger THREAD_IDS = new AtomicInteger();

    private final List<ElastiCacheIntegrationsSession> sessions;
    private final AtomicInteger cursor = new AtomicInteger();

    ElastiCacheIntegrationsSessionPool(List<? extends ElastiCacheIntegrationsSession> sessions) {
        if (sessions.isEmpty()) {
            throw new IllegalArgumentException("a session pool needs at least one session");
        }
        this.sessions = Collections.unmodifiableList(new ArrayList<>(sessions));
    }

    /** A pool of one session, which behaves like that session alone. */
    static ElastiCacheIntegrationsSessionPool of(ElastiCacheIntegrationsSession session) {
        return new ElastiCacheIntegrationsSessionPool(Collections.singletonList(session));
    }

    List<ElastiCacheIntegrationsSession> sessions() {
        return sessions;
    }

    /**
     * Pick the session for one request: the next one in turn whose connection is healthy. When none
     * is, the next one in turn, which then applies its own reconnect wait and fallback window.
     */
    ElastiCacheIntegrationsSession next() {
        int size = sessions.size();
        int start = Math.floorMod(cursor.getAndIncrement(), size);
        for (int i = 0; i < size; i++) {
            ElastiCacheIntegrationsSession candidate = sessions.get((start + i) % size);
            if (candidate.isConnectionHealthy()) {
                return candidate;
            }
        }
        return sessions.get(start);
    }

    /**
     * Open every session at once, so startup takes one connection timeout rather than one per
     * session. If any session fails, close them all and throw that failure unchanged.
     */
    void open() {
        if (sessions.size() == 1) {
            // One session opens on the caller's thread, as it did before pooling.
            sessions.get(0).open();
            return;
        }
        RuntimeException[] failures = new RuntimeException[sessions.size()];
        List<Thread> openers = new ArrayList<>();
        for (int i = 0; i < sessions.size(); i++) {
            int index = i;
            Thread opener =
                    new Thread(
                            () -> {
                                try {
                                    sessions.get(index).open();
                                } catch (RuntimeException failure) {
                                    failures[index] = failure;
                                }
                            },
                            "aws-elasticache-integration-client-open-" + THREAD_IDS.incrementAndGet());
            opener.setDaemon(true);
            opener.start();
            openers.add(opener);
        }
        try {
            for (Thread opener : openers) {
                opener.join(); // join() also makes the opener's writes to failures visible here.
            }
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
            ElastiCacheIntegrationsConnectionError interrupted =
                    new ElastiCacheIntegrationsConnectionError(
                            "Interrupted while opening Cache connections", e);
            closeAfterFailedOpen(interrupted);
            throw interrupted;
        }
        for (RuntimeException failure : failures) {
            if (failure != null) {
                closeAfterFailedOpen(failure);
                throw failure;
            }
        }
    }

    /**
     * Close every session after a failed open. A close failure is added to the open failure as a
     * suppressed exception, so the caller still sees the open failure.
     */
    private void closeAfterFailedOpen(RuntimeException openFailure) {
        try {
            close();
        } catch (RuntimeException closeFailure) {
            openFailure.addSuppressed(closeFailure);
        }
    }

    /** Whether any session is still open. */
    boolean isOpen() {
        for (ElastiCacheIntegrationsSession session : sessions) {
            if (session.isOpen()) {
                return true;
            }
        }
        return false;
    }

    /**
     * Close every session. Idempotent, because closing a session is.
     *
     * <p>A session that fails to close does not stop the others. The first failure is thrown after
     * all have been tried, with the later ones suppressed.
     */
    void close() {
        RuntimeException failure = null;
        for (ElastiCacheIntegrationsSession session : sessions) {
            try {
                session.close();
            } catch (RuntimeException e) {
                if (failure == null) {
                    failure = e;
                } else {
                    failure.addSuppressed(e);
                }
            }
        }
        if (failure != null) {
            throw failure;
        }
    }
}
