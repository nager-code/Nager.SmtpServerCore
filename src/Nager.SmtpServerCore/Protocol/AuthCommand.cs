using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.IO;
using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Protocol
{
    /// <summary>
    /// Auth Command
    /// </summary>
    public sealed class AuthCommand : SmtpCommand
    {
        /// <summary>
        /// Smtp Auth Command
        /// </summary>
        public const string Command = "AUTH";

        static readonly SmtpResponse UnrecognizedAuthenticationType = new SmtpResponse(SmtpReplyCode.CommandParameterNotImplemented, "unrecognized authentication type");

        /// <summary>
        /// The name of the command, how its line is read and the states of a session that it is accepted in.
        /// </summary>
        internal static readonly SmtpCommandDefinition Definition = new SmtpCommandDefinition(Command, SmtpSessionStates.WaitingForMail, TryMake)
        {
            // the credentials are only sent over a connection that is encrypted, unless the endpoint allows it, and a client authenticates once
            CanExecute = context => (context.IsSecure || context.EndpointDefinition.AllowUnsecureAuthentication) && context.Authentication.IsAuthenticated == false,
        };

        static readonly SmtpResponse InvalidAuthenticationData = new SmtpResponse(SmtpReplyCode.SyntaxError, "the authentication data is not valid");
        static readonly SmtpResponse TooManyAuthenticationAttempts = new SmtpResponse(SmtpReplyCode.ServiceUnavailable, "too many failed authentication attempts");
        static readonly SmtpResponse TemporaryAuthenticationFailure = new SmtpResponse(SmtpReplyCode.ClientNotPermitted, "temporary authentication failure");

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="method">The authentication method.</param>
        /// <param name="parameter">The authentication parameter.</param>
        public AuthCommand(AuthenticationMethod method, string? parameter) : base(Command)
        {
            Method = method;
            Parameter = parameter;
        }

        /// <summary>
        /// Execute the command.
        /// </summary>
        /// <param name="context">The execution context to operate on.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>Returns true if the command executed successfully such that the transition to the next state should occur, false 
        /// if the current state is to be maintained.</returns>
        public override async Task<bool> ExecuteAsync(SmtpCommandContext context, CancellationToken cancellationToken)
        {
            var session = context.SessionContext;

            session.Authentication = AuthenticationContext.Unauthenticated;

            if (session.HasUserAuthenticator == false)
            {
                await session.Pipe.Output.WriteReplyAsync(SmtpResponse.CommandNotImplemented, cancellationToken).ConfigureAwait(false);
                return false;
            }

            var credentials = Method == AuthenticationMethod.Login
                ? await ReadLoginCredentialsAsync(session, cancellationToken).ConfigureAwait(false)
                : await ReadPlainCredentialsAsync(session, cancellationToken).ConfigureAwait(false);

            if (credentials == null)
            {
                await session.Pipe.Output.WriteReplyAsync(InvalidAuthenticationData, cancellationToken).ConfigureAwait(false);
                return false;
            }

            var (user, password) = credentials.Value;

            if (await AuthenticateAsync(session, user, password, cancellationToken).ConfigureAwait(false) == false)
            {
                var remaining = session.ServerOptions.MaxAuthenticationAttempts - ++session.AuthenticationAttempts;
                var response = new SmtpResponse(SmtpReplyCode.AuthenticationFailed, $"authentication failed, {remaining} attempt(s) remaining.");

                await session.Pipe.Output.WriteReplyAsync(response, cancellationToken).ConfigureAwait(false);

                if (remaining <= 0)
                {
                    // not 221, a client that already sent its next command would take that for the positive reply to it
                    throw new SmtpResponseException(TooManyAuthenticationAttempts, true);
                }

                return false;
            }

            await session.Pipe.Output.WriteReplyAsync(SmtpResponse.AuthenticationSuccessful, cancellationToken).ConfigureAwait(false);

            session.Authentication = new AuthenticationContext(user);
            session.RaiseSessionAuthenticated();

            return true;
        }

        /// <summary>
        /// Checks the credentials with the user authenticator of the application.
        /// </summary>
        /// <param name="context">The execution context to operate on.</param>
        /// <param name="user">The name of the user.</param>
        /// <param name="password">The password of the user.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>true if the credentials are valid, false if not.</returns>
        async Task<bool> AuthenticateAsync(SmtpSessionContext context, string user, string password, CancellationToken cancellationToken)
        {
            var method = Method == AuthenticationMethod.Login ? "LOGIN" : "PLAIN";

            try
            {
                var userAuthenticator = context.Services.UserAuthenticator ?? throw new InvalidOperationException("The user authenticator is not available.");

                var authenticated = await userAuthenticator.AuthenticateAsync(context, user, password, cancellationToken).ConfigureAwait(false);

                context.Telemetry.Authenticated(context, method, user, authenticated);

                return authenticated;
            }
            catch (Exception exception) when (exception.IsCancellationOf(cancellationToken) == false && exception is SmtpResponseException == false)
            {
                context.Telemetry.Authenticated(context, method, user, null);

                // the credentials could not be checked (e.g. the user directory is not available),
                // that is not the fault of the client and does not count as a failed attempt
                throw new SmtpResponseException(TemporaryAuthenticationFailure, exception);
            }
        }

        /// <summary>
        /// Reads the credentials of the PLAIN mechanism (RFC 4616): [authzid] NUL authcid NUL passwd
        /// </summary>
        /// <param name="context">The execution context to operate on.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The credentials, null if the client did not send valid credentials.</returns>
        async Task<(string User, string Password)?> ReadPlainCredentialsAsync(SmtpSessionContext context, CancellationToken cancellationToken)
        {
            var authentication = Parameter;

            if (string.IsNullOrWhiteSpace(authentication))
            {
                authentication = await ChallengeAsync(context, " ", cancellationToken).ConfigureAwait(false);
            }

            if (TryDecodeBase64(authentication, out var message) == false)
            {
                return null;
            }

            var parts = message.Split('\0');

            if (parts.Length != 3)
            {
                return null;
            }

            // the user authenticator is not told on whose behalf the user wants to act,
            // the login is only accepted when the user acts for themselves
            if (parts[0].Length > 0 && parts[0] != parts[1])
            {
                return null;
            }

            return (parts[1], parts[2]);
        }

        /// <summary>
        /// Reads the credentials of the LOGIN mechanism.
        /// </summary>
        /// <param name="context">The execution context to operate on.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The credentials, null if the client did not send valid credentials.</returns>
        async Task<(string User, string Password)?> ReadLoginCredentialsAsync(SmtpSessionContext context, CancellationToken cancellationToken)
        {
            var encodedUser = Parameter;

            if (string.IsNullOrWhiteSpace(encodedUser))
            {
                //Username = VXNlcm5hbWU6 (base64)
                encodedUser = await ChallengeAsync(context, "VXNlcm5hbWU6", cancellationToken).ConfigureAwait(false);
            }

            if (TryDecodeBase64(encodedUser, out var user) == false)
            {
                return null;
            }

            //Password = UGFzc3dvcmQ6 (base64)
            var encodedPassword = await ChallengeAsync(context, "UGFzc3dvcmQ6", cancellationToken).ConfigureAwait(false);

            if (TryDecodeBase64(encodedPassword, out var password) == false)
            {
                return null;
            }

            return (user, password);
        }

        /// <summary>
        /// Sends a challenge to the client and reads its response.
        /// </summary>
        /// <param name="context">The execution context to operate on.</param>
        /// <param name="challenge">The challenge to send.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The line that the client sent, null if the connection has been closed.</returns>
        static async Task<string?> ChallengeAsync(SmtpSessionContext context, string challenge, CancellationToken cancellationToken)
        {
            await context.Pipe.Output.WriteReplyAsync(new SmtpResponse(SmtpReplyCode.ContinueWithAuth, challenge), cancellationToken).ConfigureAwait(false);

            // the client has as much time for its response as for a command
            using var timeout = new CancellationTokenSource(context.ServerOptions.CommandWaitTimeout, context.TimeProvider);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);

            try
            {
                string? line = null;

                await context.Pipe.Input.ReadLineAsync(
                    buffer =>
                    {
                        line = Encoding.ASCII.GetString(buffer.ToArray());

                        return Task.CompletedTask;
                    },
                    context.ServerOptions.MaxMessageSizeOptions,
                    context.ServerOptions.MaxLineLength,
                    cancellationTokenSource.Token).ConfigureAwait(false);

                return line;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && cancellationToken.IsCancellationRequested == false)
            {
                throw new SmtpResponseException(SmtpSession.InputTimeout, true);
            }
        }

        /// <summary>
        /// Decodes a Base64 encoded value that the client sent.
        /// </summary>
        /// <param name="base64">The Base64 encoded value, an empty string stands for an empty value.</param>
        /// <param name="value">The decoded value.</param>
        /// <returns>true if the value could be decoded, false if it is not valid Base64, e.g. the * that a client sends to cancel the authentication.</returns>
        static bool TryDecodeBase64(string? base64, out string value)
        {
            value = string.Empty;

            if (base64 == null)
            {
                return false;
            }

            base64 = base64.Trim();

            // the decoded value is never longer than its Base64 encoding, a long line must not exhaust the stack
            Span<byte> buffer = base64.Length <= 1024 ? stackalloc byte[base64.Length] : new byte[base64.Length];

            if (Convert.TryFromBase64String(base64, buffer, out var bytesWritten) == false)
            {
                return false;
            }

            value = Encoding.UTF8.GetString(buffer.Slice(0, bytesWritten));

            return true;
        }

        /// <summary>
        /// The authentication method.
        /// </summary>
        public AuthenticationMethod Method { get; }

        /// <summary>
        /// The authentication parameter.
        /// </summary>
        public string? Parameter { get; }

        /// <summary>
        /// Reads the command from its line: "AUTH" SP mechanism [SP initial-response]
        /// </summary>
        static bool TryMake(ReadOnlySpan<byte> line, int position, ISmtpCommandFactory commandFactory, [NotNullWhen(true)] out SmtpCommand? command, [NotNullWhen(false)] out SmtpResponse? errorResponse)
        {
            command = null;

            SmtpSyntax.SkipWhiteSpace(line, ref position);

            if (position == line.Length)
            {
                errorResponse = SmtpResponse.SyntaxError;

                return false;
            }

            var name = SmtpSyntax.ReadToWhiteSpace(line, ref position);

            AuthenticationMethod method;

            if (SmtpSyntax.IsWord(name, "LOGIN"u8))
            {
                method = AuthenticationMethod.Login;
            }
            else if (SmtpSyntax.IsWord(name, "PLAIN"u8))
            {
                method = AuthenticationMethod.Plain;
            }
            else
            {
                errorResponse = UnrecognizedAuthenticationType;

                return false;
            }

            SmtpSyntax.SkipWhiteSpace(line, ref position);

            if (position == line.Length)
            {
                command = commandFactory.CreateAuth(method, null);
                errorResponse = null;

                return true;
            }

            var start = position;

            // nothing follows the response
            if (SmtpSyntax.TryReadBase64(line, ref position) == false || SmtpSyntax.IsEnd(line, position) == false)
            {
                errorResponse = SmtpResponse.SyntaxError;

                return false;
            }

            command = commandFactory.CreateAuth(method, Encoding.ASCII.GetString(line.Slice(start, position - start)));
            errorResponse = null;

            return true;
        }
    }
}
