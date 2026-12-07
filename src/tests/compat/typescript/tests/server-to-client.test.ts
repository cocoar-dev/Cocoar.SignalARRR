import { describe, test, expect, beforeAll, afterAll } from 'vitest';
import { HARRRConnection } from '@cocoar/signalarrr';

// The published client (package.json) against the server of this checkout. A failure here means a
// newer server breaks apps that still run the released client.
const SERVER_URL = process.env['SIGNALARRR_TEST_SERVER_URL'];
if (!SERVER_URL) {
  throw new Error('SIGNALARRR_TEST_SERVER_URL is not set; run scripts/run-integration-tests.sh compat.');
}

let connection: HARRRConnection;
let echoCalls = 0;

beforeAll(async () => {
  connection = HARRRConnection.create(builder => {
    builder.withUrl(`${SERVER_URL}/signalr/testhub`);
  });

  // Wire names are "<Namespace>.<Interface>|<Method>" of the server's contracts.
  connection
    .onServerMethod('TestShared.ITestClientMethods|Nix', () => null)
    .onServerMethod('TestShared.ITestClientMethods|GetById', (id: string) => id)
    .onServerMethod('TestShared.ITestClientMethods|GetContent', (count: number) =>
      Array.from({ length: count }, (_, i) => `item-${i}`))
    // [Durable] on the server; a released client registers it as a plain method.
    .onServerMethod('TestShared.IDurableTestClient|Echo', (value: string) => {
      echoCalls++;
      return value;
    });

  await connection.start();
  await waitForRegistration();
});

afterAll(async () => {
  await connection?.stop();
});

async function waitForRegistration(): Promise<void> {
  const id = encodeURIComponent(connection.connectionId ?? '');
  for (let i = 0; i < 50; i++) {
    const response = await fetch(`${SERVER_URL}/__test/client-exists?connectionId=${id}`);
    if (response.ok && (await response.text()).includes('true')) return;
    await new Promise(r => setTimeout(r, 100));
  }
  throw new Error('The client was not registered in the ClientManager within 5 seconds.');
}

async function trigger(endpoint: string, params: Record<string, string> = {}): Promise<unknown> {
  const query = new URLSearchParams({ connectionId: connection.connectionId!, ...params });
  const response = await fetch(`${SERVER_URL}/${endpoint}?${query}`, { method: 'POST' });
  const body = await response.text();
  expect(response.ok, `${endpoint} returned ${response.status}: ${body}`).toBe(true);
  return JSON.parse(body);
}

describe('Published client: server → client', () => {
  test('typed void call reaches the client', async () => {
    expect(await trigger('__test/trigger-client-typed-call')).toBe('Sent');
  });

  test('call with result returns the client value', async () => {
    expect(await trigger('__test/trigger-client-getbyid', { id: 'compat-ts' })).toBe('compat-ts');
  });

  test('call with list result returns the client list', async () => {
    expect(await trigger('__test/trigger-client-getcontent', { count: '3' }))
      .toEqual(['item-0', 'item-1', 'item-2']);
  });

  // The client announces no durable-call capability, so the server must call the [Durable] method
  // bound to the connection, as before, and get the result once.
  test('[Durable] method falls back to a connection-bound call', async () => {
    expect(await trigger('__test/trigger-durable-legacy', { value: 'compat-durable-ts' }))
      .toBe('compat-durable-ts');
    expect(echoCalls).toBe(1);
  });
});
