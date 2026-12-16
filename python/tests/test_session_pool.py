# Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
# SPDX-License-Identifier: Apache-2.0

"""Tests for aws_elasticache_integration_client.session_pool.

The pool is exercised with fake sessions so routing, concurrent open and close are checked without
a network. The last tests use real sessions over mock connectors to check that one session's
failure leaves the others alone.
"""

import threading
from collections import Counter

import pytest

from aws_elasticache_integration_client import session_pool
from aws_elasticache_integration_client.exceptions import (
    ElastiCacheIntegrationsAuthError,
)
from aws_elasticache_integration_client.models import (
    ElastiCacheIntegrationsRequest,
    RequestMetadata,
)
from aws_elasticache_integration_client.resp import RespError
from aws_elasticache_integration_client.session import ElastiCacheIntegrationsSession
from aws_elasticache_integration_client.session_pool import ElastiCacheIntegrationsSessionPool
from tests.mock import mock_connector


class FakeSession:
    """Stands in for a session: records closes and lets a test flip its health."""

    def __init__(self) -> None:
        self.is_open = True
        self.is_connection_healthy = True
        self.in_flight = 0
        self.is_saturated = False
        self.close_count = 0

    def close(self) -> None:
        self.close_count += 1
        self.is_open = False


def _factories(sessions, on_open=None):
    def factory(session):
        def build():
            if on_open:
                on_open(session)
            return session

        return build

    return [factory(session) for session in sessions]


def _sessions(count):
    return [FakeSession() for _ in range(count)]


def _compare(monkeypatch, first, second):
    """Make the next ``pool.next()`` compare the sessions at these two positions."""
    draws = iter([first, second if second < first else second - 1])
    monkeypatch.setattr(session_pool.random, "randrange", lambda _size: next(draws))


def test_requests_reach_every_session_when_load_is_equal():
    sessions = _sessions(4)
    pool = ElastiCacheIntegrationsSessionPool(sessions)

    assert {id(pool.next()) for _ in range(400)} == {id(session) for session in sessions}


def test_the_session_with_fewer_requests_in_flight_wins(monkeypatch):
    sessions = _sessions(3)
    sessions[0].in_flight = 5
    pool = ElastiCacheIntegrationsSessionPool(sessions)

    _compare(monkeypatch, 0, 1)
    assert pool.next() is sessions[1]
    _compare(monkeypatch, 1, 0)
    assert pool.next() is sessions[1]


def test_a_healthy_session_beats_an_idle_session_that_is_down(monkeypatch):
    sessions = _sessions(3)
    sessions[0].is_connection_healthy = False
    sessions[1].in_flight = 9
    pool = ElastiCacheIntegrationsSessionPool(sessions)

    _compare(monkeypatch, 0, 1)

    assert pool.next() is sessions[1]


def test_a_session_that_is_down_is_never_picked_while_another_is_healthy():
    sessions = _sessions(3)
    sessions[1].is_connection_healthy = False
    pool = ElastiCacheIntegrationsSessionPool(sessions)

    assert all(pool.next() is not sessions[1] for _ in range(300))


def test_healthy_sessions_share_requests_evenly_when_one_is_down():
    sessions = _sessions(3)
    sessions[1].is_connection_healthy = False
    pool = ElastiCacheIntegrationsSessionPool(sessions)

    picks = Counter(id(pool.next()) for _ in range(1000))

    assert 400 < picks[id(sessions[0])] < 600
    assert 400 < picks[id(sessions[2])] < 600


def test_when_both_compared_sessions_are_down_a_healthy_one_is_picked(monkeypatch):
    sessions = _sessions(3)
    sessions[0].is_connection_healthy = False
    sessions[1].is_connection_healthy = False
    pool = ElastiCacheIntegrationsSessionPool(sessions)

    _compare(monkeypatch, 0, 1)

    assert pool.next() is sessions[2]


def test_when_both_compared_sessions_are_full_one_with_capacity_is_picked(monkeypatch):
    sessions = _sessions(3)
    for session in sessions[:2]:
        session.in_flight = 100
        session.is_saturated = True
    sessions[2].in_flight = 3
    pool = ElastiCacheIntegrationsSessionPool(sessions)

    _compare(monkeypatch, 0, 1)

    assert pool.next() is sessions[2]


def test_when_no_session_is_healthy_requests_still_reach_a_session():
    sessions = _sessions(3)
    for session in sessions:
        session.is_connection_healthy = False
    pool = ElastiCacheIntegrationsSessionPool(sessions)

    assert {id(pool.next()) for _ in range(300)} == {id(session) for session in sessions}


def test_a_pool_of_one_returns_its_session_without_drawing_a_random_number(monkeypatch):
    def fail(_size):
        raise AssertionError("a pool of one needs no random choice")

    monkeypatch.setattr(session_pool.random, "randrange", fail)
    session = FakeSession()

    assert ElastiCacheIntegrationsSessionPool([session]).next() is session


def test_next_is_safe_from_many_threads():
    sessions = _sessions(4)
    pool = ElastiCacheIntegrationsSessionPool(sessions)
    picks: list[object] = []
    lock = threading.Lock()

    def pick_many():
        mine = [pool.next() for _ in range(1000)]
        with lock:
            picks.extend(mine)

    threads = [threading.Thread(target=pick_many) for _ in range(8)]
    for thread in threads:
        thread.start()
    for thread in threads:
        thread.join()

    assert len(picks) == 8000
    assert all(pick in sessions for pick in picks)


def test_open_opens_every_session_at_the_same_time():
    # Each factory waits for all of them, so opening one at a time would time out.
    all_opening = threading.Barrier(3, timeout=5)
    sessions = _sessions(3)

    ElastiCacheIntegrationsSessionPool.open(
        _factories(sessions, on_open=lambda _: all_opening.wait())
    )

    assert all(session.is_open for session in sessions)


def test_open_with_one_session_builds_it_on_the_callers_thread():
    built_on: list[threading.Thread] = []
    session = FakeSession()

    ElastiCacheIntegrationsSessionPool.open(
        _factories([session], on_open=lambda _: built_on.append(threading.current_thread()))
    )

    assert built_on == [threading.current_thread()]


def test_failed_open_closes_every_session_and_raises_the_failure_unchanged():
    rejected = ElastiCacheIntegrationsAuthError("rejected")
    sessions = _sessions(3)
    factories = _factories(sessions[:2])

    def failing():
        raise rejected

    with pytest.raises(ElastiCacheIntegrationsAuthError) as raised:
        ElastiCacheIntegrationsSessionPool.open([*factories, failing])

    assert raised.value is rejected
    assert all(session.close_count > 0 for session in sessions[:2])


def test_failure_to_start_an_opener_closes_every_session_and_raises_the_failure(monkeypatch):
    # Starting the third opener fails, as when the process is out of threads. The two sessions
    # whose openers started must not stay open.
    no_threads = RuntimeError("can't start new thread")
    started = 0
    real_start = threading.Thread.start

    def start(thread):
        nonlocal started
        started += 1
        if started == 3:
            raise no_threads
        real_start(thread)

    monkeypatch.setattr(threading.Thread, "start", start)
    sessions = _sessions(3)

    with pytest.raises(RuntimeError) as raised:
        ElastiCacheIntegrationsSessionPool.open(_factories(sessions))

    assert raised.value is no_threads
    assert all(session.close_count > 0 for session in sessions[:2])


def test_interrupt_while_opening_closes_every_session_including_ones_that_finish_later(
    monkeypatch,
):
    # Ctrl-C arrives while the pool waits for its openers. The sessions already open must close,
    # and so must the one still opening when the pool gives up.
    release = threading.Event()
    sessions = _sessions(3)
    real_join = threading.Thread.join
    interrupt = KeyboardInterrupt()

    def hold_last(session):
        if session is sessions[2]:
            release.wait(5)

    def interrupted_join(thread, timeout=None):
        raise interrupt

    with monkeypatch.context() as patched:
        patched.setattr(threading.Thread, "join", interrupted_join)
        with pytest.raises(KeyboardInterrupt) as raised:
            ElastiCacheIntegrationsSessionPool.open(_factories(sessions, on_open=hold_last))
    release.set()
    for thread in threading.enumerate():
        if thread.name == "aws-elasticache-integration-client-open":
            real_join(thread, 5)

    assert raised.value is interrupt
    assert all(session.close_count > 0 for session in sessions)


def test_close_closes_every_session_and_is_idempotent():
    sessions = _sessions(3)
    pool = ElastiCacheIntegrationsSessionPool(sessions)

    pool.close()
    pool.close()

    assert all(not session.is_open and session.close_count > 0 for session in sessions)


def test_close_callback_runs_once_after_every_session_has_closed():
    sessions = _sessions(3)
    seen: list[list[bool]] = []
    pool = ElastiCacheIntegrationsSessionPool(
        sessions, close_callback=lambda: seen.append([s.is_open for s in sessions])
    )

    pool.close()
    pool.close()

    assert seen == [[False, False, False]]


def test_pool_rejects_an_empty_session_list():
    with pytest.raises(ValueError):
        ElastiCacheIntegrationsSessionPool([])


def test_a_request_that_falls_back_on_one_session_leaves_the_others_untouched():
    """AUTH_ERROR drops that session's connection and falls back. The other keeps its own."""
    failing, healthy = mock_connector(), mock_connector()
    default_execute = failing.execute.side_effect

    def reject_requests(command, *args, timeout_ms=None):
        if command == "aws.request":
            return RespError("AUTH_ERROR", "missing credentials")
        return default_execute(command, *args, timeout_ms=timeout_ms)

    failing.execute.side_effect = reject_requests
    opened: list[ElastiCacheIntegrationsSession] = []

    def open_session(connector):
        def factory():
            session = ElastiCacheIntegrationsSession(lambda: connector)
            opened.append(session)
            return session

        return factory

    pool = ElastiCacheIntegrationsSessionPool.open([open_session(failing), open_session(healthy)])
    try:
        request = ElastiCacheIntegrationsRequest(
            method="POST",
            url="https://dynamodb.us-east-1.amazonaws.com/",
            metadata=RequestMetadata(service="dynamodb", operation="GetItem"),
        )
        # Opened on parallel threads, so the order they finished in is not the order of the list.
        first = next(s for s in opened if s._connection_manager.connector is failing)
        second = next(s for s in opened if s._connection_manager.connector is healthy)

        assert first.request(request) is None
        assert second.request(request).status_code == 200

        healthy.close.assert_not_called()
        assert second.is_connection_healthy
        assert second.is_open
    finally:
        pool.close()
