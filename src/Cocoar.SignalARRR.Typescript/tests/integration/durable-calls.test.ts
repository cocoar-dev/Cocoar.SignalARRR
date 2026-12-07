import { describe, test, expect, afterEach } from 'vitest';
import * as signalR from '@microsoft/signalr';
import { MessagePackHubProtocol } from '@microsoft/signalr-protocol-msgpack';
import { HARRRConnection, InMemoryDurableCallStore, newClientInstanceId } from '../../src/index.js';

const SERVER_URL = process.env['SIGNALARRR_TEST_SERVER_URL'] ?? 'http://127.0.0.1:5000';
const METHOD = 'TestShared.IDurableTestClient|Run';

/**
 * A durable call survives the server dropping the connection: the handler runs once and its result
 * reaches the waiting server code once. The server drops the socket itself (`/__test/drop-instance`),
 * so no TCP proxy is needed.
 */

const connections: { connection: HARRRConnection; closing: boolean }[] = [];

afterEach(async () => {
  for (const entry of connections.splice(0)) {
    entry.closing = true;
    await entry.connection.close();
  }
});

function deferred<T = void>() {
  let resolve!: (value: T) => void;
  const promise = new Promise<T>(r => (resolve = r));
  return { promise, resolve };
}

function within<T>(promise: Promise<T>, ms: number, what: string): Promise<T> {
  let timer: ReturnType<typeof setTimeout>;
  const timeout = new Promise<never>((_, reject) => {
    timer = setTimeout(() => reject(new Error(`Timed out waiting for ${what}`)), ms);
  });
  return Promise.race([promise, timeout]).finally(() => clearTimeout(timer));
}

/**
 * A connection to the reconnect hub that comes back after the server drops it: through automatic
 * reconnect, or — if SignalR closes for good — by starting the same wrapper again, which keeps its
 * client instance id.
 */
function connect(instanceId: string, holdAcknowledgement = false, messagePack = false) {
  const store = new RecordingStore();
  const url = `${SERVER_URL}/signalr/reconnecthub${holdAcknowledgement ? '?holdDurableAck=1' : ''}`;
  const connection = HARRRConnection.create(
    url,
    { clientInstanceId: instanceId, durableCallStore: store },
    builder => {
      builder.withAutomaticReconnect([0, 200, 500, 1000, 2000]);
      if (messagePack) builder.withHubProtocol(new MessagePackHubProtocol());
    },
  );
  const entry = { connection, closing: false };
  connections.push(entry);

  const back = deferred();
  connection.onReconnected(() => back.resolve());
  connection.onClose(() => {
    if (entry.closing) return;
    connection.start().then(() => back.resolve(), err => console.error('Restart failed:', err));
  });
  return { connection, store, reconnected: back.promise };
}

class RecordingStore extends InMemoryDurableCallStore {
  readonly acknowledged = deferred<string>();

  public override async remove(callId: string): Promise<void> {
    await super.remove(callId);
    this.acknowledged.resolve(callId);
  }
}

function startDurableCall(instanceId: string, value: string): Promise<Response> {
  const query = new URLSearchParams({ instanceId, value });
  return fetch(`${SERVER_URL}/__test/durable-call?${query}`, { method: 'POST' });
}

async function dropInstance(instanceId: string): Promise<void> {
  const response = await fetch(`${SERVER_URL}/__test/drop-instance/${encodeURIComponent(instanceId)}`, { method: 'POST' });
  expect(response.ok, `drop-instance returned ${response.status}: ${await response.text()}`).toBe(true);
}

async function expectResult(call: Promise<Response>, expected: string): Promise<void> {
  const response = await within(call, 20_000, 'the durable call to return');
  const body = await response.text();
  expect(response.ok, `durable-call returned ${response.status}: ${body}`).toBe(true);
  expect(JSON.parse(body)).toBe(expected);
}

describe('Durable server → client calls', () => {

  test('a call returns its result when no connection is lost', async () => {
    const instanceId = `ts-durable-${newClientInstanceId()}`;
    const { connection } = connect(instanceId);
    let runs = 0;
    connection.onServerMethod(METHOD, async (value: unknown) => `done:${value}:${++runs}`);
    await connection.start();
    expect(await connection.invoke<boolean>('IsDurableInstance')).toBe(true);

    await expectResult(startDurableCall(instanceId, 'plain'), 'done:plain:1');
    expect(runs).toBe(1);
  });

  test.each([false, true])('a call survives a drop while its handler runs (MessagePack: %s)', async (messagePack) => {
    const instanceId = `ts-durable-${newClientInstanceId()}`;
    const { connection, reconnected } = connect(instanceId, false, messagePack);
    const started = deferred();
    const release = deferred();
    let runs = 0;
    connection.onServerMethod(METHOD, async (value: unknown, signal: unknown) => {
      runs++;
      expect(signal).toBeInstanceOf(AbortSignal);
      started.resolve();
      await release.promise;
      return `done:${value}`;
    });
    await connection.start();
    expect(await connection.invoke<boolean>('IsDurableInstance')).toBe(true);

    const call = startDurableCall(instanceId, 'mid-run');
    await within(started.promise, 10_000, 'the handler to start');
    await dropInstance(instanceId);
    await within(reconnected, 15_000, 'the connection to come back');
    expect(connection.state).toBe(signalR.HubConnectionState.Connected);

    release.resolve();
    await expectResult(call, 'done:mid-run');
    expect(runs).toBe(1);
  });

  test('a server-accepted result is reported again when the acknowledgement is lost', async () => {
    const instanceId = `ts-durable-${newClientInstanceId()}`;
    const { connection, reconnected, store } = connect(instanceId, true);
    let runs = 0;
    connection.onServerMethod(METHOD, async (value: unknown) => `done:${value}:${++runs}`);
    await connection.start();
    expect(await connection.invoke<boolean>('IsDurableInstance')).toBe(true);

    // The test server withholds its first hub acknowledgement after completing the
    // pending server call. The HTTP result proves acceptance before the socket is cut.
    await expectResult(startDurableCall(instanceId, 'before-ack'), 'done:before-ack:1');
    const pending = await store.getCompleted();
    expect(pending).toHaveLength(1);
    expect(pending[0]?.outcome).toEqual({ ResultJson: '"done:before-ack:1"' });

    await dropInstance(instanceId);
    await within(reconnected, 15_000, 'the connection to come back');
    await expect(within(store.acknowledged.promise, 10_000, 'the replayed result to be acknowledged'))
      .resolves.toBe(pending[0]?.callId);
    expect(await store.getCompleted()).toEqual([]);
    expect(runs).toBe(1);
  });

});
