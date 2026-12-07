/**
 * The client instance id: a stable name for this client that outlives a connection, so the server
 * can deliver a durable call again after a reconnect. It travels as query parameters on the hub URL,
 * not as a header, because the browser's WebSocket cannot send headers of its own, and SignalR reuses
 * the URL unchanged on every reconnect.
 */
export const CLIENT_INSTANCE_QUERY_PARAMETER = 'signalarrr-instance';
export const FEATURES_QUERY_PARAMETER = 'signalarrr-features';
/** The capability that tells the server this client handles `InvokeDurableRequest`. */
export const DURABLE_FEATURE = 'durable-1';

/** The server's limit on the length of an instance id, in UTF-8 bytes. */
export const MAX_CLIENT_INSTANCE_ID_BYTES = 256;

/** Throws unless the id is one the server accepts: not blank, at most 256 UTF-8 bytes. */
export function validateClientInstanceId(id: unknown): asserts id is string {
  if (typeof id !== 'string' || id.trim().length === 0) {
    throw new Error('The client instance id must be a non-blank string.');
  }
  const bytes = new TextEncoder().encode(id).length;
  if (bytes > MAX_CLIENT_INSTANCE_ID_BYTES) {
    throw new Error(
      `The client instance id is ${bytes} UTF-8 bytes long; the server accepts at most ${MAX_CLIENT_INSTANCE_ID_BYTES}.`,
    );
  }
}

/**
 * Returns the hub URL with the client instance id and the durable-call capability as query
 * parameters, replacing any already there. Use it to build the URL of a `HubConnection` you build
 * yourself and then wrap; `HARRRConnection.create(url, options)` does it for you.
 */
export function withClientInstanceQuery(url: string, clientInstanceId: string): string {
  validateClientInstanceId(clientInstanceId);
  const { path, pairs, hash } = splitUrl(url);
  const kept = pairs.filter(pair => {
    const name = decodeQueryComponent(pair.split('=', 1)[0] ?? '');
    return name !== CLIENT_INSTANCE_QUERY_PARAMETER && name !== FEATURES_QUERY_PARAMETER;
  });
  kept.push(
    `${CLIENT_INSTANCE_QUERY_PARAMETER}=${encodeURIComponent(clientInstanceId)}`,
    `${FEATURES_QUERY_PARAMETER}=${encodeURIComponent(DURABLE_FEATURE)}`,
  );
  return `${path}?${kept.join('&')}${hash}`;
}

/** The client instance id carried by a hub URL, if it carries one. */
export function readClientInstanceId(url: string): string | undefined {
  for (const pair of splitUrl(url).pairs) {
    const separator = pair.indexOf('=');
    const name = decodeQueryComponent(separator >= 0 ? pair.slice(0, separator) : pair);
    if (name === CLIENT_INSTANCE_QUERY_PARAMETER) {
      return decodeQueryComponent(separator >= 0 ? pair.slice(separator + 1) : '');
    }
  }
  return undefined;
}

/**
 * A new random instance id (a GUID). `crypto.randomUUID` exists only in secure contexts in a
 * browser, so a page served over plain HTTP falls back to `getRandomValues`, which exists everywhere.
 */
export function newClientInstanceId(): string {
  const crypto = globalThis.crypto;
  if (typeof crypto?.randomUUID === 'function') {
    return crypto.randomUUID();
  }
  const bytes = new Uint8Array(16);
  crypto.getRandomValues(bytes);
  bytes[6] = (bytes[6]! & 0x0f) | 0x40;
  bytes[8] = (bytes[8]! & 0x3f) | 0x80;
  const hex = Array.from(bytes, b => b.toString(16).padStart(2, '0')).join('');
  return `${hex.slice(0, 8)}-${hex.slice(8, 12)}-${hex.slice(12, 16)}-${hex.slice(16, 20)}-${hex.slice(20)}`;
}

/** Splits without `new URL`, which rejects the relative hub URLs a browser app commonly uses. */
function splitUrl(url: string): { path: string; pairs: string[]; hash: string } {
  const hashIndex = url.indexOf('#');
  const hash = hashIndex >= 0 ? url.slice(hashIndex) : '';
  const beforeHash = hashIndex >= 0 ? url.slice(0, hashIndex) : url;
  const queryIndex = beforeHash.indexOf('?');
  const path = queryIndex >= 0 ? beforeHash.slice(0, queryIndex) : beforeHash;
  const query = queryIndex >= 0 ? beforeHash.slice(queryIndex + 1) : '';
  return { path, pairs: query.split('&').filter(pair => pair.length > 0), hash };
}

function decodeQueryComponent(value: string): string {
  try {
    return decodeURIComponent(value.replace(/\+/g, ' '));
  } catch {
    return value;
  }
}
