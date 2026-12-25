using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.Protocol;
using System;
using System.Collections.Generic;

namespace Nager.SmtpServerCore
{
    /// <summary>
    /// Smtp Server Options Builder
    /// </summary>
    public sealed class SmtpServerOptionsBuilder
    {
        readonly List<Action<SmtpServerOptions>> _setters = new List<Action<SmtpServerOptions>>();

        /// <summary>
        /// The default maximum line length in bytes.
        /// </summary>
        public const int DefaultMaxLineLength = 8192;

        /// <summary>
        /// The default maximum message size in bytes (25 MB).
        /// </summary>
        public const int DefaultMaxMessageSize = 25 * 1024 * 1024;

        /// <summary>
        /// Builds the options that have been set and returns the built instance.
        /// </summary>
        /// <returns>The server options that have been set.</returns>
        public SmtpServerOptions Build()
        {
            var serverOptions = new SmtpServerOptions
            {
                MaxMessageSizeOptions = new MaxMessageSizeOptions(MaxMessageSizeHandling.Strict, DefaultMaxMessageSize),
                MaxConcurrentSessions = 100,
                MaxRetryCount = 5,
                MaxRcptToCount = 10,
                MaxAuthenticationAttempts = 3,
                CommandWaitTimeout = TimeSpan.FromMinutes(5),
                MaxLineLength = DefaultMaxLineLength,
                CustomSmtpGreeting = null,
            };

            _setters.ForEach(setter => setter(serverOptions));

            serverOptions.CommandRegistry = new SmtpCommandRegistry(serverOptions.CommandList, serverOptions.AuthenticationMechanisms);

            return serverOptions;
        }

        /// <summary>
        /// Sets the server name.
        /// </summary>
        /// <param name="value">The name of the server.</param>
        /// <returns>A OptionsBuilder to continue building on.</returns>
        public SmtpServerOptionsBuilder ServerName(string value)
        {
            _setters.Add(options => options.ServerName = value);

            return this;
        }

        /// <summary>
        /// Adds a definition for an endpoint to listen on.
        /// </summary>
        /// <param name="value">The endpoint to listen on.</param>
        /// <returns>A OptionsBuilder to continue building on.</returns>
        public SmtpServerOptionsBuilder Endpoint(EndpointDefinition value)
        {
            _setters.Add(options => options.EndpointList.Add(value));

            return this;
        }

        /// <summary>
        /// Adds a command to the commands of SMTP, e.g. VRFY or a command of an extension. The definition says how the command is read
        /// and in which states of a session it is accepted, the command itself is a class that derives from <see cref="SmtpCommand"/>.
        /// </summary>
        /// <param name="definition">The definition of the command.</param>
        /// <returns>A OptionsBuilder to continue building on.</returns>
        /// <remarks>A command of SMTP cannot be defined again, it is replaced with an <see cref="ISmtpCommandFactory"/>.
        /// <see cref="Build"/> throws an <see cref="ArgumentException"/> if two commands have the same name.</remarks>
        public SmtpServerOptionsBuilder Command(SmtpCommandDefinition definition)
        {
            ArgumentNullException.ThrowIfNull(definition);

            _setters.Add(options => options.CommandList.Add(definition));

            return this;
        }

        /// <summary>
        /// Sets the mechanisms that a client can authenticate with, in the order in which they are announced. Without this call
        /// the server offers <see cref="AuthenticationMechanism.Plain"/> and <see cref="AuthenticationMechanism.Login"/>.
        /// </summary>
        /// <param name="mechanisms">The mechanisms, e.g. only <see cref="AuthenticationMechanism.Plain"/>, or the two of the server
        /// and one of the application. Without a mechanism no client can authenticate.</param>
        /// <returns>A OptionsBuilder to continue building on.</returns>
        /// <exception cref="ArgumentException">Two mechanisms have the same name.</exception>
        public SmtpServerOptionsBuilder AuthenticationMechanisms(params AuthenticationMechanism[] mechanisms)
        {
            ArgumentNullException.ThrowIfNull(mechanisms);

            var names = new HashSet<string>(StringComparer.Ordinal);

            foreach (var mechanism in mechanisms)
            {
                ArgumentNullException.ThrowIfNull(mechanism);

                if (names.Add(mechanism.Name) == false)
                {
                    throw new ArgumentException($"The authentication mechanism {mechanism.Name} is given twice.", nameof(mechanisms));
                }
            }

            // the array of the caller can change afterwards
            AuthenticationMechanism[] copy = [.. mechanisms];

            _setters.Add(options => options.AuthenticationMechanisms = copy);

            return this;
        }

        /// <summary>
        /// Adds a definition for an endpoint to listen on.
        /// </summary>
        /// <param name="configure">The endpoint to listen on.</param>
        /// <returns>A OptionsBuilder to continue building on.</returns>
        public SmtpServerOptionsBuilder Endpoint(Action<EndpointDefinitionBuilder> configure)
        {
            var endpointDefinitionBuilder = new EndpointDefinitionBuilder();
            configure(endpointDefinitionBuilder);

            return Endpoint(endpointDefinitionBuilder.Build());
        }

        /// <summary>
        /// Adds an endpoint with the given port.
        /// </summary>
        /// <param name="ports">The port to add as the endpoint.</param>
        /// <returns>A OptionsBuilder to continue building on.</returns>
        public SmtpServerOptionsBuilder Port(params int[] ports)
        {
            foreach (var port in ports)
            {
                Endpoint(new EndpointDefinitionBuilder().Port(port).Build());
            }

            return this;
        }

        /// <summary>
        /// Adds an endpoint with the given port.
        /// </summary>
        /// <param name="port">The port to add as the endpoint.</param>
        /// <param name="isSecure">Indicates whether the port is secure by default.</param>
        /// <returns>A OptionsBuilder to continue building on.</returns>
        /// <exception cref="InvalidOperationException">
        /// <paramref name="isSecure"/> is true. A secure endpoint needs a certificate that cannot be set here,
        /// use <c>Endpoint(builder => builder.Port(port, isSecure: true).Certificate(certificate))</c> instead.
        /// </exception>
        public SmtpServerOptionsBuilder Port(int port, bool isSecure)
        {
            Endpoint(new EndpointDefinitionBuilder().Port(port).IsSecure(isSecure).Build());

            return this;
        }

        /// <summary>
        /// Sets the maximum message size.
        /// </summary>
        /// <param name="length">The maximum message size to allow in bytes, 0 for no limit.</param>
        /// <param name="handling">The handling type.</param>
        /// <returns>A OptionsBuilder to continue building on.</returns>
        public SmtpServerOptionsBuilder MaxMessageSize(int length, MaxMessageSizeHandling handling = MaxMessageSizeHandling.Strict)
        {
            if (length < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(length), "The maximum message size must not be negative.");
            }

            _setters.Add(options => options.MaxMessageSizeOptions = new MaxMessageSizeOptions(handling, length));

            return this;
        }

        /// <summary>
        /// Sets the maximum number of concurrent SMTP sessions.
        /// </summary>
        /// <param name="maxConcurrentSessions">The maximum number of concurrent sessions to allow, must be greater than zero.</param>
        /// <returns>A OptionsBuilder to continue building on.</returns>
        public SmtpServerOptionsBuilder MaxConcurrentSessions(int maxConcurrentSessions)
        {
            if (maxConcurrentSessions <= 0)
            {
                // without a session slot no client is ever served
                throw new ArgumentOutOfRangeException(nameof(maxConcurrentSessions), "The maximum number of concurrent sessions must be greater than zero.");
            }

            _setters.Add(options => options.MaxConcurrentSessions = maxConcurrentSessions);

            return this;
        }

        /// <summary>
        /// Sets the maximum number of retries for a failed command.
        /// </summary>
        /// <param name="value">The maximum number of retries allowed for a failed command, must be greater than zero.</param>
        /// <returns>A OptionsBuilder to continue building on.</returns>
        public SmtpServerOptionsBuilder MaxRetryCount(int value)
        {
            if (value <= 0)
            {
                // the session would end right after the greeting
                throw new ArgumentOutOfRangeException(nameof(value), "The maximum number of retries must be greater than zero.");
            }

            _setters.Add(options => options.MaxRetryCount = value);

            return this;
        }

        /// <summary>
        /// Sets the maximum number of recipients allowed for a single email message.
        /// </summary>
        /// <param name="value">The maximum number of recipients allowed for a single email message, must be greater than zero.</param>
        /// <returns>A OptionsBuilder to continue building on.</returns>
        public SmtpServerOptionsBuilder MaxRcptToCount(int value)
        {
            if (value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "The maximum number of recipients must be greater than zero.");
            }

            _setters.Add(options => options.MaxRcptToCount = value);

            return this;
        }

        /// <summary>
        /// Sets the maximum number of authentication attempts.
        /// </summary>
        /// <param name="value">The maximum number of authentication attempts for a failed authentication, must be greater than zero.</param>
        /// <returns>A OptionsBuilder to continue building on.</returns>
        public SmtpServerOptionsBuilder MaxAuthenticationAttempts(int value)
        {
            if (value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "The maximum number of authentication attempts must be greater than zero.");
            }

            _setters.Add(options => options.MaxAuthenticationAttempts = value);

            return this;
        }

        /// <summary>
        /// Sets the timeout used when waiting for a command from the client. A client has the same time for the response to a challenge
        /// of an authentication mechanism, for the TLS handshake and for the next part of a message that it has started to send.
        /// </summary>
        /// <param name="value">The timeout used when waiting for a command from the client, must be greater than zero. <see cref="System.Threading.Timeout.InfiniteTimeSpan"/> disables the timeout.</param>
        /// <returns>An OptionsBuilder to continue building on.</returns>
        public SmtpServerOptionsBuilder CommandWaitTimeout(TimeSpan value)
        {
            if (TimeoutValidator.IsValid(value) == false)
            {
                // a timeout of zero ends every session before the client can send its first command
                throw new ArgumentOutOfRangeException(nameof(value), TimeoutValidator.Message);
            }

            _setters.Add(options => options.CommandWaitTimeout = value);

            return this;
        }

        /// <summary>
        /// Sets the maximum number of bytes a single command or authentication line may contain (excluding the terminating CRLF).
        /// </summary>
        /// <param name="value">The maximum line length in bytes, must be greater than zero.</param>
        /// <returns>An OptionsBuilder to continue building on.</returns>
        /// <remarks>RFC 5321 requires servers to accept command lines of at least 512 bytes, the default is <see cref="DefaultMaxLineLength"/>.</remarks>
        public SmtpServerOptionsBuilder MaxLineLength(int value)
        {
            if (value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value), "The maximum line length must be greater than zero.");
            }

            _setters.Add(options => options.MaxLineLength = value);

            return this;
        }

        /// <summary>
        /// Sets a value indicating whether a message may contain a CR or LF that is not part of a CRLF.
        /// </summary>
        /// <param name="value">true to accept such a message, false to reject it with a 554 reply (the default).</param>
        /// <returns>An OptionsBuilder to continue building on.</returns>
        /// <remarks>
        /// RFC 5321 does not allow a bare CR or LF. Only accept them when you have to receive messages from a client that is known to send them
        /// and when nothing that processes the stored message treats a single LF as the end of a line, otherwise a second message can be
        /// hidden inside the content of the first one (SMTP smuggling).
        /// </remarks>
        public SmtpServerOptionsBuilder AllowBareNewlines(bool value = true)
        {
            _setters.Add(options => options.AllowBareNewlines = value);

            return this;
        }

        /// <summary>
        /// Sets the custom SMTP greeting message sent to the client upon connection,
        /// typically returned as the initial "220" response.
        /// </summary>
        /// <param name="smtpGreetingFunc">
        /// A delegate that returns the greeting message to send to the client,
        /// based on the <see cref="ISessionContext"/> (e.g., client IP, TLS state).
        /// Example: <c>sessionContext => $"220 {sessionContext.ServerOptions.ServerName} ESMTP ready"</c>
        /// </param>
        /// <returns>An OptionsBuilder to continue building on.</returns>
        public SmtpServerOptionsBuilder CustomSmtpGreeting(Func<ISessionContext, string> smtpGreetingFunc)
        {
            _setters.Add(options => options.CustomSmtpGreeting = smtpGreetingFunc);

            return this;
        }
    }
}
