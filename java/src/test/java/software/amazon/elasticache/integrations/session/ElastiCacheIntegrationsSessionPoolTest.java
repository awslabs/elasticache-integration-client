// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

package software.amazon.elasticache.integrations.session;

import static org.junit.jupiter.api.Assertions.assertEquals;
import static org.junit.jupiter.api.Assertions.assertFalse;
import static org.junit.jupiter.api.Assertions.assertSame;
import static org.junit.jupiter.api.Assertions.assertThrows;
import static org.junit.jupiter.api.Assertions.assertTrue;

import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashSet;
import java.util.List;
import java.util.Set;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.CyclicBarrier;
import java.util.concurrent.ThreadFactory;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicInteger;
import org.junit.jupiter.api.Test;
import software.amazon.elasticache.integrations.auth.AuthCredentials;
import software.amazon.elasticache.integrations.connection.ElastiCacheIntegrationsConnector;
import software.amazon.elasticache.integrations.exception.ElastiCacheIntegrationsAuthError;
import software.amazon.elasticache.integrations.exception.ElastiCacheIntegrationsConnectionError;

class ElastiCacheIntegrationsSessionPoolTest {

    @Test
    void requestsReachEverySessionWhenLoadIsEqual() {
        List<FakeSession> sessions = sessions(4);
        ElastiCacheIntegrationsSessionPool pool = new ElastiCacheIntegrationsSessionPool(sessions);
        pool.open();

        Set<ElastiCacheIntegrationsSession> picked = new HashSet<>();
        for (int i = 0; i < 400; i++) {
            picked.add(pool.next());
        }

        assertEquals(new HashSet<>(sessions), picked);
    }

    @Test
    void theSessionWithFewerRequestsInFlightWins() {
        List<FakeSession> sessions = sessions(3);
        sessions.get(0).inFlight = 5;

        assertSame(sessions.get(1), comparing(sessions, 0, 1).next());
        assertSame(sessions.get(1), comparing(sessions, 1, 0).next());
    }

    @Test
    void aHealthySessionBeatsAnIdleSessionThatIsDown() {
        List<FakeSession> sessions = sessions(3);
        sessions.get(0).healthy = false;
        sessions.get(1).inFlight = 9;

        assertSame(sessions.get(1), comparing(sessions, 0, 1).next());
    }

    @Test
    void aSessionThatIsDownIsNeverPickedWhileAnotherIsHealthy() {
        List<FakeSession> sessions = sessions(3);
        sessions.get(1).healthy = false;
        ElastiCacheIntegrationsSessionPool pool = new ElastiCacheIntegrationsSessionPool(sessions);
        pool.open();

        for (int i = 0; i < 300; i++) {
            assertTrue(pool.next() != sessions.get(1));
        }
    }

    @Test
    void healthySessionsShareRequestsEvenlyWhenOneIsDown() {
        List<FakeSession> sessions = sessions(3);
        sessions.get(1).healthy = false;
        ElastiCacheIntegrationsSessionPool pool = new ElastiCacheIntegrationsSessionPool(sessions);
        pool.open();

        int first = 0;
        for (int i = 0; i < 1000; i++) {
            if (pool.next() == sessions.get(0)) {
                first++;
            }
        }

        assertTrue(first > 400 && first < 600, "picks of the first session: " + first);
    }

    @Test
    void whenBothComparedSessionsAreDownAHealthyOneIsPicked() {
        List<FakeSession> sessions = sessions(3);
        sessions.get(0).healthy = false;
        sessions.get(1).healthy = false;

        assertSame(sessions.get(2), comparing(sessions, 0, 1).next());
    }

    @Test
    void whenBothComparedSessionsAreFullOneWithCapacityIsPicked() {
        List<FakeSession> sessions = sessions(3);
        for (FakeSession session : sessions.subList(0, 2)) {
            session.inFlight = 100;
            session.saturated = true;
        }
        sessions.get(2).inFlight = 3;

        assertSame(sessions.get(2), comparing(sessions, 0, 1).next());
    }

    @Test
    void whenNoSessionIsHealthyRequestsStillReachEverySession() {
        // The session then applies its own reconnect wait and fallback window, as with one connection.
        List<FakeSession> sessions = sessions(3);
        for (FakeSession session : sessions) {
            session.healthy = false;
        }
        ElastiCacheIntegrationsSessionPool pool = new ElastiCacheIntegrationsSessionPool(sessions);
        pool.open();

        Set<ElastiCacheIntegrationsSession> picked = new HashSet<>();
        for (int i = 0; i < 300; i++) {
            picked.add(pool.next());
        }

        assertEquals(new HashSet<>(sessions), picked);
    }

    @Test
    void aPoolOfOneReturnsItsSessionWithoutDrawingARandomNumber() {
        List<FakeSession> sessions = sessions(1);
        ElastiCacheIntegrationsSessionPool pool =
                new ElastiCacheIntegrationsSessionPool(
                        sessions,
                        Thread::new,
                        bound -> {
                            throw new AssertionError("a pool of one needs no random choice");
                        });
        pool.open();

        assertSame(sessions.get(0), pool.next());
    }

    @Test
    void openOpensEverySessionConcurrently() {
        // Each open waits for all of them, so opening one at a time would time out.
        CyclicBarrier allOpening = new CyclicBarrier(3);
        List<FakeSession> sessions = sessions(3);
        for (FakeSession session : sessions) {
            session.onOpen = () -> allOpening.await(5, TimeUnit.SECONDS);
        }
        ElastiCacheIntegrationsSessionPool pool = new ElastiCacheIntegrationsSessionPool(sessions);

        pool.open();

        assertTrue(pool.isOpen());
        for (FakeSession session : sessions) {
            assertTrue(session.isOpen());
        }
    }

    @Test
    void failedOpenClosesEverySessionAndRethrowsTheFailure() {
        ElastiCacheIntegrationsAuthError rejected = new ElastiCacheIntegrationsAuthError("rejected");
        List<FakeSession> sessions = sessions(3);
        sessions.get(2).onOpen =
                () -> {
                    throw rejected;
                };
        ElastiCacheIntegrationsSessionPool pool = new ElastiCacheIntegrationsSessionPool(sessions);

        ElastiCacheIntegrationsAuthError thrown =
                assertThrows(ElastiCacheIntegrationsAuthError.class, pool::open);

        assertSame(rejected, thrown);
        for (FakeSession session : sessions) {
            assertTrue(session.closeCount.get() > 0);
        }
        assertFalse(pool.isOpen());
    }

    @Test
    void failedOpenWithAnErrorClosesEverySessionAndRethrowsTheError() {
        // An Error, such as running out of native threads, must not leave a session unopened.
        AssertionError broken = new AssertionError("opener broke");
        List<FakeSession> sessions = sessions(3);
        sessions.get(1).onOpen =
                () -> {
                    throw broken;
                };
        ElastiCacheIntegrationsSessionPool pool = new ElastiCacheIntegrationsSessionPool(sessions);

        AssertionError thrown = assertThrows(AssertionError.class, pool::open);

        assertSame(broken, thrown);
        for (FakeSession session : sessions) {
            assertTrue(session.closeCount.get() > 0);
        }
        assertFalse(pool.isOpen());
    }

    @Test
    void failureToStartAnOpenerClosesEverySessionAndRethrowsTheFailure() {
        // Starting the third opener fails, as when the process is out of native threads. The two
        // sessions whose openers started must not stay open.
        OutOfMemoryError noThreads = new OutOfMemoryError("unable to create native thread");
        AtomicInteger started = new AtomicInteger();
        ThreadFactory failsOnThird =
                runnable -> {
                    if (started.incrementAndGet() == 3) {
                        throw noThreads;
                    }
                    return new Thread(runnable);
                };
        List<FakeSession> sessions = sessions(3);
        ElastiCacheIntegrationsSessionPool pool =
                new ElastiCacheIntegrationsSessionPool(sessions, failsOnThird);

        OutOfMemoryError thrown = assertThrows(OutOfMemoryError.class, pool::open);

        assertSame(noThreads, thrown);
        for (FakeSession session : sessions) {
            assertTrue(session.closeCount.get() > 0);
        }
        assertFalse(pool.isOpen());
    }

    @Test
    void interruptWhileOpeningClosesEverySessionAndKeepsTheInterrupt() {
        // The caller is interrupted while it waits for the openers, and one opener is still busy.
        CountDownLatch release = new CountDownLatch(1);
        List<FakeSession> sessions = sessions(3);
        sessions.get(2).onOpen = () -> release.await(5, TimeUnit.SECONDS);
        ElastiCacheIntegrationsSessionPool pool = new ElastiCacheIntegrationsSessionPool(sessions);

        Thread.currentThread().interrupt();
        try {
            assertThrows(ElastiCacheIntegrationsConnectionError.class, pool::open);
            assertTrue(Thread.currentThread().isInterrupted());
        } finally {
            Thread.interrupted();
            release.countDown();
        }

        for (FakeSession session : sessions) {
            assertTrue(session.closeCount.get() > 0);
        }
    }

    @Test
    void closeClosesEverySessionAndIsIdempotent() {
        List<FakeSession> sessions = sessions(3);
        ElastiCacheIntegrationsSessionPool pool = new ElastiCacheIntegrationsSessionPool(sessions);
        pool.open();

        pool.close();
        pool.close();

        assertFalse(pool.isOpen());
        for (FakeSession session : sessions) {
            assertFalse(session.isOpen());
            assertTrue(session.closeCount.get() > 0);
        }
    }

    @Test
    void failedOpenRethrowsTheOpenFailureWhenClosingAlsoFails() {
        ElastiCacheIntegrationsAuthError rejected = new ElastiCacheIntegrationsAuthError("rejected");
        IllegalStateException closeFailure = new IllegalStateException("close failed");
        List<FakeSession> sessions = sessions(3);
        sessions.get(0).closeFailure = closeFailure;
        sessions.get(2).onOpen =
                () -> {
                    throw rejected;
                };
        ElastiCacheIntegrationsSessionPool pool = new ElastiCacheIntegrationsSessionPool(sessions);

        Throwable thrown = assertThrows(Throwable.class, pool::open);

        assertSame(rejected, thrown);
        assertSame(closeFailure, thrown.getSuppressed()[0]);
        for (FakeSession session : sessions) {
            assertTrue(session.closeCount.get() > 0);
        }
    }

    @Test
    void closeClosesTheOtherSessionsWhenOneFailsThenThrowsTheFirstFailure() {
        IllegalStateException first = new IllegalStateException("first close failed");
        IllegalStateException second = new IllegalStateException("second close failed");
        List<FakeSession> sessions = sessions(4);
        sessions.get(0).closeFailure = first;
        sessions.get(2).closeFailure = second;
        ElastiCacheIntegrationsSessionPool pool = new ElastiCacheIntegrationsSessionPool(sessions);
        pool.open();

        IllegalStateException thrown = assertThrows(IllegalStateException.class, pool::close);

        assertSame(first, thrown);
        assertSame(second, thrown.getSuppressed()[0]);
        for (FakeSession session : sessions) {
            assertTrue(session.closeCount.get() > 0);
        }
    }

    @Test
    void poolStaysOpenWhileAnySessionIsOpen() {
        List<FakeSession> sessions = sessions(2);
        ElastiCacheIntegrationsSessionPool pool = new ElastiCacheIntegrationsSessionPool(sessions);
        pool.open();

        sessions.get(0).open = false;

        assertTrue(pool.isOpen());
    }

    @Test
    void poolRejectsAnEmptySessionList() {
        assertThrows(
                IllegalArgumentException.class,
                () -> new ElastiCacheIntegrationsSessionPool(new ArrayList<>()));
    }

    /** A pool whose next pick compares the sessions at these two positions. */
    private static ElastiCacheIntegrationsSessionPool comparing(
            List<FakeSession> sessions, int first, int second) {
        int[] draws = {first, second < first ? second : second - 1};
        AtomicInteger drawn = new AtomicInteger();
        ElastiCacheIntegrationsSessionPool pool =
                new ElastiCacheIntegrationsSessionPool(
                        sessions, Thread::new, bound -> draws[drawn.getAndIncrement()]);
        pool.open();
        return pool;
    }

    private static List<FakeSession> sessions(int count) {
        FakeSession[] sessions = new FakeSession[count];
        for (int i = 0; i < count; i++) {
            sessions[i] = new FakeSession();
        }
        return Arrays.asList(sessions);
    }

    private interface OpenAction {
        void run() throws Exception;
    }

    private static final class FakeSession extends ElastiCacheIntegrationsSession {
        private volatile boolean open;
        private volatile boolean healthy = true;
        private volatile int inFlight;
        private volatile boolean saturated;
        private volatile OpenAction onOpen = () -> {};
        private final AtomicInteger closeCount = new AtomicInteger();
        private volatile RuntimeException closeFailure;

        private FakeSession() {
            super(
                    () -> new ElastiCacheIntegrationsConnector("unused", 1, null),
                    () -> new AuthCredentials("user", "token"),
                    null,
                    ReconnectPolicy.defaults());
        }

        @Override
        public void open() {
            try {
                onOpen.run();
            } catch (RuntimeException e) {
                throw e;
            } catch (Exception e) {
                throw new IllegalStateException(e);
            }
            open = true;
        }

        @Override
        public void close() {
            closeCount.incrementAndGet();
            open = false;
            if (closeFailure != null) {
                throw closeFailure;
            }
        }

        @Override
        public boolean isOpen() {
            return open;
        }

        @Override
        boolean isConnectionHealthy() {
            return open && healthy;
        }

        @Override
        int inFlight() {
            return inFlight;
        }

        @Override
        boolean isSaturated() {
            return saturated;
        }
    }
}
