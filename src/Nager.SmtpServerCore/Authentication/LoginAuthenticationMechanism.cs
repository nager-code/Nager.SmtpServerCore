using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Authentication
{
    /// <summary>
    /// The LOGIN mechanism: the server asks for the user and then for the password.
    /// It has never been standardized but many clients only know this one.
    /// </summary>
    internal sealed class LoginAuthenticationMechanism : AuthenticationMechanism
    {
        // "Username:" and "Password:", encoded with base64
        const string UserChallenge = "VXNlcm5hbWU6";
        const string PasswordChallenge = "UGFzc3dvcmQ6";

        internal LoginAuthenticationMechanism() : base("LOGIN")
        {
        }

        /// <inheritdoc />
        public override bool RequiresUserAuthenticator => true;

        /// <inheritdoc />
        public override async Task<AuthenticationMechanismResult> AuthenticateAsync(AuthenticationExchange exchange, CancellationToken cancellationToken)
        {
            // a client can send the user with the command
            var encodedUser = exchange.InitialResponse;

            if (string.IsNullOrWhiteSpace(encodedUser))
            {
                encodedUser = await exchange.ChallengeAsync(UserChallenge, cancellationToken).ConfigureAwait(false);
            }

            if (AuthenticationExchange.TryDecodeBase64(encodedUser, out var user) == false)
            {
                return AuthenticationMechanismResult.Invalid;
            }

            var encodedPassword = await exchange.ChallengeAsync(PasswordChallenge, cancellationToken).ConfigureAwait(false);

            if (AuthenticationExchange.TryDecodeBase64(encodedPassword, out var password) == false)
            {
                return AuthenticationMechanismResult.Invalid;
            }

            return await exchange.AuthenticateAsync(user, password, cancellationToken).ConfigureAwait(false);
        }
    }
}
