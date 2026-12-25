using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Authentication
{
    /// <summary>
    /// The PLAIN mechanism (RFC 4616): one response with the identity to act as, the user and the password, separated by NUL.
    /// </summary>
    internal sealed class PlainAuthenticationMechanism : AuthenticationMechanism
    {
        internal PlainAuthenticationMechanism() : base("PLAIN")
        {
        }

        /// <inheritdoc />
        public override bool RequiresUserAuthenticator => true;

        /// <inheritdoc />
        public override async Task<AuthenticationMechanismResult> AuthenticateAsync(AuthenticationExchange exchange, CancellationToken cancellationToken)
        {
            var response = exchange.InitialResponse;

            if (string.IsNullOrWhiteSpace(response))
            {
                response = await exchange.ChallengeAsync(" ", cancellationToken).ConfigureAwait(false);
            }

            if (AuthenticationExchange.TryDecodeBase64(response, out var message) == false)
            {
                return AuthenticationMechanismResult.Invalid;
            }

            var parts = message.Split('\0');

            if (parts.Length != 3)
            {
                return AuthenticationMechanismResult.Invalid;
            }

            // the user authenticator is not told on whose behalf the user wants to act,
            // the login is only accepted when the user acts for themselves
            if (parts[0].Length > 0 && parts[0] != parts[1])
            {
                return AuthenticationMechanismResult.Invalid;
            }

            return await exchange.AuthenticateAsync(parts[1], parts[2], cancellationToken).ConfigureAwait(false);
        }
    }
}
