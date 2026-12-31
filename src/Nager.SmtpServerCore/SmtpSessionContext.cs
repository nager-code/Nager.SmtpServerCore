using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.Diagnostics;
using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Net;
using Nager.SmtpServerCore.Protocol;
using System;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Net;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore
{
    internal sealed class SmtpSessionContext : ISessionContext
    {
        readonly ServiceSource _serviceSource;
        SessionServices? _services;
        SmtpCommandContext? _commandContext;

        /// <inheritdoc />
        public Guid SessionId { get; private set; }

        /// <inheritdoc />
        public event EventHandler<SmtpCommandEventArgs>? CommandExecuting;

        /// <inheritdoc />
        public event EventHandler<SmtpCommandEventArgs>? CommandExecuted;

        /// <inheritdoc />
        public event EventHandler<SmtpResponseExceptionEventArgs>? ResponseException;

        /// <inheritdoc />
        public event EventHandler<EventArgs>? SessionAuthenticated;

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="services">The services of the application.</param>
        /// <param name="options">The server options.</param>
        /// <param name="endpointDefinition">The endpoint definition.</param>
        internal SmtpSessionContext(SmtpServerServices services, SmtpServerOptions options, EndpointDefinition endpointDefinition)
            : this(ServiceSource.From(services), options, endpointDefinition)
        {
        }

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="serviceSource">The source of the services of the application.</param>
        /// <param name="options">The server options.</param>
        /// <param name="endpointDefinition">The endpoint definition.</param>
        internal SmtpSessionContext(ServiceSource serviceSource, SmtpServerOptions options, EndpointDefinition endpointDefinition)
        {
            SessionId = Guid.NewGuid();
            _serviceSource = serviceSource;
            ServerOptions = options;
            EndpointDefinition = endpointDefinition;
            Transaction = new SmtpMessageTransaction();
            Properties = new Dictionary<string, object>();
        }

        /// <summary>
        /// Raise the command executing event.
        /// </summary>
        /// <param name="command">The command that is executing.</param>
        internal void RaiseCommandExecuting(SmtpCommand command)
        {
            CommandExecuting?.Invoke(this, new SmtpCommandEventArgs(this, command));
        }

        /// <summary>
        /// Raise the command executed event.
        /// </summary>
        /// <param name="command">The command that was executed.</param>
        internal void RaiseCommandExecuted(SmtpCommand command)
        {
            CommandExecuted?.Invoke(this, new SmtpCommandEventArgs(this, command));
        }

        /// <summary>
        /// Raise the response exception event.
        /// </summary>
        /// <param name="responseException">The response exception that was raised.</param>
        internal void RaiseResponseException(SmtpResponseException responseException)
        {
            Telemetry.ResponseException(this, responseException);

            ResponseException?.Invoke(this, new SmtpResponseExceptionEventArgs(this, responseException));
        }

        /// <summary>
        /// Raise the session authenticated event.
        /// </summary>
        internal void RaiseSessionAuthenticated()
        {
            SessionAuthenticated?.Invoke(this, EventArgs.Empty);
        }

        /// <summary>
        /// Gets the services of the application for this session. They are created when the session needs them for the first time.
        /// </summary>
        internal SessionServices Services => _services ??= _serviceSource.CreateSessionServices();

        /// <summary>
        /// Gets the clock of the timeouts.
        /// </summary>
        /// <summary>
        /// What a command gets when it is executed: this session and its connection.
        /// </summary>
        internal SmtpCommandContext CommandContext => _commandContext ??= new SmtpCommandContext(this);

        internal TimeProvider TimeProvider => _serviceSource.TimeProvider;

        /// <summary>
        /// Gets the number of commands that the server has refused since the session started, or since the last message that it accepted.
        /// </summary>
        internal int Errors { get; private set; }

        /// <summary>
        /// Gets a value indicating whether the server has refused as many commands of the session as it refuses before it ends a session.
        /// </summary>
        internal bool HasTooManyErrors => ServerOptions.MaxErrorsPerSession > 0 && Errors >= ServerOptions.MaxErrorsPerSession;

        /// <summary>
        /// Sends the reply to a command. A negative reply (4xx or 5xx) is counted: a client that goes on although the server refuses
        /// what it sends is guessing, e.g. the addresses that exist here, or it does not speak the protocol.
        /// </summary>
        /// <param name="response">The reply to the command.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes when the reply has been sent.</returns>
        internal ValueTask<FlushResult> ReplyAsync(SmtpResponse response, CancellationToken cancellationToken)
        {
            if ((int)response.ReplyCode >= 400)
            {
                Errors++;
            }

            return Pipe.Output.WriteReplyAsync(response, cancellationToken);
        }

        /// <summary>
        /// Gives the client all its errors back, it has delivered a message.
        /// </summary>
        internal void MessageAccepted()
        {
            Errors = 0;
        }

        /// <summary>
        /// Gets or sets the place of the session among the sessions of its client, null when no limit per client applies to it.
        /// </summary>
        internal ClientAdmission? Client { get; set; }

        /// <summary>
        /// Gets the address of the client, null if the listener of the endpoint did not report one.
        /// </summary>
        internal IPAddress? RemoteAddress
        {
            get
            {
                return Properties.TryGetValue(EndpointListener.RemoteEndPointKey, out var value) && value is IPEndPoint endPoint
                    ? endPoint.Address
                    : null;
            }
        }

        /// <summary>
        /// Gets the log, the metrics and the activities of the server.
        /// </summary>
        internal SmtpServerTelemetry Telemetry => _serviceSource.Telemetry;

        /// <summary>
        /// Gets a value indicating whether the application has a user authenticator, without it authentication is not offered.
        /// </summary>
        internal bool HasUserAuthenticator => _serviceSource.HasUserAuthenticator;

        /// <summary>
        /// Gets a value indicating whether the endpoint requires a client to authenticate and this client has not done so. Such a
        /// client can neither start a mail transaction nor name a recipient nor send a message.
        /// </summary>
        internal bool IsAuthenticationMissing => EndpointDefinition.AuthenticationRequired && Authentication.IsAuthenticated == false;

        /// <summary>
        /// The exception that the TLS handshake with the client ended with. Clients fail a handshake all the time (plain text on a port
        /// that speaks TLS, a protocol version that is not offered), which is no error of the server.
        /// </summary>
        internal Exception? HandshakeFault { get; private set; }

        /// <summary>
        /// Protects the connection with TLS. The client has as much time for the handshake as for a command.
        /// </summary>
        /// <param name="certificate">The certificate of the server.</param>
        /// <param name="cancellationToken">The cancellation token of the session.</param>
        /// <returns>A task that completes when the connection is protected.</returns>
        /// <exception cref="AuthenticationException">The handshake failed, or the client did not complete it in time.</exception>
        internal async Task UpgradeToTlsAsync(X509Certificate certificate, CancellationToken cancellationToken)
        {
            // Without a limit of its own the handshake could only be ended by the timeout of the session, which an endpoint can switch off:
            // a client that connects and sends nothing would keep its session for good.
            using var timeout = new CancellationTokenSource(ServerOptions.CommandWaitTimeout, TimeProvider);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);

            try
            {
                await Pipe.UpgradeAsync(certificate, EndpointDefinition.SupportedSslProtocols, cancellationTokenSource.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && cancellationToken.IsCancellationRequested == false)
            {
                HandshakeFault = new AuthenticationException("The client did not complete the TLS handshake in time.", new TimeoutException());

                throw HandshakeFault;
            }
            catch (AuthenticationException exception)
            {
                HandshakeFault = exception;

                throw;
            }
        }

        /// <summary>
        /// Releases the services that have been created for the session.
        /// </summary>
        /// <returns>A task that completes when the services have been released.</returns>
        internal ValueTask DisposeServicesAsync()
        {
            var services = _services;
            _services = null;

            return services?.DisposeAsync() ?? ValueTask.CompletedTask;
        }

        /// <inheritdoc />
        public SmtpServerOptions ServerOptions { get; }

        /// <inheritdoc />
        public EndpointDefinition EndpointDefinition { get; }

        /// <summary>
        /// Gets the pipeline to read from and write to. Only the server and its commands use it: a message store, a mailbox filter
        /// or a handler of an event that wrote to the connection would break the dialogue with the client.
        /// </summary>
        // it is set as soon as the connection has been accepted, a session is only started with a pipe
        internal ISecurableDuplexPipe Pipe { get; set; } = null!;

        /// <inheritdoc />
        public bool IsSecure => Pipe?.IsSecure ?? false;

        /// <inheritdoc />
        public SslProtocols SslProtocol => Pipe?.SslProtocol ?? SslProtocols.None;

        /// <summary>
        /// Gets the current transaction.
        /// </summary>
        public SmtpMessageTransaction Transaction { get; }

        /// <inheritdoc />
        public AuthenticationContext Authentication { get; internal set; } = AuthenticationContext.Unauthenticated;

        /// <summary>
        /// Returns the number of athentication attempts.
        /// </summary>
        public int AuthenticationAttempts { get; internal set; }

        /// <summary>
        /// Gets a value indicating whether a quit has been requested.
        /// </summary>
        public bool IsQuitRequested { get; internal set; }

        /// <inheritdoc />
        public IDictionary<string, object> Properties { get; }
    }
}
