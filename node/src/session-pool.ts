// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

/**
 * ElastiCacheIntegrationsSessionPool spreads requests across several sessions.
 *
 * Each session has its own connection, reconnect loop, config refresh and re-AUTH. A pool does not
 * help in Node.js, because one event loop thread runs every connection.
 * It lowers throughput and does not shorten the wait behind a large reply. A request takes the less
 * busy of two sessions picked at random.
 */
import type { ElastiCacheIntegrationsSession } from "./session.js";

/** The session to send to: healthy over down, then fewer requests in flight, then `a`. */
function lessLoaded(
  a: ElastiCacheIntegrationsSession,
  b: ElastiCacheIntegrationsSession,
): ElastiCacheIntegrationsSession {
  if (a.isConnectionHealthy !== b.isConnectionHealthy) {
    return a.isConnectionHealthy ? a : b;
  }
  return b.inFlight < a.inFlight ? b : a;
}

/** Sessions that requests are spread across, with one owner for what they share. */
export class ElastiCacheIntegrationsSessionPool {
  private readonly sessions: readonly ElastiCacheIntegrationsSession[];
  private closeCallbackRun = false;

  /**
   * @param sessions At least one session. They need not be open yet.
   * @param closeCallback Cleanup for what the sessions share, run once after every session has
   *   been destroyed.
   */
  constructor(
    sessions: readonly ElastiCacheIntegrationsSession[],
    private readonly closeCallback?: () => void,
  ) {
    if (sessions.length === 0) {
      throw new Error("a session pool needs at least one session");
    }
    this.sessions = [...sessions];
  }

  /**
   * Open every session at once, so startup takes one connection timeout, not one per session.
   *
   * If any session fails to open, every session is destroyed and the failure is thrown unchanged,
   * the first by position when several fail.
   */
  async open(): Promise<void> {
    const results = await Promise.allSettled(this.sessions.map((session) => session.open()));
    const failed = results.find((result) => result.status === "rejected");
    if (failed === undefined) return;
    try {
      this.destroy();
    } catch {
      // Preserve the open failure.
    }
    throw failed.reason;
  }

  /**
   * Pick the session for one request: the less busy of two picked at random.
   *
   * A session with a healthy connection beats one without, then the one with fewer requests in
   * flight wins. This takes constant time whatever the pool size. When the winner is down or has
   * no free capacity, look at every session and take the best one. When none is healthy, keep the
   * winner, so requests spread across sessions and each applies its own reconnect wait and
   * fallback window.
   */
  next(): ElastiCacheIntegrationsSession {
    const size = this.sessions.length;
    if (size === 1) return this.sessions[0]!;
    const first = Math.floor(Math.random() * size);
    let second = Math.floor(Math.random() * (size - 1));
    if (second >= first) second += 1;
    const winner = lessLoaded(this.sessions[first]!, this.sessions[second]!);
    if (winner.isConnectionHealthy && !winner.isSaturated) return winner;
    const best = this.sessions.reduce(lessLoaded);
    return best.isConnectionHealthy ? best : winner;
  }

  /** Whether any session is still open. */
  get isOpen(): boolean {
    return this.sessions.some((session) => session.isOpen);
  }

  /**
   * Destroy every session, then run the close callback once. Idempotent.
   *
   * A session that fails to be destroyed does not stop the others. The first failure is thrown
   * after all have been tried.
   */
  destroy(): void {
    const failures: unknown[] = [];
    for (const session of this.sessions) {
      try {
        session.destroy();
      } catch (error) {
        failures.push(error);
      }
    }
    if (!this.closeCallbackRun) {
      this.closeCallbackRun = true;
      try {
        this.closeCallback?.();
      } catch (error) {
        failures.push(error);
      }
    }
    if (failures.length > 0) throw failures[0];
  }
}
