import { describe, it, expect } from 'vitest';
import * as signalR from '@microsoft/signalr';
import {
  HARRRConnection,
  InMemoryDurableCallStore,
  getDurableCallContext,
  newClientInstanceId,
  readClientInstanceId,
  validateClientInstanceId,
  withClientInstanceQuery,
  type DurableCallStore,
  type DurableOutcome,
} from '../../src/index.js';

const ZERO_TOKEN = { __type: 'cancellationToken', Id: '00000000-0000-0000-0000-000000000000' };
const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-4[0-9a-f]{3}-[89ab][0-9a-f]{3}-[0-9a-f]{12}$/i;

async function until(predicate: () => boolean, what: string): Promise<void> {
  for (let attempt = 0; attempt < 500; attempt++) {
    if (predicate()) return;
    await new Promise(resolve => setTimeout(resolve, 2));
  }
  throw new Error(`Timed out waiting for ${what}`);
}

const tick = () => new Promise(resolve => setTimeout(resolve, 10));

function deferred<T = void>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>(r => (resolve = r));
  return { promise, resolve };
}

function createDurable(store: DurableCallStore = new InMemoryDurableCallStore()) {
  const handlers = new Map<string, (...args: any[]) => any>();
  const reconnected: (() => void)[] = [];
  const completes: { callId: string; outcome: DurableOutcome }[] = [];
  const control = { failComplete: false };

  const stub = {
    baseUrl: withClientInstanceQuery('https://host/hub', 'worker-7'),
    on(name: string, handler: (...args: any[]) => any) {
      handlers.set(name, handler);
    },
    onreconnected(callback: () => void) {
      reconnected.push(callback);
    },
    async invoke(target: string, ...args: unknown[]) {
      if (target === 'CompleteDurableCall') {
        completes.push({ callId: args[0] as string, outcome: args[1] as DurableOutcome });
        if (control.failComplete) throw new Error("Cannot send data if the connection is not in the 'Connected' State.");
        return null;
      }
      return 'result';
    },
    async send() {},
    async start() {},
    async stop() {},
  };

  const connection = new HARRRConnection(stub as unknown as signalR.HubConnection, { durableCallStore: store });
  return {
    connection,
    store,
    completes,
    control,
    deliver: (request: Record<string, unknown>) => handlers.get('InvokeDurableRequest')!(request),
    cancel: (callId: string) => handlers.get('CancelDurableCall')!(callId),
    reconnect: () => reconnected.forEach(callback => callback()),
  };
}

const request = (callId: string, args: unknown[] = ['x'], deadline = Date.now() + 60_000) => ({
  CallId: callId,
  Method: 'TestShared.IDurableTestClient|Run',
  Arguments: args,
  Deadline: deadline,
});

describe('the client instance id in the hub URL', () => {
  it('adds the id and the durable capability, keeping the rest of the URL', () => {
    const url = withClientInstanceQuery('/hub?a=b%20c&x#frag', 'worker 7/ä');
    expect(url).toBe('/hub?a=b%20c&x&signalarrr-instance=worker%207%2F%C3%A4&signalarrr-features=durable-1#frag');
    expect(readClientInstanceId(url)).toBe('worker 7/ä');
  });

  it('replaces an id and a capability already there', () => {
    const url = withClientInstanceQuery('https://h/hub?signalarrr-instance=old&signalarrr-features=x', 'new');
    expect(url).toBe('https://h/hub?signalarrr-instance=new&signalarrr-features=durable-1');
  });

  it('accepts what the server accepts and nothing else', () => {
    expect(() => validateClientInstanceId('a'.repeat(256))).not.toThrow();
    expect(() => validateClientInstanceId('ä'.repeat(129))).toThrow(/258 UTF-8 bytes/);
    expect(() => validateClientInstanceId('  ')).toThrow(/non-blank/);
    expect(() => withClientInstanceQuery('/hub', '')).toThrow(/non-blank/);
  });

  it('makes a GUID, also where crypto.randomUUID is missing (a page over plain HTTP)', () => {
    expect(newClientInstanceId()).toMatch(GUID);
    // Shadows the method on the prototype; deleting the own property brings it back.
    Object.defineProperty(globalThis.crypto, 'randomUUID', { value: undefined, configurable: true });
    try {
      expect(newClientInstanceId()).toMatch(GUID);
    } finally {
      delete (globalThis.crypto as { randomUUID?: unknown }).randomUUID;
    }
    expect(newClientInstanceId()).toMatch(GUID);
  });

  it('is a fresh GUID per connection created from a URL, kept when the URL changes', () => {
    const a = HARRRConnection.create('https://host/hub');
    const b = HARRRConnection.create('https://host/hub');
    expect(a.clientInstanceId).toMatch(GUID);
    expect(a.clientInstanceId).not.toBe(b.clientInstanceId);
    expect(readClientInstanceId(a.baseUrl)).toBe(a.clientInstanceId);
    expect(a.baseUrl).toContain('signalarrr-features=durable-1');

    a.baseUrl = 'https://other/hub';
    expect(readClientInstanceId(a.baseUrl)).toBe(a.clientInstanceId);
  });

  it('is the one the application gives', () => {
    const connection = HARRRConnection.create('https://host/hub', { clientInstanceId: 'worker-7' });
    expect(connection.clientInstanceId).toBe('worker-7');
    expect(readClientInstanceId(connection.baseUrl)).toBe('worker-7');
    expect(() => HARRRConnection.create('https://host/hub?signalarrr-instance=a', { clientInstanceId: 'b' })).toThrow(/different/);
  });

  it('is taken from the URL of a HubConnection that is already built, and cannot be added to one', () => {
    const plain = new signalR.HubConnectionBuilder().withUrl('https://host/hub').build();
    expect(new HARRRConnection(plain).clientInstanceId).toBeUndefined();
    expect(() => new HARRRConnection(plain, { clientInstanceId: 'w' })).toThrow(/already built/);

    const prepared = new signalR.HubConnectionBuilder()
      .withUrl(withClientInstanceQuery('https://host/hub', 'worker-7'))
      .build();
    expect(new HARRRConnection(prepared).clientInstanceId).toBe('worker-7');
    expect(new HARRRConnection(prepared, { clientInstanceId: 'worker-7' }).clientInstanceId).toBe('worker-7');
  });
});

describe('a durable call', () => {
  it('runs its handler once and is forgotten after the acknowledgement', async () => {
    const d = createDurable();
    const gate = deferred();
    let runs = 0;
    d.connection.onServerMethod('TestShared.IDurableTestClient|Run', async (value: unknown) => {
      runs++;
      await gate.promise;
      return `done:${value}`;
    });

    d.deliver(request('A:1'));
    d.deliver(request('A:1'));
    await tick();
    d.deliver(request('A:1'));
    gate.resolve();
    await until(() => d.completes.length === 1, 'the completion');
    await tick();

    expect(runs).toBe(1);
    expect(d.completes[0]).toEqual({ callId: 'A:1', outcome: { ResultJson: '"done:x"' } });
    expect(await d.store.get('A:1')).toBeUndefined();

    // A duplicate delivery that was delayed past the acknowledgement starts nothing.
    d.deliver(request('A:1'));
    await tick();
    expect(runs).toBe(1);
    expect(d.completes).toHaveLength(1);
  });

  it('runs once when deliveries race a slow store', async () => {
    const inner = new InMemoryDurableCallStore();
    const slow: DurableCallStore = {
      get: async id => (await tick(), inner.get(id)),
      markRunning: async (id, deadline) => (await tick(), inner.markRunning(id, deadline)),
      markCompleted: (id, outcome, deadline) => inner.markCompleted(id, outcome, deadline),
      remove: id => inner.remove(id),
      getCompleted: () => inner.getCompleted(),
    };
    const d = createDurable(slow);
    let runs = 0;
    d.connection.onServerMethod('TestShared.IDurableTestClient|Run', () => ++runs);

    d.deliver(request('A:2'));
    d.deliver(request('A:2'));
    await new Promise(resolve => setTimeout(resolve, 5));
    d.deliver(request('A:2'));
    await until(() => d.completes.length === 1, 'the completion');
    await tick();
    expect(runs).toBe(1);
  });

  it('keeps an outcome the server did not acknowledge and reports it after reconnecting', async () => {
    const d = createDurable();
    let runs = 0;
    d.connection.onServerMethod('TestShared.IDurableTestClient|Run', () => (runs++, null));
    d.control.failComplete = true;

    d.deliver(request('A:3'));
    await until(() => d.completes.length === 1, 'the first report');
    await tick();
    expect((await d.store.get('A:3'))?.status).toBe('completed');

    // Delivered again while still unacknowledged: reported again, not run again.
    d.deliver(request('A:3'));
    await until(() => d.completes.length === 2, 'the second report');

    d.control.failComplete = false;
    d.reconnect();
    await until(() => d.completes.length === 3, 'the report after reconnecting');
    await tick();
    expect(runs).toBe(1);
    expect(d.completes.every(c => c.outcome && 'ResultJson' in c.outcome && c.outcome.ResultJson === 'null')).toBe(true);
    expect(await d.store.get('A:3')).toBeUndefined();
  });

  it('reports a handler that throws as a HARRRError, and a missing handler as method_not_found', async () => {
    const d = createDurable();
    d.connection.onServerMethod('TestShared.IDurableTestClient|Run', () => {
      throw Object.assign(new RangeError('too far'), { code: 'room_full' });
    });
    d.deliver(request('A:4'));
    d.deliver({ ...request('A:5'), Method: 'Nobody|Home' });
    await until(() => d.completes.length === 2, 'both reports');

    const byId = Object.fromEntries(d.completes.map(c => [c.callId, c.outcome]));
    expect(byId['A:4']).toEqual({ Error: { Version: 1, Code: 'room_full', Type: 'RangeError', Message: 'too far' } });
    expect(byId['A:5']).toMatchObject({ Error: { Code: 'method_not_found' } });
  });

  it('gives its token slots the call’s own signal and its context', async () => {
    const d = createDurable();
    let entered: ReturnType<typeof getDurableCallContext>;
    let fromSignal: ReturnType<typeof getDurableCallContext>;
    d.connection.onServerMethod('TestShared.IDurableTestClient|Run', async (value: unknown, signal: unknown) => {
      entered = getDurableCallContext();
      await tick();
      fromSignal = getDurableCallContext(signal as AbortSignal);
      return getDurableCallContext() === undefined;
    });

    const deadline = Date.now() + 60_000;
    d.deliver(request('A:6', ['x', ZERO_TOKEN], deadline));
    await until(() => d.completes.length === 1, 'the completion');

    expect(entered!).toMatchObject({ callId: 'A:6', deadline });
    expect(fromSignal!).toBe(entered!);
    expect(d.completes[0]!.outcome).toEqual({ ResultJson: 'true' });
    expect(getDurableCallContext()).toBeUndefined();
  });

  it('is aborted by CancelDurableCall and reports nothing', async () => {
    const d = createDurable();
    let signal: AbortSignal | undefined;
    d.connection.onServerMethod('TestShared.IDurableTestClient|Run', (_value: unknown, s: unknown) => {
      signal = s as AbortSignal;
      return new Promise((_, reject) => signal!.addEventListener('abort', () => reject(signal!.reason)));
    });

    d.deliver(request('A:7', ['x', ZERO_TOKEN]));
    await until(() => signal !== undefined, 'the handler');
    d.cancel('A:7');
    await tick();

    expect(signal!.aborted).toBe(true);
    expect((signal!.reason as { code: string }).code).toBe('cancelled');
    expect(d.completes).toHaveLength(0);
    expect(await d.store.get('A:7')).toBeUndefined();

    d.deliver(request('A:7', ['x', ZERO_TOKEN]));
    await tick();
    expect(d.completes).toHaveLength(0);
  });

  it('is aborted at its deadline, and not started past it', async () => {
    const d = createDurable();
    let signal: AbortSignal | undefined;
    let runs = 0;
    d.connection.onServerMethod('TestShared.IDurableTestClient|Run', async (_value: unknown, s: unknown) => {
      runs++;
      signal = s as AbortSignal;
      await new Promise(resolve => setTimeout(resolve, 100));
      return 'late';
    });

    d.deliver(request('A:8', ['x', ZERO_TOKEN], Date.now() + 30));
    d.deliver(request('A:9', ['x', ZERO_TOKEN], Date.now() - 1));
    await new Promise(resolve => setTimeout(resolve, 150));

    expect(runs).toBe(1);
    expect((signal!.reason as { code: string }).code).toBe('timeout');
    expect(d.completes).toHaveLength(0);
    expect(await d.store.get('A:8')).toBeUndefined();
  });

  it('keeps running handlers through stop and start, then acknowledges the original outcome', async () => {
    const d = createDurable();
    const release = deferred<string>();
    let signal: AbortSignal | undefined;
    let runs = 0;
    d.connection.onServerMethod('TestShared.IDurableTestClient|Run', (_value: unknown, token: unknown) => {
      runs++;
      signal = token as AbortSignal;
      return release.promise;
    });

    const delivery = request('A:10', ['slow', ZERO_TOKEN]);
    d.deliver(delivery);
    await until(() => signal !== undefined, 'the handler to start');

    await d.connection.stop();
    expect(signal!.aborted).toBe(false);
    expect((await d.store.get('A:10'))?.status).toBe('running');
    await d.connection.start();
    d.deliver(delivery);
    release.resolve('done');

    await until(() => d.completes.length === 1, 'the result of the original handler');
    expect(d.completes[0]).toEqual({ callId: 'A:10', outcome: { ResultJson: '"done"' } });
    expect(runs).toBe(1);
  });

  it('reports an outcome whose write finishes after stop and start', async () => {
    const inner = new InMemoryDurableCallStore();
    const writing = deferred();
    const release = deferred();
    const store: DurableCallStore = {
      get: id => inner.get(id),
      markRunning: (id, deadline) => inner.markRunning(id, deadline),
      async markCompleted(id, outcome, deadline) {
        writing.resolve();
        await release.promise;
        await inner.markCompleted(id, outcome, deadline);
      },
      remove: id => inner.remove(id),
      getCompleted: () => inner.getCompleted(),
    };
    const d = createDurable(store);
    d.connection.onServerMethod('TestShared.IDurableTestClient|Run', async () => 'saved');

    const delivery = request('A:11');
    d.deliver(delivery);
    await writing.promise;
    await d.connection.stop();
    await d.connection.start();
    d.deliver(delivery);
    await tick();
    expect(d.completes).toHaveLength(0);

    release.resolve();
    await until(() => d.completes.length === 1, 'the result after its write');
    await tick();
    expect(await store.get('A:11')).toBeUndefined();
  });

  it('closes a running handler without releasing its claim in a shared store', async () => {
    const store = new InMemoryDurableCallStore();
    const original = createDurable(store);
    const replacement = createDurable(store);
    let signal: AbortSignal | undefined;
    let replacementRuns = 0;
    original.connection.onServerMethod('TestShared.IDurableTestClient|Run', (_value: unknown, token: unknown) => {
      signal = token as AbortSignal;
      return new Promise(() => undefined);
    });
    replacement.connection.onServerMethod('TestShared.IDurableTestClient|Run', async () => ++replacementRuns);

    const delivery = request('A:12', ['x', ZERO_TOKEN]);
    original.deliver(delivery);
    await until(() => signal !== undefined, 'the original handler');
    replacement.deliver(delivery);
    await tick();
    expect(replacementRuns).toBe(0);

    await original.connection.close();
    expect(signal!.aborted).toBe(true);
    expect((await store.get('A:12'))?.status).toBe('running');
    await expect(original.connection.start()).rejects.toThrow('closed');
    replacement.deliver(delivery);
    await tick();
    expect(replacementRuns).toBe(0);
  });
});
