// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

package software.amazon.elasticache.integrations.session;

import java.util.ArrayList;
import java.util.Collections;
import java.util.List;
import java.util.concurrent.ThreadFactory;
import java.util.concurrent.ThreadLocalRandom;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.function.IntUnaryOperator;
import software.amazon.elasticache.integrations.exception.ElastiCacheIntegrationsConnectionError;

/**
 * Sessions that requests are spread across, each with its own connection, reconnect loop, config
 * refresh and re-AUTH. A connection writes one request to its socket at a time, so more connections
 * let more callers send at once. A request takes the less busy of two sessions picked at random.
 */
final class ElastiCacheIntegrationsSessionPool {
    private static final AtomicInteger THREAD_IDS = new AtomicInteger();

    private final List<ElastiCacheIntegrationsSession> sessions;
    private final ThreadFactory openerThreads;
    private final IntUnaryOperator randomIndex;

    ElastiCacheIntegrationsSessionPool(List<? extends ElastiCacheIntegrationsSession> sessions) {
        this(
                sessions,
                opener ->
                        new Thread(
                                opener, "aws-elasticache-integration-client-open-" + THREAD_IDS.incrementAndGet()));
    }

    /** Package-private for testing: tests pass a factory that fails to create a thread. */
    ElastiCacheIntegrationsSessionPool(
            List<? extends ElastiCacheIntegrationsSession> sessions, ThreadFactory openerThreads) {
        this(sessions, openerThreads, bound -> ThreadLocalRandom.current().nextInt(bound));
    }

    /** Package-private for testing: tests pass the random choice of sessions. */
    ElastiCacheIntegrationsSessionPool(
            List<? extends ElastiCacheIntegrationsSession> sessions,
            ThreadFactory openerThreads,
            IntUnaryOperator randomIndex) {
        if (sessions.isEmpty()) {
            throw new IllegalArgumentException("a session pool needs at least one session");
        }
        this.sessions = Collections.unmodifiableList(new ArrayList<>(sessions));
        this.openerThreads = openerThreads;
        this.randomIndex = randomIndex;
    }

    /** A pool of one session, which behaves like that session alone. */
    static ElastiCacheIntegrationsSessionPool of(ElastiCacheIntegrationsSession session) {
        return new ElastiCacheIntegrationsSessionPool(Collections.singletonList(session));
    }

    List<ElastiCacheIntegrationsSession> sessions() {
        return sessions;
    }

    /**
     * Pick the session for one request: the less busy of two picked at random. A session with a
     * healthy connection beats one without, then the one with fewer requests in flight wins. This
     * takes constant time whatever the pool size. When the winner is down or has no free capacity,
     * look at every session and take the best one. When none is healthy, keep the winner, so requests
     * spread across sessions and each applies its own reconnect wait and fallback window.
     */
    ElastiCacheIntegrationsSession next() {
        int size = sessions.size();
        if (size == 1) {
            return sessions.get(0);
        }
        int first = randomIndex.applyAsInt(size);
        int second = randomIndex.applyAsInt(size - 1);
        if (second >= first) {
            second++;
        }
        ElastiCacheIntegrationsSession winner = lessLoaded(sessions.get(first), sessions.get(second));
        if (winner.isConnectionHealthy() && !winner.isSaturated()) {
            return winner;
        }
        ElastiCacheIntegrationsSession best = sessions.get(0);
        for (int i = 1; i < size; i++) {
            best = lessLoaded(best, sessions.get(i));
        }
        return best.isConnectionHealthy() ? best : winner;
    }

    /** The session to send to: healthy over down, then fewer requests in flight, then {@code a}. */
    private static ElastiCacheIntegrationsSession lessLoaded(
            ElastiCacheIntegrationsSession a, ElastiCacheIntegrationsSession b) {
        boolean aHealthy = a.isConnectionHealthy();
        if (aHealthy != b.isConnectionHealthy()) {
            return aHealthy ? a : b;
        }
        return b.inFlight() < a.inFlight() ? b : a;
    }

    /**
     * Open every session at once, so startup takes one connection timeout rather than one per
     * session. If any session fails, close them all and throw that failure unchanged, including an
     * {@link Error} such as running out of native threads.
     */
    void open() {
        if (sessions.size() == 1) {
            // One session opens on the caller's thread, as it did before pooling.
            sessions.get(0).open();
            return;
        }
        Throwable[] failures = new Throwable[sessions.size()];
        List<Thread> openers = new ArrayList<>();
        // Starting a thread can fail, such as when the process is out of native threads. Then wait
        // for the openers that did start, so the close below also closes their sessions.
        Throwable startFailure = null;
        try {
            for (int i = 0; i < sessions.size(); i++) {
                int index = i;
                Thread opener =
                        openerThreads.newThread(
                                () -> {
                                    try {
                                        sessions.get(index).open();
                                    } catch (Throwable failure) {
                                        failures[index] = failure;
                                    }
                                });
                opener.setDaemon(true);
                opener.start();
                openers.add(opener);
            }
        } catch (Throwable failure) {
            startFailure = failure;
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
            closeAndThrow(interrupted);
        }
        if (startFailure != null) {
            closeAndThrow(startFailure);
        }
        for (Throwable failure : failures) {
            if (failure != null) {
                closeAndThrow(failure);
            }
        }
    }

    /**
     * Close every session after a failed open, then throw the open failure unchanged. A close failure
     * is added to it as a suppressed exception, so the caller still sees the open failure.
     */
    private void closeAndThrow(Throwable openFailure) {
        try {
            close();
        } catch (RuntimeException closeFailure) {
            openFailure.addSuppressed(closeFailure);
        }
        // Nothing here throws a checked exception, so a failure is unchecked or an Error.
        if (openFailure instanceof Error) {
            throw (Error) openFailure;
        }
        throw (RuntimeException) openFailure;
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
