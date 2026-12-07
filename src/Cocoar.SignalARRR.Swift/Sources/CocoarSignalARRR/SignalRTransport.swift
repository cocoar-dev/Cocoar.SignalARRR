import Foundation

// MARK: - Transport Type

/// Available SignalR transport types, in order of preference.
public enum TransportType: String, Sendable, CaseIterable {
    case webSockets = "WebSockets"
    case serverSentEvents = "ServerSentEvents"
    case longPolling = "LongPolling"
}

/// Where the transport carries the connection token. Negotiate always sends it as a header.
public enum TransportCredential: Sendable {
    /// `Authorization` header on the WebSocket upgrade and on every SSE and Long Polling request,
    /// so the token never appears in a URL. The default.
    case header
    /// `access_token` query item of the transport URL, for servers that read the token only there.
    case query
}

// MARK: - Transport Protocol

/// Abstraction over the wire transport (WebSocket, SSE, Long Polling).
protocol SignalRTransport: AnyObject, Sendable {
    /// Open the transport connection.
    /// - Parameter headers: headers every request of this transport carries — the `Authorization`
    ///   header for the connection token, and the caller's own.
    func connect(url: URL, headers: [String: String]) async throws
    /// Send data to the server.
    func send(_ data: Data) async throws
    /// Block until the next chunk of data arrives from the server.
    func receive() async throws -> Data
    /// Close the transport.
    func close() async
}

// MARK: - WebSocket Transport

final class WebSocketTransport: SignalRTransport, @unchecked Sendable {
    private var task: URLSessionWebSocketTask?
    private var session: URLSession?
    private let useBinaryFrames: Bool

    init(useBinaryFrames: Bool = false) {
        self.useBinaryFrames = useBinaryFrames
    }

    func connect(url: URL, headers: [String: String]) async throws {
        let session = URLSession(configuration: .default)
        self.session = session
        var request = URLRequest(url: url)
        request.setHeaders(headers)
        let task = session.webSocketTask(with: request)
        self.task = task
        task.resume()
    }

    func send(_ data: Data) async throws {
        guard let task else { throw SignalRError.disconnected }
        if useBinaryFrames {
            try await task.send(.data(data))
        } else {
            let text = String(data: data, encoding: .utf8) ?? ""
            try await task.send(.string(text))
        }
    }

    func receive() async throws -> Data {
        guard let task else { throw SignalRError.disconnected }
        let message = try await task.receive()
        switch message {
        case .string(let text): return Data(text.utf8)
        case .data(let data): return data
        @unknown default: throw SignalRError.connectionFailed("Unknown WebSocket frame type")
        }
    }

    func close() async {
        task?.cancel(with: .normalClosure, reason: nil)
        task = nil
        session?.invalidateAndCancel()
        session = nil
    }
}

// MARK: - Server-Sent Events Transport

/// SSE: server→client via streaming GET (`text/event-stream`), client→server via HTTP POST.
@available(macOS 12.0, iOS 15.0, tvOS 15.0, watchOS 8.0, *)
final class SSETransport: SignalRTransport, @unchecked Sendable {
    private var url: URL?
    private var headers: [String: String] = [:]
    private var session: URLSession?
    private var byteIterator: URLSession.AsyncBytes.AsyncIterator?

    func connect(url: URL, headers: [String: String]) async throws {
        self.url = url
        self.headers = headers
        let session = URLSession(configuration: .default)
        self.session = session

        var request = URLRequest(url: url)
        request.setValue("text/event-stream", forHTTPHeaderField: "Accept")
        request.setHeaders(headers)

        let (bytes, response) = try await session.bytes(for: request)
        guard let http = response as? HTTPURLResponse, http.statusCode == 200 else {
            throw SignalRError.connectionFailed(
                "SSE: HTTP \((response as? HTTPURLResponse)?.statusCode ?? 0)")
        }
        byteIterator = bytes.makeAsyncIterator()
    }

    func send(_ data: Data) async throws {
        guard let url else { throw SignalRError.disconnected }
        var request = URLRequest(url: url)
        request.httpMethod = "POST"
        request.setValue("text/plain;charset=UTF-8", forHTTPHeaderField: "Content-Type")
        request.setHeaders(headers)
        request.httpBody = data
        let (_, response) = try await URLSession.shared.data(for: request)
        guard let http = response as? HTTPURLResponse, http.statusCode == 200 else {
            throw SignalRError.connectionFailed(
                "SSE send failed: HTTP \((response as? HTTPURLResponse)?.statusCode ?? 0)")
        }
    }

    func receive() async throws -> Data {
        var eventData = ""
        while true {
            guard let line = try await readLine() else { throw SignalRError.disconnected }

            if line.isEmpty {
                // Blank line = end of SSE event
                if !eventData.isEmpty {
                    defer { eventData = "" }
                    return Data(eventData.utf8)
                }
                continue
            }
            if line.hasPrefix("data: ") {
                eventData += String(line.dropFirst(6))
            } else if line.hasPrefix("data:") {
                eventData += String(line.dropFirst(5))
            }
            // Ignore other SSE fields (event:, id:, retry:, comments)
        }
    }

    func close() async {
        session?.invalidateAndCancel()
        session = nil
        byteIterator = nil
    }

    // MARK: Private

    /// Read one line from the byte stream (up to `\n`).
    private func readLine() async throws -> String? {
        var buffer: [UInt8] = []
        while let byte = try await byteIterator?.next() {
            if byte == 0x0A { // \n
                return String(bytes: buffer, encoding: .utf8) ?? ""
            }
            if byte != 0x0D { // skip \r
                buffer.append(byte)
            }
        }
        return buffer.isEmpty ? nil : (String(bytes: buffer, encoding: .utf8) ?? "")
    }
}

// MARK: - Long Polling Transport

/// Long Polling: client→server via HTTP POST, server→client via repeated HTTP GET.
/// The server holds each GET until data is available or a timeout occurs.
final class LongPollingTransport: SignalRTransport, @unchecked Sendable {
    private var url: URL?
    private var headers: [String: String] = [:]
    private var active = true
    private var pollSession: URLSession?

    func connect(url: URL, headers: [String: String]) async throws {
        self.url = url
        self.headers = headers
        self.active = true
        let session = URLSession(configuration: .default)
        self.pollSession = session

        // The first poll establishes the transport on the server, which answers it at once and
        // without data — as the .NET, TypeScript and Kotlin clients do. Without it the handshake
        // read below received that empty answer and failed with "Incomplete handshake response",
        // so Long Polling never connected.
        var request = URLRequest(url: url)
        request.setHeaders(headers)
        let (_, response) = try await session.data(for: request)
        guard let http = response as? HTTPURLResponse, http.statusCode == 200 else {
            active = false
            throw SignalRError.connectionFailed(
                "Long polling: HTTP \((response as? HTTPURLResponse)?.statusCode ?? 0)")
        }
    }

    func send(_ data: Data) async throws {
        guard let url, active else { throw SignalRError.disconnected }
        var request = URLRequest(url: url)
        request.httpMethod = "POST"
        request.setValue("text/plain;charset=UTF-8", forHTTPHeaderField: "Content-Type")
        request.setHeaders(headers)
        request.httpBody = data
        let (_, response) = try await URLSession.shared.data(for: request)
        guard let http = response as? HTTPURLResponse, http.statusCode == 200 else {
            throw SignalRError.connectionFailed(
                "Long polling send failed: HTTP \((response as? HTTPURLResponse)?.statusCode ?? 0)")
        }
    }

    func receive() async throws -> Data {
        guard let url, let session = pollSession, active else { throw SignalRError.disconnected }
        var request = URLRequest(url: url)
        request.setHeaders(headers)
        let (data, response) = try await session.data(for: request)
        guard let http = response as? HTTPURLResponse else { throw SignalRError.disconnected }

        if http.statusCode == 204 {
            // 204 No Content = server closed the connection
            active = false
            throw SignalRError.disconnected
        }
        guard http.statusCode == 200 else {
            throw SignalRError.connectionFailed("Long polling: HTTP \(http.statusCode)")
        }
        return data
    }

    func close() async {
        active = false
        // DELETE signals the server to release the connection
        if let url {
            var request = URLRequest(url: url)
            request.httpMethod = "DELETE"
            request.setHeaders(headers)
            _ = try? await URLSession.shared.data(for: request)
        }
        pollSession?.invalidateAndCancel()
        pollSession = nil
        url = nil
    }
}

// MARK: - Factory

enum TransportFactory {
    static func create(for type: TransportType, useBinaryFrames: Bool = false) -> (any SignalRTransport)? {
        switch type {
        case .webSockets:
            return WebSocketTransport(useBinaryFrames: useBinaryFrames)
        case .serverSentEvents:
            if #available(macOS 12.0, iOS 15.0, tvOS 15.0, watchOS 8.0, *) {
                return SSETransport()
            }
            return nil
        case .longPolling:
            return LongPollingTransport()
        }
    }

    /// The `Authorization` header value for a connection token: a value without a space is a bearer
    /// token, one with a space carries its own scheme.
    static func authorizationHeader(for token: String) -> String {
        token.contains(" ") ? token : "Bearer \(token)"
    }

    /// Build the transport URL from the base hub URL and connection token.
    /// - Parameter accessToken: travels as the `access_token` query item. Only passed for
    ///   `TransportCredential.query`; by default the token travels as a header instead. The server
    ///   side of the query convention is `UseSignalARRRAccessTokenValidation`, or JwtBearer's
    ///   `OnMessageReceived`.
    static func transportURL(
        base: String, connectionToken: String, type: TransportType, accessToken: String? = nil
    ) -> URL? {
        // Build via URLComponents so an existing query string on the hub URL is preserved and the
        // `id` connection token is appended as a proper query item (string concatenation produced
        // ".../hub?user=x?id=..." for a hub URL that already carried a query). URLComponents also
        // percent-encodes the token value for us.
        guard var components = URLComponents(string: base) else { return nil }
        if type == .webSockets {
            if components.scheme == "http" { components.scheme = "ws" }
            else if components.scheme == "https" { components.scheme = "wss" }
        }
        // Percent-encoded items keep the hub URL's own encoding (see `negotiate`).
        var queryItems = components.percentEncodedQueryItems ?? []
        queryItems.append(.percentEncoded(name: "id", value: connectionToken))
        if let accessToken, !accessToken.isEmpty {
            queryItems.append(.percentEncoded(name: "access_token", value: accessToken))
        }
        components.percentEncodedQueryItems = queryItems
        return components.url
    }
}

extension URLRequest {
    /// Sets every header of `headers` on the request.
    mutating func setHeaders(_ headers: [String: String]) {
        for (name, value) in headers { setValue(value, forHTTPHeaderField: name) }
    }
}