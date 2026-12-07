import type { HARRRError } from '../models/harrr-error.js';

/**
 * What a durable call produced, in the form `CompleteDurableCall` sends it: the result as JSON text
 * (`"null"` for a handler that returns nothing), or the error the handler threw.
 */
export type DurableOutcome = { ResultJson: string } | { Error: HARRRError };

/** A durable call the store knows: still running, or completed with an outcome the server has not acknowledged yet. */
export type DurableCallState =
  | { status: 'running'; deadline: number }
  | { status: 'completed'; deadline: number; outcome: DurableOutcome };

/** A completed call whose outcome waits for the server's acknowledgement. */
export interface CompletedDurableCall {
  callId: string;
  deadline: number;
  outcome: DurableOutcome;
}

/**
 * Remembers the durable calls of this client, so a call delivered again after a reconnect runs only
 * once and a result that did not reach the server is reported again.
 *
 * SignalARRR persists nothing: the default, {@link InMemoryDurableCallStore}, forgets everything when
 * the page or process goes away, and a call delivered again after that runs again. An application
 * that has to survive a restart implements this over its own storage (IndexedDB, a file) and gives
 * the connection a fixed `clientInstanceId`. `deadline` is the call's deadline in Unix milliseconds.
 * Completed entries wait for acknowledgement even after the deadline.
 */
export interface DurableCallStore {
  get(callId: string): Promise<DurableCallState | undefined>;
  markRunning(callId: string, deadline: number): Promise<void>;
  markCompleted(callId: string, outcome: DurableOutcome, deadline: number): Promise<void>;
  remove(callId: string): Promise<void>;
  getCompleted(): Promise<CompletedDurableCall[]>;
}

/** The default store: a map that lives as long as the connection object. */
export class InMemoryDurableCallStore implements DurableCallStore {
  private readonly _calls = new Map<string, DurableCallState>();

  public async get(callId: string): Promise<DurableCallState | undefined> {
    return this._calls.get(callId);
  }

  public async markRunning(callId: string, deadline: number): Promise<void> {
    this._calls.set(callId, { status: 'running', deadline });
  }

  public async markCompleted(callId: string, outcome: DurableOutcome, deadline: number): Promise<void> {
    this._calls.set(callId, { status: 'completed', deadline, outcome });
  }

  public async remove(callId: string): Promise<void> {
    this._calls.delete(callId);
  }

  public async getCompleted(): Promise<CompletedDurableCall[]> {
    const completed: CompletedDurableCall[] = [];
    for (const [callId, state] of this._calls) {
      if (state.status === 'completed') {
        completed.push({ callId, deadline: state.deadline, outcome: state.outcome });
      }
    }
    return completed;
  }
}
