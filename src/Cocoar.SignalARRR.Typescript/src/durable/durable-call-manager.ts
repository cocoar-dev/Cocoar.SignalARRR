import { HARRRErrorCodes, type HARRRError } from '../models/harrr-error.js';
import { registerDurableCallContext, type DurableCallContext } from './durable-call-context.js';
import type { CompletedDurableCall, DurableCallStore, DurableOutcome } from './durable-call-store.js';

/** `InvokeDurableRequest`: the server asks this client to run a durable call. */
export interface DurableRequestMessage {
  CallId: string;
  Method: string;
  Arguments?: unknown[];
  /** Unix milliseconds. */
  Deadline: number;
}

/** What the manager needs from the connection. */
export interface DurableCallHost {
  /** Runs the handler; its result or its rejection is the call's outcome. */
  run(request: DurableRequestMessage, context: DurableCallContext): Promise<unknown>;
  /** Invokes `CompleteDurableCall`; resolving is the server's acknowledgement. */
  complete(callId: string, outcome: DurableOutcome): Promise<unknown>;
}

type EndReason = 'cancelled' | 'deadline' | 'closed';

interface Execution {
  readonly callId: string;
  readonly deadline: number;
  readonly controller: AbortController;
  readonly owner: DurableCallManager;
  readonly reporters: Set<DurableCallManager>;
  state: 'reserved' | 'running' | 'saving' | 'completed';
  outcome?: DurableOutcome;
  persisted?: boolean;
  /** Cancelled, past its deadline, or closed: nothing it produces is stored or reported. */
  ended: boolean;
  endReason?: EndReason;
  timer?: ReturnType<typeof setTimeout>;
}

interface StoreCoordination {
  executions: Map<string, Execution>;
  tombstones: Map<string, number>;
}

const coordinators = new WeakMap<DurableCallStore, StoreCoordination>();

/** setTimeout fires at once for longer delays; a later deadline is re-armed in steps. */
const MAX_TIMER_MS = 2_147_483_647;

/**
 * How long past its deadline an acknowledged or cancelled call is still refused. A delivery past the
 * deadline is refused anyway; this covers a client clock that runs behind the server's.
 */
const TOMBSTONE_GRACE_MS = 60_000;

/**
 * The client side of durable calls: runs each call once, keeps its outcome until the server
 * acknowledges it, and reports it again after a reconnect.
 *
 * Every decision that has to hold across an `await` of the store is taken on `_executions` first,
 * synchronously, so a delivery that arrives again while the first is still asking the store finds
 * the call already reserved.
 */
export class DurableCallManager {
  private readonly _executions: Map<string, Execution>;
  private readonly _reporting = new Map<string, Promise<void>>();
  /** Calls the server acknowledged or cancelled, until their deadline (plus grace): a delayed duplicate delivery is ignored. */
  private readonly _tombstones: Map<string, number>;
  private _closed = false;

  constructor(
    private readonly _store: DurableCallStore,
    private readonly _host: DurableCallHost,
    private readonly _now: () => number = () => Date.now(),
  ) {
    let coordination = coordinators.get(_store);
    if (!coordination) {
      coordination = { executions: new Map(), tombstones: new Map() };
      coordinators.set(_store, coordination);
    }
    this._executions = coordination.executions;
    this._tombstones = coordination.tombstones;
  }

  /** Handles `InvokeDurableRequest`. The returned promise settles when the call is handled; nothing waits for it but tests. */
  public async onRequest(message: unknown): Promise<void> {
    const request = parseRequest(message);
    if (!request) {
      console.warn('[SignalARRR] Ignored a malformed InvokeDurableRequest:', message);
      return;
    }
    const { CallId: callId, Deadline: deadline } = request;
    this._purgeTombstones();

    if (this._closed || this._tombstones.has(callId) || deadline <= this._now()) return;

    const existing = this._executions.get(callId);
    if (existing) {
      // Running here already: start nothing. Completed: the server did not get the result.
      if (existing.state === 'completed' && existing.outcome) {
        await this._report(callId, existing.outcome, existing.deadline);
      } else {
        existing.reporters.add(this);
      }
      return;
    }
    if (this._reporting.has(callId)) return;

    const execution: Execution = {
      callId,
      deadline,
      controller: new AbortController(),
      owner: this,
      reporters: new Set([this]),
      state: 'reserved',
      ended: false,
    };
    this._executions.set(callId, execution);
    this._armDeadline(execution);

    let known;
    try {
      known = await this._store.get(callId);
    } catch (err) {
      // Without the store it cannot be told whether the call ran; the server delivers it again on the next reconnect.
      console.error(`[SignalARRR] The durable call store failed to look up '${callId}':`, err);
      this._release(execution);
      return;
    }
    if (execution.ended) return;
    if (known) {
      this._release(execution);
      // Known as running without running here means it ran in an earlier life of a persistent
      // store: at most once, so it is not started again.
      if (known.status === 'completed') {
        await this._report(callId, known.outcome, known.deadline);
      }
      return;
    }

    execution.state = 'running';
    const reserved = await this._storeSafely('mark running', callId, () => this._store.markRunning(callId, deadline));
    if (execution.ended) {
      if (execution.endReason !== 'closed') {
        await this._storeSafely('remove', callId, () => this._store.remove(callId));
      }
      return;
    }
    if (!reserved) {
      this._release(execution);
      return;
    }

    const context: DurableCallContext = { callId, deadline, signal: execution.controller.signal };
    registerDurableCallContext(context);
    let outcome: DurableOutcome;
    try {
      outcome = toResultOutcome(await this._host.run(request, context));
    } catch (err) {
      outcome = { Error: toHARRRError(err) };
    }
    if (execution.ended) return;

    execution.state = 'saving';
    clearTimeout(execution.timer);
    const saved = await this._storeSafely('mark completed', callId, () => this._store.markCompleted(callId, outcome, deadline));
    if (execution.ended) {
      // A cancellation can discard the outcome before the durable store finishes writing it.
      await this._storeSafely('remove', callId, () => this._store.remove(callId));
      return;
    }

    execution.state = 'completed';
    execution.outcome = outcome;
    execution.persisted = saved;
    const reporters = [...execution.reporters].filter(reporter => !reporter._closed);
    execution.reporters.clear();
    if (reporters.length === 0 && saved) {
      this._release(execution);
    }
    await Promise.all(reporters.map(reporter => reporter._report(callId, outcome, deadline)));
  }

  /** Handles `CancelDurableCall`: the handler is aborted and reports nothing. */
  public onCancel(callId: unknown): void {
    if (this._closed || typeof callId !== 'string' || callId.length === 0) return;
    const execution = this._executions.get(callId);
    if (execution) {
      this._tombstone(callId, execution.deadline);
      this._end(execution, 'cancelled');
    } else {
      // A cancellation can arrive before a delayed request or after restoring an outcome.
      this._tombstone(callId, this._now() + 60 * 60 * 1000);
      void this._storeSafely('remove', callId, () => this._store.remove(callId));
    }
  }

  /** Reports every completed outcome the server has not acknowledged. Called after each start and reconnect. */
  public async reconcile(): Promise<void> {
    if (this._closed) return;
    let completed: CompletedDurableCall[];
    try {
      completed = await this._store.getCompleted();
    } catch (err) {
      console.error('[SignalARRR] The durable call store failed to list completed calls:', err);
      completed = [];
    }
    this._purgeTombstones();
    const reports: Promise<unknown>[] = [];
    const seen = new Set<string>();
    for (const call of completed) {
      seen.add(call.callId);
      if (this._executions.get(call.callId)?.state === 'saving') continue;
      if (this._tombstones.has(call.callId)) {
        reports.push(this._storeSafely('remove', call.callId, () => this._store.remove(call.callId)));
      } else {
        reports.push(this._report(call.callId, call.outcome, call.deadline));
      }
    }
    // An outcome the store failed to keep is still known here.
    for (const execution of this._executions.values()) {
      if (execution.state === 'completed' && execution.outcome && !seen.has(execution.callId)) {
        reports.push(this._report(execution.callId, execution.outcome, execution.deadline));
      } else if (execution.state === 'saving') {
        execution.reporters.add(this);
      }
    }
    await Promise.all(reports);
  }

  /** Ends this wrapper while preserving the store's claims and completed outcomes. */
  public close(): void {
    this._closed = true;
    for (const execution of this._executions.values()) {
      execution.reporters.delete(this);
      if (execution.owner !== this) continue;
      if (execution.state === 'reserved' || execution.state === 'running') {
        this._end(execution, 'closed');
      } else if (execution.state === 'completed' && execution.persisted) {
        this._release(execution);
      }
    }
  }

  private async _report(callId: string, outcome: DurableOutcome, deadline: number): Promise<void> {
    if (this._closed || this._tombstones.has(callId)) return;
    const pending = this._reporting.get(callId);
    if (pending) return pending;

    const report = (async () => {
      try {
        await this._host.complete(callId, outcome);
      } catch (err) {
        // Not connected, or the server refused: kept, and reported again after the next reconnect.
        console.debug?.(`[SignalARRR] Reporting durable call '${callId}' failed; it is reported again after reconnecting.`, err);
        return;
      }
      this._tombstone(callId, deadline);
      const execution = this._executions.get(callId);
      if (execution) this._release(execution);
      await this._storeSafely('remove', callId, () => this._store.remove(callId));
    })().finally(() => this._reporting.delete(callId));

    this._reporting.set(callId, report);
    return report;
  }

  private _armDeadline(execution: Execution): void {
    const remaining = execution.deadline - this._now();
    if (remaining <= 0) {
      this._end(execution, 'deadline');
      return;
    }
    execution.timer = setTimeout(() => this._armDeadline(execution), Math.min(remaining, MAX_TIMER_MS));
    // In Node, a pending deadline must not keep the process alive on its own.
    (execution.timer as { unref?: () => void }).unref?.();
  }

  /** Forgets the execution without aborting it. */
  private _release(execution: Execution): void {
    clearTimeout(execution.timer);
    if (this._executions.get(execution.callId) === execution) {
      this._executions.delete(execution.callId);
    }
  }

  private _end(execution: Execution, reason: EndReason): void {
    if (execution.ended) return;
    execution.ended = true;
    execution.endReason = reason;
    this._release(execution);
    execution.controller.abort(abortReason(reason));
    if (reason === 'closed') return;
    void this._storeSafely('remove', execution.callId, () => this._store.remove(execution.callId));
  }

  private _tombstone(callId: string, deadline: number): void {
    this._tombstones.set(callId, deadline + TOMBSTONE_GRACE_MS);
  }

  private _purgeTombstones(): void {
    const now = this._now();
    for (const [callId, until] of this._tombstones) {
      if (until <= now) this._tombstones.delete(callId);
    }
  }

  private async _storeSafely(operation: string, callId: string, action: () => Promise<void>): Promise<boolean> {
    try {
      await action();
      return true;
    } catch (err) {
      console.error(`[SignalARRR] The durable call store failed to ${operation} '${callId}':`, err);
      return false;
    }
  }
}

function parseRequest(message: unknown): DurableRequestMessage | undefined {
  if (typeof message !== 'object' || message === null) return undefined;
  const raw = message as Record<string, unknown>;
  const deadline = typeof raw['Deadline'] === 'bigint' ? Number(raw['Deadline']) : raw['Deadline'];
  if (typeof raw['CallId'] !== 'string' || raw['CallId'].length === 0) return undefined;
  if (typeof raw['Method'] !== 'string' || typeof deadline !== 'number' || !Number.isFinite(deadline)) return undefined;
  const args = raw['Arguments'];
  return {
    CallId: raw['CallId'],
    Method: raw['Method'],
    Arguments: Array.isArray(args) ? args : [],
    Deadline: deadline,
  };
}

function toResultOutcome(result: unknown): DurableOutcome {
  // A handler that returns nothing still completes: its result is JSON null.
  return { ResultJson: JSON.stringify(result ?? null) ?? 'null' };
}

/** The error a handler threw, as the envelope the server reads. An error with a string `code` keeps it. */
export function toHARRRError(err: unknown): HARRRError {
  const code = typeof err === 'object' && err !== null && typeof (err as { code?: unknown }).code === 'string'
    ? (err as { code: string }).code
    : '';
  return {
    Version: 1,
    Code: code.length > 0 ? code : HARRRErrorCodes.Internal,
    Type: err instanceof Error && err.name ? err.name : 'Error',
    Message: err instanceof Error ? err.message : String(err),
  };
}

function abortReason(reason: EndReason): Error {
  const messages: Record<EndReason, string> = {
    cancelled: 'The server cancelled the durable call.',
    deadline: 'The durable call passed its deadline.',
    closed: 'The connection was closed.',
  };
  const error = new Error(messages[reason]) as Error & { code: string };
  error.name = 'AbortError';
  error.code = reason === 'deadline' ? HARRRErrorCodes.Timeout : HARRRErrorCodes.Cancelled;
  return error;
}
