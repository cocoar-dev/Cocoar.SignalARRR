/** The durable call a handler is running for. */
export interface DurableCallContext {
  /** The server's id of the call: the same on every delivery, so a handler can make its work repeatable. */
  readonly callId: string;
  /** The call's deadline, in Unix milliseconds. */
  readonly deadline: number;
  /** Aborted when the server cancels the call, the deadline passes, or the wrapper is closed with `close()`. */
  readonly signal: AbortSignal;
}

const contextBySignal = new WeakMap<AbortSignal, DurableCallContext>();
let entering: DurableCallContext | undefined;

/**
 * The durable call a handler runs for, or `undefined` for an ordinary call.
 *
 * There is no ambient async context in a browser, so there are two ways in, neither of which leaks
 * into unrelated code. Pass the `AbortSignal` the handler received for its cancellation-token
 * parameter, which works at any point. Or call it without arguments in the synchronous part of the
 * handler, before its first `await`, and keep the result: it is set only while SignalARRR is calling
 * the handler.
 */
export function getDurableCallContext(signal?: AbortSignal | null): DurableCallContext | undefined {
  return signal ? contextBySignal.get(signal) : entering;
}

/** @internal Makes the context findable from its signal. */
export function registerDurableCallContext(context: DurableCallContext): void {
  contextBySignal.set(context.signal, context);
}

/** @internal Calls the handler with the context set for its synchronous part only. */
export function enterDurableCallContext<T>(context: DurableCallContext, call: () => T): T {
  const previous = entering;
  entering = context;
  try {
    return call();
  } finally {
    entering = previous;
  }
}
