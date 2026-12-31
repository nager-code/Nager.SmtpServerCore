using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Text;
using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Authentication
{
    /// <summary>
    /// The exchange of an <see cref="AuthenticationMechanism"/> with a client: what the client sent with the AUTH command,
    /// and the way to send it a challenge and read its response.
    /// </summary>
    public sealed class AuthenticationExchange
    {
        readonly SmtpSessionContext _session;

        internal AuthenticationExchange(SmtpSessionContext session, string? initialResponse)
        {
            _session = session;
            InitialResponse = initialResponse;
        }

        /// <summary>
        /// Gets the session of the client.
        /// </summary>
        public ISessionContext Session => _session;

        /// <summary>
        /// Gets the response that the client sent with the AUTH command, as it was sent (encoded with base64, or <c>=</c> for an empty
        /// response). null if the client sent none, the mechanism then starts with a challenge.
        /// </summary>
        public string? InitialResponse { get; }

        /// <summary>
        /// The user whose password is being verified, for the report of a verification that fails with an exception.
        /// </summary>
        internal string? User { get; private set; }

        /// <summary>
        /// The exception that reading from or writing to the connection ended with. It is not a failure of the mechanism.
        /// </summary>
        internal Exception? ConnectionFault { get; private set; }

        /// <summary>
        /// Sends a challenge to the client (<c>334</c>) and returns its response.
        /// </summary>
        /// <param name="challenge">The challenge, encoded with base64. It can be empty.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The line that the client sent, as it was sent: the response encoded with base64, or <c>*</c> if the client gives up.
        /// <see cref="TryDecodeBase64"/> decodes it and returns false for everything that is not a response.</returns>
        /// <exception cref="ArgumentException">The challenge contains a line break, it would be taken for the end of the reply.</exception>
        /// <exception cref="SmtpResponseException">The client did not respond in time, the session ends.</exception>
        public async Task<string?> ChallengeAsync(string challenge, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(challenge);

            if (challenge.AsSpan().ContainsAny('\r', '\n'))
            {
                throw new ArgumentException("A challenge is a single line.", nameof(challenge));
            }

            try
            {
                await _session.Pipe.Output.WriteReplyAsync(new SmtpResponse(SmtpReplyCode.ContinueWithAuth, challenge), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The connection failed, not the mechanism: the AUTH command passes the exception on as it is. A cancellation
                // is the one of the session, or the mechanism's own: it gave up on the client, the connection is as it was.
                ConnectionFault = exception;

                throw;
            }

            // the client has as much time for its response as for a command
            using var timeout = new CancellationTokenSource(_session.ServerOptions.CommandWaitTimeout, _session.TimeProvider);
            using var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);

            try
            {
                string? line = null;

                await _session.Pipe.Input.ReadLineAsync(
                    buffer =>
                    {
                        line = Encoding.ASCII.GetString(buffer.ToArray());

                        return Task.CompletedTask;
                    },
                    _session.ServerOptions.MaxLineLength,
                    cancellationTokenSource.Token).ConfigureAwait(false);

                return line;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && cancellationToken.IsCancellationRequested == false)
            {
                throw new SmtpResponseException(SmtpSession.InputTimeout, true);
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                ConnectionFault = exception;

                throw;
            }
        }

        /// <summary>
        /// Verifies a user and a password with the <see cref="IUserAuthenticator"/> of the application.
        /// </summary>
        /// <param name="user">The user.</param>
        /// <param name="password">The password.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns><see cref="AuthenticationMechanismResult.Succeeded"/> if the user authenticator accepted the credentials,
        /// <see cref="AuthenticationMechanismResult.Failed"/> if not, or if the name of the user contains a control character: the
        /// user authenticator is not asked for such a name.</returns>
        /// <exception cref="InvalidOperationException">The server has no user authenticator. A mechanism that verifies passwords says so with
        /// <see cref="AuthenticationMechanism.RequiresUserAuthenticator"/> and is then not offered by such a server.</exception>
        /// <exception cref="SmtpResponseException">The address of the client has been locked since the exchange started, too many logins
        /// from it have failed (<see cref="SmtpServerOptions.MaxAuthenticationFailuresPerClient"/>). The user authenticator is not
        /// asked and the session ends, a mechanism lets this exception pass.</exception>
        public async Task<AuthenticationMechanismResult> AuthenticateAsync(string user, string password, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(user);
            ArgumentNullException.ThrowIfNull(password);

            User = user;

            if (_session.Client is { IsLocked: true })
            {
                // Whether the address is locked has been looked at before the exchange, and the exchange takes as long as the
                // client likes. A client could start a login in every session that it has, get its address locked in one of
                // them and still have the password of each of the others verified.
                throw new SmtpResponseException(AuthCommand.TooManyAuthenticationAttempts, true);
            }

            if (SingleLine.ContainsControlCharacter(user))
            {
                // No user has such a name (RFC 4013 prohibits control characters in a name). The user authenticator is not asked:
                // a name with a NUL or a line break in it is a risk for whatever the name is passed on to.
                return AuthenticationMechanismResult.Failed(user);
            }

            var userAuthenticator = _session.Services.UserAuthenticator ?? throw new InvalidOperationException("The user authenticator is not available.");

            return await userAuthenticator.AuthenticateAsync(_session, user, password, cancellationToken).ConfigureAwait(false)
                ? AuthenticationMechanismResult.Succeeded(user)
                : AuthenticationMechanismResult.Failed(user);
        }

        /// <summary>
        /// Decodes a response of the client: text in UTF-8 that is encoded with base64.
        /// </summary>
        /// <param name="response">The response as the client sent it.</param>
        /// <param name="value">The decoded text, empty for <c>=</c> (a response without content).</param>
        /// <returns>true if the response has been decoded, false if it is not encoded with base64 (also for <c>*</c>, with which a client
        /// gives up, and for a response with white space or a control character in it).</returns>
        public static bool TryDecodeBase64([NotNullWhen(true)] string? response, [NotNullWhen(true)] out string? value)
        {
            value = null;

            if (response == null)
            {
                return false;
            }

            var encoded = response.AsSpan().Trim(" \t");

            if (encoded is "=")
            {
                value = string.Empty;

                return true;
            }

            // The decoder of .NET skips white space, also a line break, wherever it is. The line of a challenge is not read by
            // the parser of the commands, so nothing else holds it to what a response may consist of.
            foreach (var character in encoded)
            {
                if (char.IsAsciiLetterOrDigit(character) == false && character is not ('+' or '/' or '='))
                {
                    return false;
                }
            }

            // the decoded value is never longer than its Base64 encoding, a long line must not exhaust the stack
            Span<byte> buffer = encoded.Length <= 1024 ? stackalloc byte[encoded.Length] : new byte[encoded.Length];

            if (Convert.TryFromBase64Chars(encoded, buffer, out var bytesWritten) == false)
            {
                return false;
            }

            value = Encoding.UTF8.GetString(buffer.Slice(0, bytesWritten));

            return true;
        }
    }
}
