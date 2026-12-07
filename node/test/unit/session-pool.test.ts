// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

import { describe, expect, it, vi } from "vitest";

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
    open: vi.fn(async () => undefined),
    destroy: vi.fn(),
    ...overrides,
  } as unknown as FakeSession;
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
  it("rejects an empty session list", () => {
    expect(() => new ElastiCacheIntegrationsSessionPool([])).toThrow(/at least one session/);
  });

  it("spreads requests across every session", () => {
    const sessions = [fakeSession(), fakeSession(), fakeSession()];
    const pool = new ElastiCacheIntegrationsSessionPool(sessions);

    const picked = Array.from({ length: 6 }, () => pool.next());

    expect(picked).toEqual([...sessions, ...sessions]);
  });

  it("skips an unhealthy session while another is healthy", () => {
    const sessions = [fakeSession({ isConnectionHealthy: false }), fakeSession()];
    const pool = new ElastiCacheIntegrationsSessionPool(sessions);

    expect(Array.from({ length: 4 }, () => pool.next())).toEqual([
      sessions[1],
      sessions[1],
      sessions[1],
      sessions[1],
    ]);
  });

  it("alternates between healthy sessions when one is down", () => {
    const sessions = [fakeSession(), fakeSession({ isConnectionHealthy: false }), fakeSession()];
    const pool = new ElastiCacheIntegrationsSessionPool(sessions);

    expect(Array.from({ length: 4 }, () => pool.next())).toEqual([
      sessions[0],
      sessions[2],
      sessions[0],
      sessions[2],
    ]);
  });

  it("still routes requests when no session is healthy", () => {
    const sessions = [
      fakeSession({ isConnectionHealthy: false }),
      fakeSession({ isConnectionHealthy: false }),
    ];
    const pool = new ElastiCacheIntegrationsSessionPool(sessions);

    expect(Array.from({ length: 4 }, () => pool.next())).toEqual([
      sessions[0],
      sessions[1],
      sessions[0],
      sessions[1],
    ]);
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
