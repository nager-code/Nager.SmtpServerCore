using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.Net;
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
        /// Raised when a session has faulted.
        /// </summary>
        public event EventHandler<SessionFaultedEventArgs>? SessionFaulted;

        /// <summary>
        /// Raised when a session has been cancelled through the cancellation token.
        /// </summary>
        public event EventHandler<SessionEventArgs>? SessionCancelled;

        readonly SmtpServerOptions _options;
        readonly ServiceSource _serviceSource;
        readonly SmtpSessionManager _sessionManager;
        static readonly TimeSpan MinAcceptRetryDelay = TimeSpan.FromMilliseconds(10);
        static readonly TimeSpan MaxAcceptRetryDelay = TimeSpan.FromSeconds(1);

        readonly CancellationTokenSource _shutdownTokenSource = new CancellationTokenSource();
        readonly CancellationTokenSource _disposeTokenSource = new CancellationTokenSource();
        readonly TaskCompletionSource<bool> _shutdownTask = new TaskCompletionSource<bool>();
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

            if (disposing)
            {
                try
                {
                    _shutdownTokenSource.Cancel();
                    _disposeTokenSource.Cancel();
                }
                catch (ObjectDisposedException)
                {
                }

                _sessionManager.Dispose();
                _shutdownTokenSource.Dispose();
                _disposeTokenSource.Dispose();
            }

            _disposed = true;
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
        void ISmtpSessionEvents.SessionCreated(SessionEventArgs args) => OnSessionCreated(args);

        /// <inheritdoc />
        void ISmtpSessionEvents.SessionCompleted(SessionEventArgs args) => OnSessionCompleted(args);

        /// <inheritdoc />
        void ISmtpSessionEvents.SessionFaulted(SessionFaultedEventArgs args) => OnSessionFaulted(args);

        /// <inheritdoc />
        void ISmtpSessionEvents.SessionCancelled(SessionEventArgs args) => OnSessionCancelled(args);

        /// <summary>
        /// Starts the SMTP server.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token, when it is cancelled the server stops listening and the active sessions are cancelled.</param>
        /// <returns>A task that completes when the server has stopped listening and all sessions have ended.</returns>
        /// <exception cref="InvalidOperationException">The options are not valid, e.g. a secure endpoint has no certificate.</exception>
        /// <remarks>The task fails when one of the endpoints cannot be opened, e.g. because its port is already in use.</remarks>
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            ValidateOptions();
            _serviceSource.Validate();

            // The listeners can be stopped either by the caller cancelling the CancellationToken used when starting the server, or when calling
            // the shutdown method. The Shutdown method will stop the listeners and allow any active sessions to finish gracefully.
            using var listenerTokenSource = CancellationTokenSource.CreateLinkedTokenSource(_shutdownTokenSource.Token, cancellationToken);

            // The sessions are only cancelled by the caller, or when the server is disposed.
            using var sessionTokenSource = CancellationTokenSource.CreateLinkedTokenSource(_disposeTokenSource.Token, cancellationToken);

            var endpointListeners = new List<KeyValuePair<EndpointDefinition, IEndpointListener>>();

            try
            {
                // every endpoint is opened before the first connection is accepted, so the caller gets to know when one of them is not available
                foreach (var endpointDefinition in _options.Endpoints)
                {
                    endpointListeners.Add(new KeyValuePair<EndpointDefinition, IEndpointListener>(endpointDefinition, _serviceSource.EndpointListenerFactory.CreateListener(endpointDefinition)));
                }

                var tasks = endpointListeners.Select(e => ListenAsync(e.Key, e.Value, listenerTokenSource.Token, sessionTokenSource.Token));

                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            finally
            {
                foreach (var endpointListener in endpointListeners)
                {
                    endpointListener.Value.Dispose();
                }

                _shutdownTask.TrySetResult(true);
            }

            await _sessionManager.WaitAsync().ConfigureAwait(false);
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
        /// The server stops listening, <see cref="ShutdownTask"/> completes when it has. The task returned by <see cref="StartAsync"/>
        /// completes when the last session has ended. Cancel the token that has been passed to <see cref="StartAsync"/> to end the sessions as well.
        /// </summary>
        public void Shutdown()
        {
            _shutdownTokenSource.Cancel();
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
                    OnSessionFaulted(new SessionFaultedEventArgs(sessionContext, ex));

                    // an error that does not go away, e.g. when the process cannot open any more connections, must not keep a processor busy
                    retryDelay = retryDelay == TimeSpan.Zero
                        ? MinAcceptRetryDelay
                        : TimeSpan.FromTicks(Math.Min(retryDelay.Ticks * 2, MaxAcceptRetryDelay.Ticks));

                    try
                    {
                        await Task.Delay(retryDelay, listenerToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) { }

                    continue;
                }

                if (sessionContext.Pipe != null)
                {
                    _sessionManager.Run(sessionContext, sessionToken);
                }
            }
        }

        /// <summary>
        /// The task that completes when the server has shutdown and stopped accepting new sessions.
        /// </summary>
        public Task ShutdownTask => _shutdownTask.Task;
    }
}
