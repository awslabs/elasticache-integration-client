# Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
# SPDX-License-Identifier: Apache-2.0

"""ElastiCacheIntegrationsSessionPool spreads requests across several sessions.

Each session has its own connection, reconnect loop, config refresh and re-AUTH. A pool does not
raise throughput in Python, because one core runs the client. A small request can go on a
connection other than the one reading a large reply. A request takes the less busy of two sessions
picked at random.
"""

from __future__ import annotations

import random
import threading
from collections.abc import Callable, Sequence

from aws_elasticache_integration_client.session import ElastiCacheIntegrationsSession


def _close_quietly(session: ElastiCacheIntegrationsSession) -> None:
    """Close a session that is being discarded, without letting its failure hide the real one."""
    try:
        session.close()
    except Exception:
        pass


def _load(session: ElastiCacheIntegrationsSession) -> tuple[bool, int]:
    """Sort key that puts the best session to send to first: healthy, then fewest requests in flight."""
    return (not session.is_connection_healthy, session.in_flight)


class ElastiCacheIntegrationsSessionPool:
    """Sessions that requests are spread across, with one owner for what they share."""

    def __init__(
        self,
        sessions: Sequence[ElastiCacheIntegrationsSession],
        close_callback: Callable[[], None] | None = None,
    ) -> None:
        """Create a pool over sessions that are already open.

        Args:
            sessions: At least one session.
            close_callback: Cleanup for what the sessions share, run once after every session has
                closed.

        Raises:
            ValueError: ``sessions`` is empty.
        """
        if not sessions:
            raise ValueError("a session pool needs at least one session")
        self._sessions = tuple(sessions)
        self._close_callback = close_callback
        self._close_lock = threading.Lock()
        self._closed = False

    @classmethod
    def open(
        cls,
        session_factories: Sequence[Callable[[], ElastiCacheIntegrationsSession]],
        close_callback: Callable[[], None] | None = None,
    ) -> ElastiCacheIntegrationsSessionPool:
        """Build every session at once, so startup takes one connection timeout, not one per session.

        A session connects while it is built. One factory runs on the caller's thread, as it did
        before pooling. If any factory raises, or a thread to build one cannot start, the sessions
        that were built are closed and that failure is raised unchanged, the first by position when
        several factories fail. If the caller is interrupted while waiting, such as by Ctrl-C, the
        sessions built so far are closed, and so is each session that finishes building afterward.
        """
        if len(session_factories) == 1:
            return cls([session_factories[0]()], close_callback)

        opened_sessions: list[ElastiCacheIntegrationsSession | None] = [None] * len(
            session_factories
        )
        open_failures: list[BaseException | None] = [None] * len(session_factories)
        abandoned = False
        state_lock = threading.Lock()

        def open_session(index: int) -> None:
            try:
                session = session_factories[index]()
            except BaseException as exc:
                open_failures[index] = exc
                return
            with state_lock:
                keep = not abandoned
                if keep:
                    opened_sessions[index] = session
            if not keep:
                _close_quietly(session)

        threads = [
            threading.Thread(
                target=open_session,
                args=(index,),
                name="aws-elasticache-integration-client-open",
                daemon=True,
            )
            for index in range(len(session_factories))
        ]
        # Starting a thread can fail, such as when the process is out of threads. Then wait for
        # the openers that did start, so the close below also closes their sessions.
        thread_start_failure: BaseException | None = None
        started_threads: list[threading.Thread] = []
        try:
            for thread in threads:
                thread.start()
                started_threads.append(thread)
        except BaseException as exc:
            thread_start_failure = exc
        try:
            for thread in started_threads:
                thread.join()
        except BaseException:
            with state_lock:
                abandoned = True
                sessions_to_close = list(opened_sessions)
            for session in sessions_to_close:
                if session:
                    _close_quietly(session)
            raise

        failure = thread_start_failure or next((exc for exc in open_failures if exc), None)
        if failure:
            for session in opened_sessions:
                if session:
                    _close_quietly(session)
            raise failure
        return cls([session for session in opened_sessions if session], close_callback)

    def next(self) -> ElastiCacheIntegrationsSession:
        """Pick the session for one request: the less busy of two picked at random.

        A session with a healthy connection beats one without, then the one with fewer requests in
        flight wins. This takes constant time whatever the pool size. When the winner is down or
        has no free capacity, look at every session and take the best one. When none is healthy,
        keep the winner, so requests spread across sessions and each applies its own reconnect
        wait and fallback window.
        """
        size = len(self._sessions)
        if size == 1:
            return self._sessions[0]
        first = random.randrange(size)
        second = random.randrange(size - 1)
        if second >= first:
            second += 1
        winner = min(self._sessions[first], self._sessions[second], key=_load)
        if winner.is_connection_healthy and not winner.is_saturated:
            return winner
        best = min(self._sessions, key=_load)
        return best if best.is_connection_healthy else winner

    def close(self) -> None:
        """Close every session, then run the close callback once. Idempotent.

        A session that fails to close does not stop the others. The first failure is raised after
        all have been tried.
        """
        first_failure: Exception | None = None
        for session in self._sessions:
            try:
                session.close()
            except Exception as exc:
                first_failure = first_failure or exc
        with self._close_lock:
            run_callback = not self._closed
            self._closed = True
        if run_callback and self._close_callback:
            try:
                self._close_callback()
            except Exception as exc:
                first_failure = first_failure or exc
        if first_failure is not None:
            raise first_failure
