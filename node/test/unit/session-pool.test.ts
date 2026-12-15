// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

import { afterEach, describe, expect, it, vi } from "vitest";

import { ElastiCacheIntegrationsSessionPool } from "../../src/session-pool.js";
import type { ElastiCacheIntegrationsSession } from "../../src/session.js";

type FakeSession = ElastiCacheIntegrationsSession & {
  open: ReturnType<typeof vi.fn>;
  destroy: ReturnType<typeof vi.fn>;
};

function fakeSession(overrides: Record<string, unknown> = {}): FakeSession {
  return {
    isOpen: true,
    isConnectionHealthy: true,
    inFlight: 0,
    isSaturated: false,
    open: vi.fn(async () => undefined),
    destroy: vi.fn(),
    ...overrides,
  } as unknown as FakeSession;
}

/** Make the next `pool.next()` compare the sessions at these two positions. */
function compare(first: number, second: number, size: number): void {
  vi.spyOn(Math, "random")
    .mockReturnValueOnce((first + 0.5) / size)
    .mockReturnValueOnce(((second < first ? second : second - 1) + 0.5) / (size - 1));
}

function deferred<T = void>() {
  let resolve!: (value: T) => void;
  let reject!: (reason: unknown) => void;
  const promise = new Promise<T>((res, rej) => {
    resolve = res;
    reject = rej;
  });
  return { promise, resolve, reject };
}

describe("ElastiCacheIntegrationsSessionPool", () => {
  afterEach(() => {
    vi.restoreAllMocks();
  });

  it("rejects an empty session list", () => {
    expect(() => new ElastiCacheIntegrationsSessionPool([])).toThrow(/at least one session/);
  });

  it("reaches every session when load is equal", () => {
    const sessions = [fakeSession(), fakeSession(), fakeSession(), fakeSession()];
    const pool = new ElastiCacheIntegrationsSessionPool(sessions);

    const picked = new Set(Array.from({ length: 400 }, () => pool.next()));

    expect(picked).toEqual(new Set(sessions));
  });

  it("picks the session with fewer requests in flight", () => {
    const sessions = [fakeSession({ inFlight: 5 }), fakeSession(), fakeSession()];
    const pool = new ElastiCacheIntegrationsSessionPool(sessions);

    compare(0, 1, sessions.length);
    expect(pool.next()).toBe(sessions[1]);
    compare(1, 0, sessions.length);
    expect(pool.next()).toBe(sessions[1]);
  });

  it("prefers a healthy session to an idle one that is down", () => {
    const sessions = [
      fakeSession({ isConnectionHealthy: false }),
      fakeSession({ inFlight: 9 }),
      fakeSession(),
    ];
    const pool = new ElastiCacheIntegrationsSessionPool(sessions);

    compare(0, 1, sessions.length);

    expect(pool.next()).toBe(sessions[1]);
  });

  it("never picks a session that is down while another is healthy", () => {
    const sessions = [fakeSession(), fakeSession({ isConnectionHealthy: false }), fakeSession()];
    const pool = new ElastiCacheIntegrationsSessionPool(sessions);

    const picked = Array.from({ length: 300 }, () => pool.next());

    expect(picked).not.toContain(sessions[1]);
  });

  it("shares requests evenly between healthy sessions when one is down", () => {
    const sessions = [fakeSession(), fakeSession({ isConnectionHealthy: false }), fakeSession()];
    const pool = new ElastiCacheIntegrationsSessionPool(sessions);

    const first = Array.from({ length: 1000 }, () => pool.next()).filter(
      (session) => session === sessions[0],
    ).length;

    expect(first).toBeGreaterThan(400);
    expect(first).toBeLessThan(600);
  });

  it("picks a healthy session when both compared sessions are down", () => {
    const sessions = [
      fakeSession({ isConnectionHealthy: false }),
      fakeSession({ isConnectionHealthy: false }),
      fakeSession(),
    ];
    const pool = new ElastiCacheIntegrationsSessionPool(sessions);

    compare(0, 1, sessions.length);

    expect(pool.next()).toBe(sessions[2]);
  });

  it("picks a session with capacity when both compared sessions are full", () => {
    const sessions = [
      fakeSession({ inFlight: 100, isSaturated: true }),
      fakeSession({ inFlight: 100, isSaturated: true }),
      fakeSession({ inFlight: 3 }),
    ];
    const pool = new ElastiCacheIntegrationsSessionPool(sessions);

    compare(0, 1, sessions.length);

    expect(pool.next()).toBe(sessions[2]);
  });

  it("still routes requests to every session when none is healthy", () => {
    const sessions = [
      fakeSession({ isConnectionHealthy: false }),
      fakeSession({ isConnectionHealthy: false }),
      fakeSession({ isConnectionHealthy: false }),
    ];
    const pool = new ElastiCacheIntegrationsSessionPool(sessions);

    const picked = new Set(Array.from({ length: 300 }, () => pool.next()));

    expect(picked).toEqual(new Set(sessions));
  });

  it("returns the only session of a pool of one without a random choice", () => {
    const random = vi.spyOn(Math, "random");
    const session = fakeSession();

    expect(new ElastiCacheIntegrationsSessionPool([session]).next()).toBe(session);
    expect(random).not.toHaveBeenCalled();
  });

  it("opens every session at the same time", async () => {
    const gates = [deferred(), deferred(), deferred()];
    const sessions = gates.map((gate) => fakeSession({ open: vi.fn(() => gate.promise) }));
    const opening = new ElastiCacheIntegrationsSessionPool(sessions).open();

    for (const session of sessions) expect(session.open).toHaveBeenCalledOnce();

    for (const gate of gates) gate.resolve();
    await opening;
  });

  it("closes every session and rethrows the first failure by position when an open fails", async () => {
    const first = new Error("first");
    const second = new Error("second");
    const late = deferred();
    const sessions = [
      fakeSession({ open: vi.fn(() => late.promise) }),
      fakeSession({ open: vi.fn(async () => undefined) }),
      fakeSession({ open: vi.fn(async () => Promise.reject(second)) }),
    ];
    const closeCallback = vi.fn();
    const opening = new ElastiCacheIntegrationsSessionPool(sessions, closeCallback).open();
    const outcome = opening.then(
      () => undefined,
      (error: unknown) => error,
    );

    late.reject(first);

    expect(await outcome).toBe(first);
    for (const session of sessions) expect(session.destroy).toHaveBeenCalledOnce();
    expect(closeCallback).toHaveBeenCalledOnce();
  });

  it("destroys every session, then runs the close callback, and is idempotent", () => {
    const order: string[] = [];
    const sessions = [0, 1].map((index) =>
      fakeSession({ destroy: vi.fn(() => void order.push(`session ${index}`)) }),
    );
    const pool = new ElastiCacheIntegrationsSessionPool(sessions, () => order.push("callback"));

    pool.destroy();
    pool.destroy();

    expect(order).toEqual(["session 0", "session 1", "callback", "session 0", "session 1"]);
  });

  it("destroys every session and runs the close callback once", () => {
    const failure = new Error("destroy failed");
    const sessions = [
      fakeSession({
        destroy: vi.fn(() => {
          throw failure;
        }),
      }),
      fakeSession(),
    ];
    const closeCallback = vi.fn();
    const pool = new ElastiCacheIntegrationsSessionPool(sessions, closeCallback);

    expect(() => pool.destroy()).toThrow(failure);
    expect(() => pool.destroy()).toThrow(failure);

    expect(sessions[1]!.destroy).toHaveBeenCalledTimes(2);
    expect(closeCallback).toHaveBeenCalledOnce();
  });

  it("stays open while any session is open", () => {
    const sessions = [fakeSession({ isOpen: false }), fakeSession()];
    const pool = new ElastiCacheIntegrationsSessionPool(sessions);

    expect(pool.isOpen).toBe(true);

    Object.assign(sessions[1]!, { isOpen: false });
    expect(pool.isOpen).toBe(false);
  });
});
