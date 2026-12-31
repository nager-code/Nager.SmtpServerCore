using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.IO;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Protocol
{
    /// <summary>
    /// Auth Command
    /// </summary>
    /// <remarks>
    /// The command does what is the same for every way to authenticate: it counts the failed attempts, replies to the client and reports
    /// the outcome. The exchange of the credentials is the work of the <see cref="AuthenticationMechanism"/> that the client chose.
    /// </remarks>
    public sealed class AuthCommand : SmtpCommand
    {
        /// <summary>
        /// Smtp Auth Command
        /// </summary>
        public const string Command = "AUTH";

        static readonly SmtpResponse UnrecognizedAuthenticationType = new SmtpResponse(SmtpReplyCode.CommandParameterNotImplemented, "unrecognized authentication type");
        static readonly SmtpResponse InvalidAuthenticationData = new SmtpResponse(SmtpReplyCode.SyntaxError, "the authentication data is not valid");
        internal static readonly SmtpResponse TooManyAuthenticationAttempts = new SmtpResponse(SmtpReplyCode.ServiceUnavailable, "too many failed authentication attempts");
        static readonly SmtpResponse TemporaryAuthenticationFailure = new SmtpResponse(SmtpReplyCode.ClientNotPermitted, "temporary authentication failure");

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="mechanism">The authentication mechanism that the client chose.</param>
        /// <param name="parameter">The response that the client sent with the command, null if it sent none.</param>
        public AuthCommand(AuthenticationMechanism mechanism, string? parameter) : base(Command)
        {
            ArgumentNullException.ThrowIfNull(mechanism);

            Mechanism = mechanism;
            Parameter = parameter;
        }

        /// <summary>
        /// The authentication mechanism that the client chose.
        /// </summary>
        public AuthenticationMechanism Mechanism { get; }

        /// <summary>
        /// The authentication parameter.
        /// </summary>
        public string? Parameter { get; }

        /// <summary>
        /// The name of the command, how its line is read and the states of a session that it is accepted in.
        /// </summary>
        /// <param name="mechanisms">The mechanisms that the server offers, a client that names another one is told so.</param>
        /// <returns>The definition of the command for a server with these mechanisms.</returns>
        internal static SmtpCommandDefinition CreateDefinition(IReadOnlyList<AuthenticationMechanism> mechanisms)
        {
            return new SmtpCommandDefinition(Command, SmtpSessionStates.WaitingForMail, new Parser(mechanisms).TryMake)
            {
                // the credentials are only sent over a connection that is encrypted, unless the endpoint allows it, and a client authenticates once
                CanExecute = context => (context.IsSecure || context.EndpointDefinition.AllowUnsecureAuthentication) && context.Authentication.IsAuthenticated == false,
            };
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

            if (Mechanism.RequiresUserAuthenticator && session.HasUserAuthenticator == false)
            {
                // there is nobody who could verify a password
                await session.ReplyAsync(SmtpResponse.CommandNotImplemented, cancellationToken).ConfigureAwait(false);
                return false;
            }

            if (session.Client is { IsLocked: true })
            {
                // Too many logins from this address have failed, in this session or in others. The credentials are not looked at:
                // an answer would tell the client whether its next guess was right.
                throw new SmtpResponseException(TooManyAuthenticationAttempts, true);
            }

            var result = await AuthenticateAsync(session, cancellationToken).ConfigureAwait(false);

            if (result.IsInvalid)
            {
                await session.ReplyAsync(InvalidAuthenticationData, cancellationToken).ConfigureAwait(false);
                return false;
            }

            if (result.IsAuthenticated == false)
            {
                var remaining = session.ServerOptions.MaxAuthenticationAttempts - ++session.AuthenticationAttempts;

                if (session.Client is { } client && client.AuthenticationFailed(out var lockedNow))
                {
                    if (lockedNow == false)
                    {
                        // The login of another session failed a moment ago and the address has been locked for it. This one is not
                        // answered: the lock allows a number of guesses with an answer, not that number for every session.
                        throw new SmtpResponseException(TooManyAuthenticationAttempts, true);
                    }

                    // the attempts of the session are worth nothing when its address is locked
                    remaining = 0;

                    session.Telemetry.ClientLocked(session, client.Key);
                }

                var response = new SmtpResponse(SmtpReplyCode.AuthenticationFailed, $"authentication failed, {remaining} attempt(s) remaining.");

                await session.ReplyAsync(response, cancellationToken).ConfigureAwait(false);

                if (remaining <= 0)
                {
                    // not 221, a client that already sent its next command would take that for the positive reply to it
                    throw new SmtpResponseException(TooManyAuthenticationAttempts, true);
                }

                return false;
            }

            // The session is authenticated when the client is told so, not a moment later. A mechanism can only succeed with a user.
            session.Authentication = new AuthenticationContext(result.User!);

            await session.ReplyAsync(SmtpResponse.AuthenticationSuccessful, cancellationToken).ConfigureAwait(false);

            session.RaiseSessionAuthenticated();

            return true;
        }

        /// <summary>
        /// Lets the mechanism conduct its exchange with the client and reports how it ended.
        /// </summary>
        async Task<AuthenticationMechanismResult> AuthenticateAsync(SmtpSessionContext session, CancellationToken cancellationToken)
        {
            var exchange = new AuthenticationExchange(session, Parameter);

            try
            {
                var result = await Mechanism.AuthenticateAsync(exchange, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException($"The authentication mechanism {Mechanism.Name} did not return a result.");

                if (result.IsAuthenticated && session.Client is { IsLocked: true })
                {
                    // The address has been locked while the mechanism talked to the client or verified what it got. A client that
                    // guesses in every session that it has at the same time would otherwise be told which guess was the right one,
                    // and be authenticated although its address is locked. A login that failed is counted, and that tells
                    // whether it is answered.
                    throw new SmtpResponseException(TooManyAuthenticationAttempts, true);
                }

                if (result.IsInvalid == false)
                {
                    session.Telemetry.Authenticated(session, Mechanism.Name, result.User, result.IsAuthenticated);
                }

                return result;
            }
            catch (Exception exception) when (
                ReferenceEquals(exception, exchange.ConnectionFault) == false
                && exception.IsCancellationOf(cancellationToken) == false
                && exception is SmtpResponseException == false)
            {
                session.Telemetry.Authenticated(session, Mechanism.Name, exchange.User, null);

                // the credentials could not be checked (e.g. the user directory is not available),
                // that is not the fault of the client and does not count as a failed attempt
                throw new SmtpResponseException(TemporaryAuthenticationFailure, exception);
            }
        }

        /// <summary>
        /// Reads the line of the command for a server with the given mechanisms.
        /// </summary>
        sealed class Parser
        {
            readonly IReadOnlyList<AuthenticationMechanism> _mechanisms;

            internal Parser(IReadOnlyList<AuthenticationMechanism> mechanisms)
            {
                _mechanisms = mechanisms;
            }

            /// <summary>
            /// Reads the command from its line: "AUTH" SP mechanism [SP initial-response]
            /// </summary>
            internal bool TryMake(ReadOnlySpan<byte> line, int position, ISmtpCommandFactory commandFactory, [NotNullWhen(true)] out SmtpCommand? command, [NotNullWhen(false)] out SmtpResponse? errorResponse)
            {
                command = null;

                SmtpSyntax.SkipWhiteSpace(line, ref position);

                if (position == line.Length)
                {
                    errorResponse = SmtpResponse.SyntaxError;

                    return false;
                }

                var mechanism = Find(SmtpSyntax.ReadToWhiteSpace(line, ref position));

                if (mechanism == null)
                {
                    errorResponse = UnrecognizedAuthenticationType;

                    return false;
                }

                SmtpSyntax.SkipWhiteSpace(line, ref position);

                if (position == line.Length)
                {
                    command = commandFactory.CreateAuth(mechanism, null);
                    errorResponse = null;

                    return true;
                }

                var start = position;

                if (line[position] == '=' && SmtpSyntax.IsEnd(line, position + 1))
                {
                    // a response without content: the client has nothing to send and does not want to be asked (RFC 4954, section 4)
                    position++;
                }
                else if (SmtpSyntax.TryReadBase64(line, ref position) == false || SmtpSyntax.IsEnd(line, position) == false)
                {
                    // nothing follows the response
                    errorResponse = SmtpResponse.SyntaxError;

                    return false;
                }

                command = commandFactory.CreateAuth(mechanism, Encoding.ASCII.GetString(line.Slice(start, position - start)));
                errorResponse = null;

                return true;
            }

            AuthenticationMechanism? Find(ReadOnlySpan<byte> name)
            {
                foreach (var mechanism in _mechanisms)
                {
                    if (mechanism.IsNamed(name))
                    {
                        return mechanism;
                    }
                }

                return null;
            }
        }
    }
}
