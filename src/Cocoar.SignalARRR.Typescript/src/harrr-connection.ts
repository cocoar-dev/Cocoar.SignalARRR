import * as signalR from '@microsoft/signalr';
import { ClientRequestMessage } from './models/client-request-message.js';
import { ServerRequestMessage } from './models/server-request-message.js';
import { asCancellationTokenReference } from './models/cancellation-token-reference.js';
import { isStreamReference, resolveStreamReference, transferAuthHeaders } from './models/stream-reference.js';
import { parseHARRRError, normalizeErrorCode, HARRRErrorCodes, type HARRRInvocationError } from './models/harrr-error.js';
import {
  HARRRConnectionOptions,
  credentialFactory,
  resolveConnectionCredential,
  resolveMessageCredential,
} from './harrr-connection-options.js';
import { CancellationManager } from './cancellation-manager.js';
import {
  newClientInstanceId,
  readClientInstanceId,
  validateClientInstanceId,
  withClientInstanceQuery,
} from './durable/client-instance.js';
import { DurableCallManager, type DurableRequestMessage } from './durable/durable-call-manager.js';
import { InMemoryDurableCallStore } from './durable/durable-call-store.js';
import { enterDurableCallContext, type DurableCallContext } from './durable/durable-call-context.js';

/** Connections whose URL SignalARRR built, and may therefore keep carrying the client instance id. */
const connectionsWithOwnUrl = new WeakSet<signalR.HubConnection>();

export class HARRRConnection {
  private _hubConnection: signalR.HubConnection;
  // The credential SignalARRR sends, as opposed to the one SignalR sends. Set through
  // HARRRConnectionOptions.authorization; see the note there for why it is no longer adopted from
  // the transport. Awaited on every path: SignalR's contract allows a promise, every OAuth-backed
  // application returns one, and serialising the promise itself put `{}` on the wire, which the
  // server — where the field is a string — could not bind.
  private _authorization: () => string | Promise<string> = () => '';
  private _serverRequestHandlers = new Map<string, (...args: unknown[]) => unknown>();
  private _serverStreamHandlers = new Map<string, (...args: unknown[]) => AsyncIterable<unknown>>();
  private _cancellationManager = new CancellationManager();
  private readonly _clientInstanceId: string | undefined;
  private readonly _durable: DurableCallManager;
  private _closed = false;

  public get baseUrl(): string {
    return this._hubConnection.baseUrl;
  }

  /** On a connection SignalARRR built, a new URL keeps carrying the client instance id. */
  public set baseUrl(value: string) {
    this._hubConnection.baseUrl =
      this._clientInstanceId !== undefined && connectionsWithOwnUrl.has(this._hubConnection)
        ? withClientInstanceQuery(value, this._clientInstanceId)
        : value;
  }

  /**
   * The id by which the server finds this client again for durable calls, or `undefined` when the
   * hub URL does not carry one — a `HubConnection` built without `withClientInstanceQuery`, which
   * the server then serves connection-bound, as before.
   */
  public get clientInstanceId(): string | undefined {
    return this._clientInstanceId;
  }

  public get connectionId(): string | null {
    return this._hubConnection.connectionId;
  }

  public get state(): signalR.HubConnectionState {
    return this._hubConnection.state;
  }

  public get serverTimeoutInMilliseconds(): number {
    return this._hubConnection.serverTimeoutInMilliseconds;
  }

  public set serverTimeoutInMilliseconds(value: number) {
    this._hubConnection.serverTimeoutInMilliseconds = value;
  }

  public get keepAliveIntervalInMilliseconds(): number {
    return this._hubConnection.keepAliveIntervalInMilliseconds;
  }

  public set keepAliveIntervalInMilliseconds(value: number) {
    this._hubConnection.keepAliveIntervalInMilliseconds = value;
  }

  /**
   * Wraps a `HubConnection` that is already built. Its connection credential is SignalR's own
   * `accessTokenFactory`; only the message credential can be set here.
   */
  constructor(hubConnection: signalR.HubConnection, options?: HARRRConnectionOptions) {
    if (resolveConnectionCredential(options) !== undefined) {
      throw new Error(
        'A connection credential cannot be applied to a HubConnection that is already built — SignalR fixed its accessTokenFactory when it was built. ' +
          'Use HARRRConnection.create(url, options) instead, or set accessTokenFactory in withUrl yourself and only messageCredential here.',
      );
    }
    this._hubConnection = hubConnection;
    this._clientInstanceId = resolveClientInstanceId(hubConnection.baseUrl ?? '', options?.clientInstanceId);

    const messageCredential = resolveMessageCredential(options);
    if (messageCredential !== undefined) {
      this._authorization = credentialFactory(messageCredential);
    }

    // Native client results — return values are sent back to the server automatically by SignalR.
    // A promise is fine here without awaiting it ourselves: SignalR awaits the return value of a
    // client-result handler before completing the invocation.
    this._hubConnection.on('ChallengeAuthentication', (req: ServerRequestMessage) => {
      return this._authorization();
    });

    this._hubConnection.on('InvokeServerRequest', async (req: ServerRequestMessage) => {
      // If StreamId is present, stream results back instead of returning a single value
      if (req.StreamId) {
        await this._streamBackToServer(req, req.StreamId);
        return undefined;
      }
      const result = await this._dispatchServerMethod(req);

      // If the result is binary data (Blob, ArrayBuffer, Buffer), upload via HTTP
      // and return a StreamReference instead
      if (result instanceof Blob || result instanceof ArrayBuffer ||
          isNodeBuffer(result)) {
        return await this._uploadAndReturnReference(result);
      }

      return result;
    });

    this._hubConnection.on('InvokeServerMessage', async (req: ServerRequestMessage) => {
      try {
        if (req.StreamId) {
          await this._streamBackToServer(req, req.StreamId);
        } else {
          await this._dispatchServerMethod(req);
        }
      } catch (err) {
        console.error(`[SignalARRR] Failed to handle server message '${req.Method}':`, err);
      }
    });

    this._hubConnection.on('CancelTokenFromServer', (req: ServerRequestMessage) => {
      if (req.CancellationGuid) {
        this._cancellationManager.cancel(req.CancellationGuid);
      }
    });

    // Durable calls are sent, not invoked: they outlive the connection, so their result goes back
    // through CompleteDurableCall instead of SignalR's connection-bound client result.
    this._durable = new DurableCallManager(options?.durableCallStore ?? new InMemoryDurableCallStore(), {
      run: (request, context) => this._runDurable(request, context),
      complete: (callId, outcome) => this._hubConnection.invoke('CompleteDurableCall', callId, outcome),
    });
    this._hubConnection.on('InvokeDurableRequest', (req: unknown) => {
      this._durable.onRequest(req).catch(err => console.error('[SignalARRR] Durable call failed:', err));
    });
    this._hubConnection.on('CancelDurableCall', (callId: unknown) => this._durable.onCancel(callId));
    this._hubConnection.onreconnected(() => {
      void this._durable.reconcile();
    });
  }

  /** Runs a durable call's handler: the same handler, by the same wire name, as an ordinary call. */
  private async _runDurable(request: DurableRequestMessage, context: DurableCallContext): Promise<unknown> {
    const handler = this._serverRequestHandlers.get(request.Method);
    if (!handler) {
      throw Object.assign(new Error(`No handler is registered for '${request.Method}'.`), {
        code: HARRRErrorCodes.MethodNotFound,
      });
    }
    // Its cancellation tokens follow the durable call, not a connection.
    const args = await this._prepareArgs(request.Arguments, context.signal);
    return await enterDurableCallContext(context, () => handler(...args));
  }

  private async _dispatchServerMethod(req: ServerRequestMessage): Promise<unknown> {
    const handler = this._serverRequestHandlers.get(req.Method);
    if (!handler) return undefined;

    const args = await this._prepareArgs(req.Arguments);
    return await handler(...args);
  }

  /**
   * Resolves references among the arguments. `durableSignal` is the signal of a durable call: its
   * token slots carry no id of their own and are all cancelled with the call.
   */
  private async _prepareArgs(rawArgs: unknown[] | undefined, durableSignal?: AbortSignal): Promise<unknown[]> {
    const args: unknown[] = [];
    for (const arg of rawArgs ?? []) {
      const cancellationRef = asCancellationTokenReference(arg);
      if (cancellationRef && durableSignal) {
        args.push(durableSignal);
      } else if (cancellationRef) {
        // Keyed on the reference's own id, not on the request's CancellationGuid. Those are two
        // different things: the guid cancels the call, the reference cancels this one parameter.
        // Registering under the guid meant a cancellation aimed at a parameter never found its
        // token here, and two token parameters could not be cancelled apart.
        args.push(this._cancellationManager.create(cancellationRef.Id));
      } else if (isStreamReference(arg)) {
        // Download the stream data via HTTP and pass as ArrayBuffer. The endpoint carries the hub's
        // authorization, so the request has to carry the credential.
        args.push(await resolveStreamReference(arg, await this._resolveAuthorization()));
      } else {
        args.push(arg);
      }
    }
    return args;
  }

  private async _streamBackToServer(req: ServerRequestMessage, streamId: string): Promise<void> {
    const args = await this._prepareArgs(req.Arguments);

    try {
      // Try stream handler first
      const streamHandler = this._serverStreamHandlers.get(req.Method);
      if (streamHandler) {
        const stream = streamHandler(...args);
        for await (const item of stream) {
          await this._hubConnection.send('StreamItemToServer', streamId, item);
        }
        await this._hubConnection.send('StreamCompleteToServer', streamId, null);
        return;
      }

      // Fall back to regular handler — send single result as one item
      const handler = this._serverRequestHandlers.get(req.Method);
      if (handler) {
        const result = await handler(...args);
        if (result != null) {
          // Check if result is async iterable
          if (typeof result === 'object' && Symbol.asyncIterator in (result as object)) {
            for await (const item of result as AsyncIterable<unknown>) {
              await this._hubConnection.send('StreamItemToServer', streamId, item);
            }
          } else {
            await this._hubConnection.send('StreamItemToServer', streamId, result);
          }
        }
        await this._hubConnection.send('StreamCompleteToServer', streamId, null);
      } else {
        await this._hubConnection.send('StreamCompleteToServer', streamId, null);
      }
    } catch (err) {
      await this._hubConnection.send('StreamCompleteToServer', streamId, String(err));
    }
  }

  private async _uploadAndReturnReference(data: Blob | ArrayBuffer | Uint8Array | unknown): Promise<{ Uri: string }> {
    // Request an upload URL from the server
    const uploadUrl = await this._hubConnection.invoke<string>('RequestUploadSlot');

    // Upload the data via HTTP POST
    let body: BodyInit;
    if (data instanceof Blob) {
      body = data;
    } else if (data instanceof ArrayBuffer || data instanceof Uint8Array) {
      body = data as BodyInit;
    } else {
      body = String(data);
    }
    const response = await fetch(uploadUrl, {
      method: 'POST',
      headers: {
        'Content-Type': 'application/octet-stream',
        ...transferAuthHeaders(await this._resolveAuthorization()),
      },
      body,
    });
    if (!response.ok) {
      // Previously the response was discarded, so a rejected upload — 401 from a hub with
      // [Authorize] being the likely one — produced a stream reference pointing at nothing, and the
      // failure surfaced much later as an unrelated server-side error.
      throw new Error(`StreamReference: upload failed (${response.status} ${response.statusText})`);
    }

    return { Uri: uploadUrl };
  }

  /** Prepare outgoing arguments — upload binary data and replace with StreamReferences. */
  private async _prepareOutgoingArgs(args: unknown[]): Promise<unknown[]> {
    let hasStream = false;
    for (const arg of args) {
      if (arg instanceof Blob || arg instanceof ArrayBuffer ||
          isNodeBuffer(arg)) {
        hasStream = true;
        break;
      }
    }
    if (!hasStream) return args;

    const result: unknown[] = [];
    for (const arg of args) {
      if (arg instanceof Blob || arg instanceof ArrayBuffer ||
          isNodeBuffer(arg)) {
        result.push(await this._uploadAndReturnReference(arg));
      } else {
        result.push(arg);
      }
    }
    return result;
  }

  /**
   * Connects. A connection the server rejects at negotiate — 401 or 403 for a missing or invalid
   * connection credential — rejects with SignalR's error, given a `statusCode` with the HTTP status:
   * SignalR wraps the `HttpError` that had one into an error that only mentions it in the message.
   *
   * Once connected, durable-call outcomes the server has not acknowledged are reported again.
   */
  public start(): Promise<void> {
    if (this._closed) return Promise.reject(new Error('The HARRRConnection has been closed.'));
    return this._hubConnection.start().then(() => {
      void this._durable.reconcile();
    }, (error: unknown) => {
      if (error instanceof Error && !('statusCode' in error)) {
        const status = /Status code '(\d+)'/.exec(error.message);
        if (status) {
          (error as Error & { statusCode?: number }).statusCode = Number(status[1]);
        }
      }
      throw error;
    });
  }

  /** Stops the transport. Durable handlers and outcomes survive starting it again. */
  public stop(): Promise<void> {
    return this._hubConnection.stop();
  }

  /** Ends the wrapper and aborts its running durable handlers. */
  public close(): Promise<void> {
    this._closed = true;
    this._durable.close();
    return this._hubConnection.stop();
  }

  public onClose(callback: (error?: Error) => void): void {
    this._hubConnection.onclose(callback);
  }

  public onReconnecting(callback: (error?: Error) => void): void {
    this._hubConnection.onreconnecting(callback);
  }

  public onReconnected(callback: (connectionId?: string) => void): void {
    this._hubConnection.onreconnected(callback);
  }

  /** Resolves the token factory, sync or async, to the string the message field expects. */
  private async _resolveAuthorization(): Promise<string> {
    return (await this._authorization()) ?? '';
  }

  private async _buildRequest(methodName: string, args: unknown[]): Promise<ClientRequestMessage> {
    const preparedArgs = await this._prepareOutgoingArgs(args);
    return {
      Method: methodName,
      Arguments: preparedArgs,
      Authorization: await this._resolveAuthorization(),
    };
  }

  public async invoke<T>(methodName: string, ...args: unknown[]): Promise<T> {
    const msg = await this._buildRequest(methodName, args);
    return this._hubConnection
      .invoke<T>('InvokeMessageResult', msg)
      .catch(err => Promise.reject(this._extractException(err)));
  }

  public async send(methodName: string, ...args: unknown[]): Promise<void> {
    const msg = await this._buildRequest(methodName, args);
    return this._hubConnection.send('SendMessage', msg);
  }

  /**
   * `IStreamResult` has to be handed back synchronously, but building the message is asynchronous —
   * the token has to be awaited, and binary arguments have to be uploaded first, which this path
   * used to skip entirely. The result is therefore deferred: it starts the real stream once the
   * message is ready and forwards to whoever subscribed in the meantime.
   */
  public stream<T>(methodName: string, ...args: unknown[]): signalR.IStreamResult<T> {
    const pending = this._buildRequest(methodName, args).then(msg =>
      this._hubConnection.stream<T>('StreamMessage', msg),
    );
    return new DeferredStreamResult<T>(pending);
  }

  public on(methodName: string, newMethod: (...args: any[]) => void): void {
    this._hubConnection.on(methodName, newMethod);
  }

  /** Register a handler for server-to-client method calls (single return value). */
  public onServerMethod(methodName: string, func: (...args: unknown[]) => unknown): this {
    this._serverRequestHandlers.set(methodName, func);
    return this;
  }

  /** Register a handler for server-to-client streaming calls (returns AsyncIterable). */
  public onServerStreamMethod(methodName: string, func: (...args: unknown[]) => AsyncIterable<unknown>): this {
    this._serverStreamHandlers.set(methodName, func);
    return this;
  }

  public off(methodName: string): void;
  public off(methodName: string, method: (...args: any[]) => void): void;
  public off(methodName: string, method?: (...args: any[]) => void): void {
    if (!method) {
      this._hubConnection.off(methodName);
    } else {
      this._hubConnection.off(methodName, method);
    }
  }

  public asSignalRHubConnection(): signalR.HubConnection {
    return this._hubConnection;
  }

  /**
   * Creates a connection to a hub URL. SignalARRR builds the SignalR connection itself, so the
   * connection credential (`credential` or `connectionCredential`) can be applied — it becomes
   * SignalR's `accessTokenFactory`. `configure` gets the builder after `withUrl`, for the protocol,
   * automatic reconnect, logging and the like.
   */
  public static create(
    url: string,
    options?: HARRRConnectionOptions,
    configure?: (builder: signalR.HubConnectionBuilder) => void,
  ): HARRRConnection;
  /** Wraps a `HubConnection`, or builds one through the callback. Only the message credential applies. */
  public static create(
    hubConnection: signalR.HubConnection | ((builder: signalR.HubConnectionBuilder) => void),
    options?: HARRRConnectionOptions,
  ): HARRRConnection;
  public static create(
    hubConnection: string | signalR.HubConnection | ((builder: signalR.HubConnectionBuilder) => void),
    options?: HARRRConnectionOptions,
    configure?: (builder: signalR.HubConnectionBuilder) => void,
  ): HARRRConnection {
    if (typeof hubConnection === 'string') {
      const urlInstanceId = readClientInstanceId(hubConnection);
      if (options?.clientInstanceId !== undefined && urlInstanceId !== undefined && urlInstanceId !== options.clientInstanceId) {
        throw clientInstanceConflict();
      }
      const clientInstanceId = options?.clientInstanceId ?? urlInstanceId ?? newClientInstanceId();
      const hubUrl = withClientInstanceQuery(hubConnection, clientInstanceId);
      const messageCredential = resolveMessageCredential(options);
      const connectionCredential = resolveConnectionCredential(options);
      const httpOptions: signalR.IHttpConnectionOptions = { ...options?.httpConnectionOptions };
      if (connectionCredential !== undefined) {
        if (httpOptions.accessTokenFactory) {
          throw new Error(
            "The connection credential is set twice: through httpConnectionOptions.accessTokenFactory and through connectionCredential/credential. Set only one of them.",
          );
        }
        httpOptions.accessTokenFactory = credentialFactory(connectionCredential);
      }
      const builder = new signalR.HubConnectionBuilder().withUrl(hubUrl, httpOptions);
      configure?.(builder);
      const built = builder.build();
      connectionsWithOwnUrl.add(built);
      // The connection credential is consumed here; the connection itself only takes the message one.
      return new HARRRConnection(built, {
        messageCredential,
        clientInstanceId,
        durableCallStore: options?.durableCallStore,
      });
    }
    if (hubConnection instanceof Function) {
      const builder = new signalR.HubConnectionBuilder();
      hubConnection(builder);
      return new HARRRConnection(builder.build(), options);
    }
    return new HARRRConnection(hubConnection, options);
  }

  private _extractException(error: unknown): HARRRInvocationError {
    const parsed = parseHARRRError(error);
    return {
      type: parsed.Type,
      message: parsed.Message,
      code: parsed.Code,
      normalizedCode: normalizeErrorCode(parsed.Code),
    };
  }
}

/**
 * An `IStreamResult` whose underlying stream is not open yet.
 *
 * Subscribers registered before the stream exists are attached as soon as it does; a failure while
 * preparing the message — a rejecting token factory, a failed upload — reaches them through
 * `error()` rather than being thrown out of `stream()`, which is where a caller can observe it.
 * Disposing before the stream opens means it is never subscribed to at all.
 */
class DeferredStreamResult<T> implements signalR.IStreamResult<T> {
  constructor(private readonly _pending: Promise<signalR.IStreamResult<T>>) {
    // The rejection is delivered to subscribers below. This keeps it from also counting as an
    // unhandled rejection when nobody subscribes, which in Node terminates the process.
    this._pending.catch(() => undefined);
  }

  public subscribe(subscriber: signalR.IStreamSubscriber<T>): signalR.ISubscription<T> {
    let inner: signalR.ISubscription<T> | undefined;
    let disposed = false;

    this._pending.then(
      stream => {
        if (disposed) return;
        inner = stream.subscribe(subscriber);
      },
      err => {
        if (disposed) return;
        subscriber.error(err);
      },
    );

    return {
      dispose: () => {
        disposed = true;
        inner?.dispose();
      },
    };
  }
}

/**
 * The client instance id of a connection: the one its URL carries. One given in the options has to
 * be that same one — a built `HubConnection` cannot have its URL changed.
 */
function resolveClientInstanceId(url: string, fromOptions: string | undefined): string | undefined {
  const fromUrl = readClientInstanceId(url);
  if (fromOptions !== undefined) {
    validateClientInstanceId(fromOptions);
    if (fromUrl === undefined) {
      throw new Error(
        'A client instance id cannot be applied to a HubConnection that is already built — SignalR fixed its URL when it was built. ' +
          'Use HARRRConnection.create(url, options) instead, or build the URL with withClientInstanceQuery(url, id).',
      );
    }
    if (fromUrl !== fromOptions) throw clientInstanceConflict();
  }
  if (fromUrl !== undefined) validateClientInstanceId(fromUrl);
  return fromUrl;
}

function clientInstanceConflict(): Error {
  return new Error('The hub URL carries a different signalarrr-instance than options.clientInstanceId. Set only one of them.');
}

/** Runtime check for Node.js Buffer without importing @types/node */
function isNodeBuffer(value: unknown): boolean {
  return typeof globalThis !== 'undefined' &&
    typeof (globalThis as Record<string, unknown>)['Buffer'] === 'function' &&
    typeof ((globalThis as Record<string, unknown>)['Buffer'] as Record<string, unknown>)['isBuffer'] === 'function' &&
    ((globalThis as Record<string, unknown>)['Buffer'] as { isBuffer: (v: unknown) => boolean }).isBuffer(value);
}
