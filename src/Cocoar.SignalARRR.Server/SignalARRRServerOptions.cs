using System;
using System.Collections.Generic;
using System.Reflection;
using System.Security.Cryptography.X509Certificates;

namespace Cocoar.SignalARRR.Server {
    public class SignalARRRServerOptions {

        public List<Assembly> AssembliesContainingServerMethods { get; } = new List<Assembly>()
        {
            Assembly.GetEntryAssembly()!
        };

        public List<Type> PreBuiltClientMethods { get; } = new List<Type>();

        /// <summary>
        /// Duration for which a client's authentication result is cached after successful validation.
        /// Default: 3 minutes. Set to TimeSpan.Zero to disable caching (re-authenticate on every call).
        /// </summary>
        public TimeSpan AuthCacheDuration { get; set; } = TimeSpan.FromMinutes(3);

        /// <summary>
        /// Authentication schemes to treat as bound to the connection, in addition to the built-in
        /// set (Negotiate, NTLM, Kerberos, Windows, Certificate). Empty by default.
        /// </summary>
        /// <remarks>
        /// A connection-bound credential is revalidated server-side when the auth cache expires, and
        /// the client is never challenged for a token. That is only sound when the credential really
        /// does live as long as the connection, because revalidation can do no more than ask the
        /// cached principal — plus the expiry stated on its ticket, which is always enforced.
        /// <para>
        /// <c>"Cookies"</c> is the case this exists for. A cookie is genuinely established at
        /// connection time and there is no per-message credential to send, but SignalARRR cannot
        /// tell it apart from a bearer identity by inspection, and assuming the wrong one is how a
        /// bearer token escaped its own expiry in an earlier version. So it is your declaration to
        /// make, not ours to guess: adding a scheme here says its lifetime is the connection's.
        /// </para>
        /// <para>
        /// Register an <see cref="ITransportAuthRevalidationService"/> to check more than the ticket
        /// expiry — a session store lookup, for instance.
        /// </para>
        /// </remarks>
        public List<string> ConnectionBoundSchemes { get; } = new List<string>();

        /// <summary>
        /// Whether to check certificate revocation (CRL/OCSP) during transport-level auth revalidation.
        /// Default: true.
        /// </summary>
        public bool ValidateCertificateRevocation { get; set; } = true;

        /// <summary>
        /// The X509 revocation mode used when checking client certificates.
        /// Default: Online (queries CRL/OCSP endpoints).
        /// </summary>
        public X509RevocationMode CertificateRevocationMode { get; set; } = X509RevocationMode.Online;

        /// <summary>
        /// Optional custom certificate validation callback. When set, this is called instead of
        /// the default X509Chain check during transport-level cert revalidation.
        /// Return true if the certificate is still valid.
        /// </summary>
        public Func<X509Certificate2, bool>? CustomCertificateValidator { get; set; }

        /// <summary>
        /// How long a server method with a <see cref="System.IO.Stream"/> parameter waits for the
        /// client to actually upload it. Default: 2 minutes.
        /// </summary>
        /// <remarks>
        /// There was previously no timeout at all, and on the non-streaming invoke path not even a
        /// cancellation token. A client could request an upload slot, invoke the method and simply
        /// never upload — parking the invocation indefinitely. Repeated, that exhausts the thread
        /// pool and the server stops answering anyone.
        /// </remarks>
        public TimeSpan StreamUploadTimeout { get; set; } = TimeSpan.FromMinutes(2);

        /// <summary>
        /// Maximum accepted size of a client-to-server stream upload, in bytes. Default: 100 MB.
        /// Set to 0 to disable the limit.
        /// </summary>
        /// <remarks>
        /// Uploads are buffered in memory so they can outlive the HTTP request, so an unbounded body
        /// is an unbounded allocation.
        /// </remarks>
        public long MaxUploadSizeBytes { get; set; } = 100L * 1024 * 1024;

        /// <summary>
        /// How long an unused upload slot is kept before it is swept. Default: 10 minutes.
        /// </summary>
        public TimeSpan UploadSlotExpiration { get; set; } = TimeSpan.FromMinutes(10);

        /// <summary>
        /// How many unused upload slots one connection may hold at a time. Default: 32.
        /// Set to 0 to remove the limit.
        /// </summary>
        /// <remarks>
        /// Requesting a slot is an ordinary hub call, and each one pins a dictionary entry and a
        /// <c>TaskCompletionSource</c> for <see cref="UploadSlotExpiration"/> whether or not anything
        /// is ever uploaded — so without a cap one client in a loop can grow server memory until the
        /// sweep catches up, which it will not while the loop runs. The default is well above what a
        /// client needs (slots are consumed as soon as the upload completes) and well below what an
        /// abusive one wants. A client that hits it gets
        /// <see cref="Common.HARRRErrorCodes.UploadSlotLimitReached"/>.
        /// </remarks>
        public int MaxUploadSlotsPerConnection { get; set; } = 32;

        /// <summary>
        /// Maximum instance identities retained per registry, separately for authenticated and
        /// anonymous clients. Default: 100,000 per pool. Existing owners can always reconnect.
        /// New identities beyond the limit keep ordinary connection-bound access.
        /// </summary>
        public int MaxTrackedClientInstances { get; set; } = 100_000;

        /// <summary>The overall deadline of a durable call, including time spent offline.</summary>
        public TimeSpan DurableCallTimeout { get; set; } = TimeSpan.FromHours(1);

        /// <summary>The maximum number of durable calls retained for each client instance.</summary>
        public int MaxDurableCallsPerInstance { get; set; } = 1000;

        /// <summary>
        /// Whether client IP addresses appear in log messages. Default: false — an IP address is
        /// personal data under most privacy regimes, so logging it is a deliberate decision, not a
        /// side effect of enabling debug logging.
        /// </summary>
        public bool LogClientIpAddresses { get; set; }

        /// <summary>
        /// How long a client-to-server stream may exist without ever being consumed before it is
        /// reaped. Default: 10 minutes. Streams that are actually being read are never reaped.
        /// </summary>
        public TimeSpan StreamIdleTimeout { get; set; } = TimeSpan.FromMinutes(10);

        /// <summary>
        /// Exception types of the application whose message reaches the client, each with the
        /// error code it travels under. Empty by default. Filled with
        /// <see cref="SignalARRRServerOptionsBuilder.ExposeException{TException}"/>.
        /// </summary>
        /// <remarks>
        /// An exception the pipeline does not recognize reaches the client as
        /// <see cref="Common.HARRRErrorCodes.Internal"/>, its message withheld (see
        /// <see cref="HARRRException"/>). A type listed here, or derived from one, travels instead
        /// with its code, its type name and its own message; the messages of its inner exceptions
        /// stay withheld. The nearest listed base type decides the code. An
        /// <see cref="AggregateException"/> is never exposed: its message repeats those of the
        /// exceptions it holds.
        /// </remarks>
        public IReadOnlyDictionary<Type, string> ExposedExceptions => _exposedExceptions;

        private readonly Dictionary<Type, string> _exposedExceptions = new Dictionary<Type, string>();

        internal void ExposeException(Type exceptionType, string code) => _exposedExceptions[exceptionType] = code;

        /// <summary>The code <paramref name="exception"/> travels under, or null when it is not exposed.</summary>
        internal string? ExposedCodeFor(Exception exception) {
            if (_exposedExceptions.Count == 0 || exception is AggregateException) return null;
            for (var type = exception.GetType(); type != null; type = type.BaseType) {
                if (_exposedExceptions.TryGetValue(type, out var code)) return code;
            }
            return null;
        }

    }

    public class SignalARRRServerOptionsBuilder {
        private SignalARRRServerOptions _options = new SignalARRRServerOptions();

        public SignalARRRServerOptionsBuilder AddServerMethodsFrom(params Assembly[] assemblies) {
            foreach (var assembly in assemblies) {
                if (!_options.AssembliesContainingServerMethods.Contains(assembly))
                    _options.AssembliesContainingServerMethods.Add(assembly);
            }

            return this;
        }

        public SignalARRRServerOptionsBuilder PreBuiltClientMethods<T>() {
            if (!_options.PreBuiltClientMethods.Contains(typeof(T))) {
                _options.PreBuiltClientMethods.Add(typeof(T));
            }

            return this;
        }

        /// <summary>
        /// Set the duration for which authentication results are cached per client.
        /// Default: 3 minutes.
        /// </summary>
        public SignalARRRServerOptionsBuilder WithAuthCacheDuration(TimeSpan duration) {
            _options.AuthCacheDuration = duration;
            return this;
        }

        /// <summary>
        /// Lets exceptions of type <typeparamref name="TException"/>, and of the types derived from
        /// it, reach the client with <paramref name="code"/> and their own message, instead of the
        /// withheld <see cref="Common.HARRRErrorCodes.Internal"/> error. For an exception type of
        /// the application whose message is meant for the caller, so that server methods need not
        /// catch it and throw a <see cref="HARRRException"/> instead. See
        /// <see cref="SignalARRRServerOptions.ExposedExceptions"/>.
        /// </summary>
        /// <param name="code">The error code it travels under, in lower_snake_case; not one of the
        /// codes in <see cref="Common.HARRRErrorCodes"/>.</param>
        public SignalARRRServerOptionsBuilder ExposeException<TException>(string code) where TException : Exception {
            if (string.IsNullOrWhiteSpace(code)) throw new ArgumentException("The error code must not be empty.", nameof(code));
            if (code == Common.HARRRErrorCodes.Internal || Common.HARRRErrorCodes.Normalize(code) != Common.HARRRErrorCodes.Internal)
                throw new ArgumentException($"'{code}' is an error code of SignalARRR itself; choose a code of the application.", nameof(code));
            if (typeof(AggregateException).IsAssignableFrom(typeof(TException)))
                throw new ArgumentException("An AggregateException cannot be exposed: its message repeats those of the exceptions it holds.", nameof(TException));
            _options.ExposeException(typeof(TException), code);
            return this;
        }

        /// <summary>
        /// Declares authentication schemes whose credential is bound to the connection — a cookie,
        /// typically — so SignalARRR re-validates them server-side when the auth cache lapses
        /// instead of asking the client for a per-message credential it does not have. Adds to
        /// <see cref="SignalARRRServerOptions.ConnectionBoundSchemes"/>; see there for the details.
        /// </summary>
        public SignalARRRServerOptionsBuilder WithConnectionBoundSchemes(params string[] schemes) {
            if (schemes == null) throw new ArgumentNullException(nameof(schemes));
            foreach (var scheme in schemes) {
                if (string.IsNullOrWhiteSpace(scheme)) throw new ArgumentException("A scheme name must not be empty.", nameof(schemes));
                if (!_options.ConnectionBoundSchemes.Contains(scheme)) _options.ConnectionBoundSchemes.Add(scheme);
            }
            return this;
        }

        /// <summary>
        /// Enable or disable certificate revocation checking during transport-level auth revalidation.
        /// Default: true.
        /// </summary>
        public SignalARRRServerOptionsBuilder WithCertificateRevocationCheck(bool enabled) {
            _options.ValidateCertificateRevocation = enabled;
            return this;
        }

        /// <summary>
        /// Set the X509 revocation mode for certificate checking.
        /// Default: Online.
        /// </summary>
        public SignalARRRServerOptionsBuilder WithCertificateRevocationMode(X509RevocationMode mode) {
            _options.CertificateRevocationMode = mode;
            return this;
        }

        /// <summary>
        /// Set a custom certificate validation callback. When set, this replaces the default
        /// X509Chain-based revocation check. Return true if the certificate is valid.
        /// </summary>
        public SignalARRRServerOptionsBuilder WithCustomCertificateValidator(Func<X509Certificate2, bool> validator) {
            _options.CustomCertificateValidator = validator;
            return this;
        }

        /// <summary>
        /// Opt in to client IP addresses in log messages. Default: off — an IP address is
        /// personal data.
        /// </summary>
        public SignalARRRServerOptionsBuilder WithClientIpLogging(bool enabled = true) {
            _options.LogClientIpAddresses = enabled;
            return this;
        }

        /// <summary>
        /// Set how long a never-consumed client-to-server stream may exist before it is reaped.
        /// Default: 10 minutes.
        /// </summary>
        public SignalARRRServerOptionsBuilder WithStreamIdleTimeout(TimeSpan timeout) {
            _options.StreamIdleTimeout = timeout;
            return this;
        }

        /// <summary>
        /// Set how long a server method waits for a client to upload a <see cref="System.IO.Stream"/>
        /// parameter. Default: 2 minutes.
        /// </summary>
        public SignalARRRServerOptionsBuilder WithStreamUploadTimeout(TimeSpan timeout) {
            _options.StreamUploadTimeout = timeout;
            return this;
        }

        /// <summary>
        /// Set the maximum accepted upload size in bytes. Default: 100 MB. Use 0 to disable.
        /// </summary>
        public SignalARRRServerOptionsBuilder WithMaxUploadSize(long bytes) {
            _options.MaxUploadSizeBytes = bytes;
            return this;
        }

        /// <summary>
        /// Set how long an unused upload slot is kept before being swept. Default: 10 minutes.
        /// </summary>
        public SignalARRRServerOptionsBuilder WithUploadSlotExpiration(TimeSpan expiration) {
            _options.UploadSlotExpiration = expiration;
            return this;
        }

        /// <summary>
        /// Set how many unused upload slots one connection may hold. Default: 32. Use 0 to disable.
        /// </summary>
        /// <summary>Sets the instance admission limit. Zero disables new claims.</summary>
        public SignalARRRServerOptionsBuilder WithMaxTrackedClientInstances(int maxInstances) {
            ArgumentOutOfRangeException.ThrowIfNegative(maxInstances);
            _options.MaxTrackedClientInstances = maxInstances;
            return this;
        }

        public SignalARRRServerOptionsBuilder WithDurableCallTimeout(TimeSpan timeout) {
            if (timeout <= TimeSpan.Zero || timeout.TotalMilliseconds > int.MaxValue) {
                throw new ArgumentOutOfRangeException(nameof(timeout));
            }
            _options.DurableCallTimeout = timeout;
            return this;
        }

        public SignalARRRServerOptionsBuilder WithMaxDurableCallsPerInstance(int maxCalls) {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCalls);
            _options.MaxDurableCallsPerInstance = maxCalls;
            return this;
        }

        public SignalARRRServerOptionsBuilder WithMaxUploadSlotsPerConnection(int maxSlots) {
            _options.MaxUploadSlotsPerConnection = maxSlots;
            return this;
        }

        public static implicit operator SignalARRRServerOptions(SignalARRRServerOptionsBuilder builder) {
            return builder._options;
        }
    }
}
