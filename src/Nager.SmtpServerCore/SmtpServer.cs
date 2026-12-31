using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.Net;
using Nager.SmtpServerCore.Protocol;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore
{
    /// <summary>
    /// Smtp Server
    /// </summary>
    public class SmtpServer : IDisposable, ISmtpSessionEvents
    {
        /// <summary>
        /// Raised when a session has been created.
        /// </summary>
        public event EventHandler<SessionEventArgs>? SessionCreated;

        /// <summary>
        /// Raised when a session has completed.
        /// </summary>
        public event EventHandler<SessionEventArgs>? SessionCompleted;

        /// <summary>
        /// Raised when a session has faulted. It is also raised when a connection could not be accepted: the context is then the one
        /// of a session that never had a client, it has no remote endpoint and no <see cref="SessionCreated"/> has been raised for it.
        /// </summary>
        public event EventHandler<SessionFaultedEventArgs>? SessionFaulted;

        /// <summary>
        /// Raised when a session has been cancelled through the cancellation token.
        /// </summary>
        public event EventHandler<SessionEventArgs>? SessionCancelled;

        readonly SmtpServerOptions _options;
        readonly ServiceSource _serviceSource;
        readonly SmtpSessionManager _sessionManager;
        readonly ClientLimiter _clientLimiter;
        int _refusalsInProgress;
        static readonly TimeSpan MinAcceptRetryDelay = TimeSpan.FromMilliseconds(10);
        static readonly TimeSpan MaxAcceptRetryDelay = TimeSpan.FromSeconds(1);

        /// <summary>
        /// The number of clients that are told at the same time why they are not served, the others are refused without a word.
        /// </summary>
        const int MaxRefusalsInProgress = 64;

        // 421: the client may come back later
        static readonly SmtpResponse TooManyConnections = new SmtpResponse(SmtpReplyCode.ServiceUnavailable, "too many connections from your address");
        static readonly SmtpResponse TooManyAuthenticationFailures = new SmtpResponse(SmtpReplyCode.ServiceUnavailable, "too many failed authentication attempts from your address");

        readonly CancellationTokenSource _shutdownTokenSource = new CancellationTokenSource();
        readonly CancellationTokenSource _sessionTokenSource = new CancellationTokenSource();

        // The tokens are taken once. A source that has been disposed cannot be asked for its token, and a server that is
        // disposed while it starts still has to close the endpoints that it has opened.
        readonly CancellationToken _listenerToken;
        readonly CancellationToken _sessionToken;

        // guards the three fields below, whether the server starts or stops is decided by one of the two and seen by the other
        readonly Lock _gate = new Lock();
        Task? _completion;
        bool _started;
        bool _stopRequested;

        // Whoever awaits the task goes on somewhere else, not inside the stop of the server: code that waits there
        // for the server to stop would wait for itself.
        TaskCompletionSource<bool> _shutdownTask = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        bool _disposed;

        /// <summary>
        /// Creates a server that works with the given services.
        /// </summary>
        /// <param name="options">The SMTP server options.</param>
        /// <param name="services">The services of the application, the message store is required.</param>
        public SmtpServer(SmtpServerOptions options, SmtpServerServices services)
            : this(options, ServiceSource.From(services ?? throw new ArgumentNullException(nameof(services))))
        {
        }

        /// <summary>
        /// Creates a server that takes its services from a service provider: <see cref="Storage.IMessageStore"/> (required),
        /// <see cref="Storage.IMailboxFilter"/>, <see cref="Authentication.IUserAuthenticator"/>, <see cref="Protocol.ISmtpCommandFactory"/>
        /// and <see cref="IEndpointListenerFactory"/>. With a provider that supports scopes, every session gets a scope of its own.
        /// </summary>
        /// <param name="options">The SMTP server options.</param>
        /// <param name="serviceProvider">The service provider of the application.</param>
        public SmtpServer(SmtpServerOptions options, IServiceProvider serviceProvider)
            : this(options, ServiceSource.From(serviceProvider ?? throw new ArgumentNullException(nameof(serviceProvider))))
        {
        }

        SmtpServer(SmtpServerOptions options, ServiceSource serviceSource)
        {
            ArgumentNullException.ThrowIfNull(options);

            if (options.MaxConcurrentSessions <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrentSessions must be greater than zero.");
            }

            _options = options;
            _serviceSource = serviceSource;
            _sessionManager = new SmtpSessionManager(this, options.MaxConcurrentSessions);
            _clientLimiter = new ClientLimiter(options, serviceSource.TimeProvider);
            _listenerToken = _shutdownTokenSource.Token;
            _sessionToken = _sessionTokenSource.Token;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        /// <inheritdoc/>
        protected virtual void Dispose(bool disposing)
        {
            if (_disposed) return;

            _disposed = true;

            if (disposing)
            {
                Cancel();

                _sessionManager.Dispose();
                _shutdownTokenSource.Dispose();
                _sessionTokenSource.Dispose();
            }
        }

        /// <summary>
        /// Raises the SessionCreated Event.
        /// </summary>
        /// <param name="args">The event data.</param>
        protected internal virtual void OnSessionCreated(SessionEventArgs args)
        {
            SessionCreated?.Invoke(this, args);
        }

        /// <summary>
        /// Raises the SessionCompleted Event.
        /// </summary>
        /// <param name="args">The event data.</param>
        protected internal virtual void OnSessionCompleted(SessionEventArgs args)
        {
            SessionCompleted?.Invoke(this, args);
        }

        /// <summary>
        /// Raises the SessionCompleted Event.
        /// </summary>
        /// <param name="args">The event data.</param>
        protected internal virtual void OnSessionFaulted(SessionFaultedEventArgs args)
        {
            SessionFaulted?.Invoke(this, args);
        }

        /// <summary>
        /// Raises the SessionCancelled Event.
        /// </summary>
        /// <param name="args">The event data.</param>
        protected internal virtual void OnSessionCancelled(SessionEventArgs args)
        {
            SessionCancelled?.Invoke(this, args);
        }

        /// <inheritdoc />
        /// <summary>
        /// The number of sessions that the server still holds something for, see <see cref="SmtpSessionManager.SessionCount"/>.
        /// </summary>
        internal int SessionCount => _sessionManager.SessionCount;

        void ISmtpSessionEvents.SessionCreated(SessionEventArgs args) => OnSessionCreated(args);

        /// <inheritdoc />
        void ISmtpSessionEvents.SessionCompleted(SessionEventArgs args) => OnSessionCompleted(args);

        /// <inheritdoc />
        void ISmtpSessionEvents.SessionFaulted(SessionFaultedEventArgs args) => OnSessionFaulted(args);

        /// <inheritdoc />
        void ISmtpSessionEvents.SessionCancelled(SessionEventArgs args) => OnSessionCancelled(args);

        /// <summary>
        /// Runs the SMTP server until it is stopped: it starts listening and completes when the server has stopped listening and all sessions have ended.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token, when it is cancelled the server stops listening and the active sessions are cancelled.</param>
        /// <returns>A task that completes when the server has stopped listening and all sessions have ended.</returns>
        /// <exception cref="InvalidOperationException">The options are not valid, a required service is missing or the server has already been started.</exception>
        /// <remarks>
        /// The task fails when one of the endpoints cannot be opened, e.g. because its port is already in use.
        /// A server that has been stopped before it could start has nothing to run, the task completes at once.
        /// </remarks>
        public async Task RunAsync(CancellationToken cancellationToken = default)
        {
            var completion = Start();
            if (completion == null)
            {
                return;
            }

            using var registration = cancellationToken.UnsafeRegister(static state => ((SmtpServer)state!).Cancel(), this);

            await completion.ConfigureAwait(false);
        }

        /// <summary>
        /// Starts the SMTP server. The task completes when the server listens on all of its endpoints, the server then runs
        /// until <see cref="StopAsync"/>, <see cref="Shutdown"/> or <see cref="Dispose()"/> is called.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token for the start. Cancelling it after the server has been started does not stop the server.</param>
        /// <returns>A task that completes when the server listens on all of its endpoints.</returns>
        /// <exception cref="InvalidOperationException">The options are not valid, a required service is missing, the server has already been started
        /// or it has been stopped: stopping is final whenever it comes, a server that has been stopped before it has been started does not start.</exception>
        /// <remarks>The task fails when one of the endpoints cannot be opened, e.g. because its port is already in use.</remarks>
        public Task StartAsync(CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled(cancellationToken);
            }

            try
            {
                return Start() == null
                    ? Task.FromException(new InvalidOperationException("The server has been stopped, it cannot be started."))
                    : Task.CompletedTask;
            }
            catch (Exception exception)
            {
                return Task.FromException(exception);
            }
        }

        /// <summary>
        /// Stops the SMTP server. It stops listening at once, the active sessions can finish until the token is cancelled.
        /// </summary>
        /// <param name="cancellationToken">When it is cancelled the sessions that are still active are cancelled, the time until then is the time the clients get to finish.</param>
        /// <returns>A task that completes when the server has stopped listening and all sessions have ended.</returns>
        /// <remarks>
        /// Stopping is final whenever it comes. A server that is stopped while it starts stops when it has started,
        /// one that is stopped before it has been started does not start any more.
        /// </remarks>
        public async Task StopAsync(CancellationToken cancellationToken = default)
        {
            StopListening();

            Task? completion;

            lock (_gate)
            {
                completion = _completion;
            }

            if (completion == null)
            {
                // a server that has not been started has nothing to wait for
                return;
            }

            using var registration = cancellationToken.UnsafeRegister(static state => ((SmtpServer)state!).Cancel(), this);

            await completion.ConfigureAwait(false);
        }

        /// <summary>
        /// Opens the endpoints and starts to accept connections.
        /// </summary>
        /// <returns>A task that completes when the server has stopped listening and all sessions have ended,
        /// null when the server has been stopped before and does not start.</returns>
        Task? Start()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            try
            {
                ValidateOptions();
                _serviceSource.Validate();
            }
            catch
            {
                lock (_gate)
                {
                    if (_started == false)
                    {
                        // the server could not be started, whoever waits for its shutdown is told
                        _shutdownTask.TrySetResult(true);
                    }
                }

                throw;
            }

            TaskCompletionSource stopped;

            lock (_gate)
            {
                if (_started)
                {
                    throw new InvalidOperationException("The server has already been started.");
                }

                if (_stopRequested)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);

                    return null;
                }

                _started = true;

                if (_shutdownTask.Task.IsCompleted)
                {
                    // an earlier start failed, this one has its own shutdown to report
                    _shutdownTask = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }

                // From here on there is something to stop. A stop that comes while the endpoints are opened finds this task and
                // waits for it, it is not taken for the stop of a server that has not been started.
                stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                _completion = stopped.Task;
            }

            var endpointListeners = new List<KeyValuePair<EndpointDefinition, IEndpointListener>>();

            try
            {
                // every endpoint is opened before the first connection is accepted, so the caller gets to know when one of them is not available
                foreach (var endpointDefinition in _options.Endpoints)
                {
                    endpointListeners.Add(new KeyValuePair<EndpointDefinition, IEndpointListener>(endpointDefinition, _serviceSource.EndpointListenerFactory.CreateListener(endpointDefinition)));
                }
            }
            catch
            {
                // why the server could not be started is what the caller gets to know, not what went wrong while that was cleaned up
                Close(endpointListeners, null);

                // the server does not listen, and it can be started again when the endpoint is available
                lock (_gate)
                {
                    _completion = null;
                    _started = false;
                    _shutdownTask.TrySetResult(true);
                }

                stopped.TrySetResult();

                throw;
            }

            foreach (var endpointDefinition in _options.Endpoints)
            {
                _serviceSource.Telemetry.ServerListening(endpointDefinition.Endpoint, endpointDefinition.IsSecure);
            }

            // The loops that accept the connections, and with them the sessions, do not belong to the code that happened to start the
            // server: not to its activity, every session of the server would be a part of that one trace for good, and not to its
            // AsyncLocal values. The endpoints are open, a client that connects before the loops run waits in the queue of the system.
            if (ExecutionContext.IsFlowSuppressed())
            {
                _ = Task.Run(() => ListenAsync(endpointListeners, stopped));
            }
            else
            {
                using (ExecutionContext.SuppressFlow())
                {
                    _ = Task.Run(() => ListenAsync(endpointListeners, stopped));
                }
            }

            return stopped.Task;
        }

        /// <summary>
        /// Accepts the connections of the endpoints until the server is stopped.
        /// </summary>
        /// <param name="endpointListeners">The listeners of the endpoints.</param>
        /// <param name="stopped">Completed when the server has stopped listening and all sessions have ended.</param>
        /// <returns>A task which performs the operation.</returns>
        async Task ListenAsync(List<KeyValuePair<EndpointDefinition, IEndpointListener>> endpointListeners, TaskCompletionSource stopped)
        {
            var failures = new List<Exception>();

            try
            {
                try
                {
                    // The listeners are stopped by Shutdown and StopAsync, the active sessions can finish.
                    // The sessions are cancelled by the token of RunAsync or StopAsync, or when the server is disposed.
                    var tasks = endpointListeners.Select(e => ListenAsync(e.Key, e.Value, _listenerToken, _sessionToken));

                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    failures.Add(exception);
                }

                // The server stops completely, whatever fails on the way: every endpoint is closed, the shutdown is reported and the sessions
                // are waited for. What failed, e.g. a handler of the application for the EndpointStopped event, is reported afterwards.
                Close(endpointListeners, failures);

                ShutdownSource.TrySetResult(true);
                _serviceSource.Telemetry.ServerStoppedListening();

                await _sessionManager.WaitAsync().ConfigureAwait(false);

                _serviceSource.Telemetry.ServerStopped();
            }
            catch (Exception exception)
            {
                failures.Add(exception);
            }

            switch (failures.Count)
            {
                case 0:
                    stopped.TrySetResult();
                    break;

                case 1:
                    stopped.TrySetException(failures[0]);
                    break;

                default:
                    stopped.TrySetException(new AggregateException(failures));
                    break;
            }
        }

        /// <summary>
        /// Closes the endpoints, each of them whatever happens to the others.
        /// </summary>
        /// <param name="endpointListeners">The listeners of the endpoints.</param>
        /// <param name="failures">Takes the exceptions of the listeners and of the handlers of the application that failed.</param>
        static void Close(List<KeyValuePair<EndpointDefinition, IEndpointListener>> endpointListeners, List<Exception>? failures)
        {
            foreach (var endpointListener in endpointListeners)
            {
                try
                {
                    endpointListener.Value.Dispose();
                }
                catch (Exception exception)
                {
                    failures?.Add(exception);
                }
            }
        }

        /// <summary>
        /// Stops the listeners and cancels the active sessions.
        /// </summary>
        void Cancel()
        {
            StopListening();

            try
            {
                _sessionTokenSource.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        /// <summary>
        /// Stops the listeners, a server that has been disposed has already stopped them.
        /// </summary>
        void StopListening()
        {
            lock (_gate)
            {
                // a start that has not opened its endpoints yet finds the task of this server and is stopped by the token,
                // one that comes later finds this
                _stopRequested = true;

                if (_started == false)
                {
                    // The server does not listen and never will: it is shut down, whoever waits for that is told.
                    // The shutdown of a server that has been started is reported when its endpoints have been closed.
                    _shutdownTask.TrySetResult(true);
                }
            }

            try
            {
                _shutdownTokenSource.Cancel();
            }
            catch (ObjectDisposedException)
            {
            }
        }

        /// <summary>
        /// Verifies the options that cannot be verified when they are built, an endpoint definition can be an own implementation.
        /// </summary>
        void ValidateOptions()
        {
            if (_options.Endpoints == null || _options.Endpoints.Count == 0)
            {
                // the server would complete at once without listening on any port
                throw new InvalidOperationException("No endpoint has been configured, use the Port or Endpoint method of the SmtpServerOptionsBuilder.");
            }

            if (_options.MaxRetryCount <= 0 || TimeoutValidator.IsValid(_options.CommandWaitTimeout) == false)
            {
                throw new InvalidOperationException("MaxRetryCount and CommandWaitTimeout must be greater than zero.");
            }

            foreach (var endpoint in _options.Endpoints)
            {
                if (endpoint.Endpoint == null)
                {
                    throw new InvalidOperationException("An endpoint has no address to listen on, use the Port or Endpoint method of the EndpointDefinitionBuilder.");
                }

                if (endpoint.IsSecure && endpoint.CertificateFactory == null)
                {
                    throw new InvalidOperationException($"The endpoint {endpoint.Endpoint} is secure but has no certificate.");
                }

                if (TimeoutValidator.IsValid(endpoint.SessionTimeout) == false)
                {
                    throw new InvalidOperationException($"The session timeout of the endpoint {endpoint.Endpoint} must be greater than zero.");
                }
            }
        }

        /// <summary>
        /// Shutdown the server and allow any active sessions to finish.
        /// The server stops listening, <see cref="ShutdownTask"/> completes when it has. The task returned by <see cref="RunAsync"/>
        /// completes when the last session has ended. Cancel the token that has been passed to <see cref="RunAsync"/> to end the sessions as well,
        /// or use <see cref="StopAsync"/>, which also waits for the sessions.
        /// </summary>
        /// <remarks>
        /// Like <see cref="StopAsync"/> it is final: a server that is shut down before it has been started does not start any more.
        /// A server that has been disposed is shut down already.
        /// </remarks>
        public void Shutdown()
        {
            StopListening();
        }

        /// <summary>
        /// Listen for SMTP traffic on the given endpoint.
        /// </summary>
        /// <param name="endpointDefinition">The definition of the endpoint to listen on.</param>
        /// <param name="endpointListener">The listener of the endpoint.</param>
        /// <param name="listenerToken">The cancellation token that stops the listener.</param>
        /// <param name="sessionToken">The cancellation token that cancels the sessions.</param>
        /// <returns>A task which performs the operation.</returns>
        async Task ListenAsync(EndpointDefinition endpointDefinition, IEndpointListener endpointListener, CancellationToken listenerToken, CancellationToken sessionToken)
        {
            var retryDelay = TimeSpan.Zero;

            while (listenerToken.IsCancellationRequested == false)
            {
                var sessionContext = new SmtpSessionContext(_serviceSource, _options, endpointDefinition);

                try
                {
                    // A connection is only accepted when a session can be started for it. Until then it waits in the queue of the operating
                    // system, which has a limited length. Otherwise the server would hold a connection for every client that is waiting.
                    // With several endpoints, each of them can have accepted one connection when another endpoint takes the last slot.
                    // Such a connection waits for its slot in the session manager.
                    await _sessionManager.WaitForFreeSlotAsync(listenerToken).ConfigureAwait(false);

                    // wait for a client connection
                    sessionContext.Pipe = await endpointListener.GetPipeAsync(sessionContext, listenerToken).ConfigureAwait(false);

                    retryDelay = TimeSpan.Zero;
                }
                catch (OperationCanceledException) when (listenerToken.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    // an error that does not go away, e.g. when the process cannot open any more connections, must not keep a processor busy
                    retryDelay = retryDelay == TimeSpan.Zero
                        ? MinAcceptRetryDelay
                        : TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, MaxAcceptRetryDelay.Ticks));

                    _serviceSource.Telemetry.AcceptFailed(endpointDefinition.Endpoint, retryDelay, ex);

                    try
                    {
                        // the application is told with a session that never had a connection, there is no client to ask the context for
                        OnSessionFaulted(new SessionFaultedEventArgs(sessionContext, ex));
                    }
                    catch (Exception handlerException)
                    {
                        // a handler of the application that fails must not end the loop: the endpoint would stay open and never accept again
                        _serviceSource.Telemetry.EventHandlerFailed(sessionContext, nameof(SessionFaulted), handlerException);
                    }

                    try
                    {
                        await Task.Delay(retryDelay, _serviceSource.TimeProvider, listenerToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { }

                    continue;
                }

                if (sessionContext.Pipe != null)
                {
                    var refusal = _clientLimiter.TryAdmit(sessionContext.RemoteAddress, out var admission, out var refused);

                    if (refusal == ClientRefusal.None)
                    {
                        sessionContext.Client = admission;

                        _sessionManager.Run(sessionContext, sessionToken);
                    }
                    else
                    {
                        Refuse(sessionContext, refusal, refused);
                    }
                }
            }
        }

        /// <summary>
        /// Closes the connection of a client that is not served at the moment. It never becomes a session:
        /// it does not take a session slot and the application is not told about it.
        /// </summary>
        /// <param name="sessionContext">The context with the connection of the client.</param>
        /// <param name="refusal">The reason why the client is not served.</param>
        /// <param name="refused">What there is to report about the client.</param>
        void Refuse(SmtpSessionContext sessionContext, ClientRefusal refusal, RefusedClient refused)
        {
            _serviceSource.Telemetry.ConnectionRefused(sessionContext, refusal, refused);

            // On a secure endpoint the client waits for the handshake, and the handshake is the most expensive part of a session:
            // a client that is refused does not get the server to do it. Whoever floods the server is not told either.
            if (sessionContext.EndpointDefinition.IsSecure || Interlocked.Increment(ref _refusalsInProgress) > MaxRefusalsInProgress)
            {
                if (sessionContext.EndpointDefinition.IsSecure == false)
                {
                    Interlocked.Decrement(ref _refusalsInProgress);
                }

                Close(sessionContext);

                return;
            }

            var response = refusal == ClientRefusal.Locked ? TooManyAuthenticationFailures : TooManyConnections;

            // The loop that accepts the connections does not wait for a client that does not read what it is told.
            _ = RefuseAsync(sessionContext, response);
        }

        async Task RefuseAsync(SmtpSessionContext sessionContext, SmtpResponse response)
        {
            try
            {
                // it gives the client a moment to read the reply and does not fail
                await SmtpSession.WriteFarewellAsync(sessionContext, response).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _refusalsInProgress);

                Close(sessionContext);
            }
        }

        static void Close(SmtpSessionContext sessionContext)
        {
            try
            {
                sessionContext.Pipe.Dispose();
            }
            catch (Exception)
            {
                // the client is gone already
            }
        }

        /// <summary>
        /// The task that completes when the server has shutdown and stopped accepting new sessions, or when it could not be started.
        /// It completes as well when the server is stopped or disposed before it has been started.
        /// </summary>
        public Task ShutdownTask => ShutdownSource.Task;

        TaskCompletionSource<bool> ShutdownSource
        {
            get
            {
                lock (_gate)
                {
                    return _shutdownTask;
                }
            }
        }
    }
}
