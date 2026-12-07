// Copyright Amazon.com, Inc. or its affiliates. All Rights Reserved.
// SPDX-License-Identifier: Apache-2.0

/**
 * ElastiCacheIntegrationsSessionPool spreads requests across several sessions.
 *
 * Each session has its own connection, reconnect loop, config refresh and re-AUTH. A pool does not
 * help in Node.js, because one event loop thread runs every connection.
 * It lowers throughput and does not shorten the wait behind a large reply. Requests are assigned
 * in turn, not by load.
 */
import type { ElastiCacheIntegrationsSession } from "./session.js";

/** Sessions that requests are spread across, with one owner for what they share. */
export class ElastiCacheIntegrationsSessionPool {
  private readonly sessions: readonly ElastiCacheIntegrationsSession[];
  private cursor = 0;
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
   * Pick the session for one request: the next in turn whose connection is healthy.
   *
   * When none is healthy, pick the next in turn anyway. That session applies its own reconnect
   * wait and fallback window.
   */
  next(): ElastiCacheIntegrationsSession {
    const size = this.sessions.length;
    const start = this.cursor % size;
    for (let offset = 0; offset < size; offset++) {
      const index = (start + offset) % size;
      const candidate = this.sessions[index]!;
      if (candidate.isConnectionHealthy) {
        // Continue after the session picked, so the one after a down session does not get its
        // turn too.
        this.cursor = (index + 1) % size;
        return candidate;
      }
    }
    this.cursor = (start + 1) % size;
    return this.sessions[start]!;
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
