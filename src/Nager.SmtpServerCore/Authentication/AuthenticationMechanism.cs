using Nager.SmtpServerCore.Protocol;
using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Authentication
{
    /// <summary>
    /// A mechanism of the AUTH command (a SASL mechanism, RFC 4954): it conducts the exchange with the client and says who has authenticated.
    /// The AUTH command does everything that is the same for all mechanisms: it counts the failed attempts, replies to the client
    /// and reports the outcome.
    /// </summary>
    /// <remarks>
    /// The server has <see cref="Plain"/> and <see cref="Login"/>. Another mechanism, e.g. XOAUTH2, derives from this class and is
    /// added with <see cref="SmtpServerOptionsBuilder.AuthenticationMechanisms(AuthenticationMechanism[])"/>. A mechanism is used by
    /// all sessions at the same time, it keeps the state of an exchange in its method and not in its fields.
    /// </remarks>
    public abstract class AuthenticationMechanism
    {
        readonly byte[] _name;

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="name">The name of the mechanism as it is announced to the client and sent with the AUTH command, e.g. XOAUTH2:
        /// up to 20 letters, digits, hyphens and underscores.</param>
        /// <exception cref="ArgumentException">The name is not the name of a mechanism.</exception>
        protected AuthenticationMechanism(string name)
        {
            ArgumentNullException.ThrowIfNull(name);

            if (IsName(name) == false)
            {
                throw new ArgumentException($"'{name}' is not the name of an authentication mechanism. A name has up to 20 letters, digits, hyphens and underscores.", nameof(name));
            }

            Name = name.ToUpperInvariant();
            _name = Encoding.ASCII.GetBytes(Name);
        }

        /// <summary>
        /// The PLAIN mechanism (RFC 4616): the client sends the user and the password in one response.
        /// The credentials are verified by the <see cref="IUserAuthenticator"/>.
        /// </summary>
        public static AuthenticationMechanism Plain { get; } = new PlainAuthenticationMechanism();

        /// <summary>
        /// The LOGIN mechanism: the server asks for the user and for the password.
        /// The credentials are verified by the <see cref="IUserAuthenticator"/>.
        /// </summary>
        public static AuthenticationMechanism Login { get; } = new LoginAuthenticationMechanism();

        /// <summary>
        /// Gets the name of the mechanism in upper case.
        /// </summary>
        public string Name { get; }

        /// <summary>
        /// Gets a value indicating whether the mechanism verifies a password with the <see cref="IUserAuthenticator"/> of the application
        /// (<see cref="AuthenticationExchange.AuthenticateAsync"/>). Such a mechanism is not offered by a server without a user authenticator.
        /// </summary>
        public virtual bool RequiresUserAuthenticator => false;

        /// <summary>
        /// Conducts the exchange with the client.
        /// </summary>
        /// <param name="exchange">The exchange: the response that the client sent with the command and the way to send it a challenge.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns><see cref="AuthenticationMechanismResult.Succeeded"/> with the user that has authenticated,
        /// <see cref="AuthenticationMechanismResult.Failed"/> if the credentials are wrong, which counts as a failed attempt,
        /// or <see cref="AuthenticationMechanismResult.Invalid"/> if what the client sent cannot be read.</returns>
        /// <remarks>
        /// An exception means that the credentials could not be verified, e.g. because a service is not available. The client is told
        /// to try again later (<c>454</c>), the attempt does not count as failed and the exception is reported like the failure of
        /// every other service of the application.
        /// </remarks>
        public abstract Task<AuthenticationMechanismResult> AuthenticateAsync(AuthenticationExchange exchange, CancellationToken cancellationToken);

        /// <summary>
        /// Returns a value indicating whether the text is the name of the mechanism, the case of the letters is not significant.
        /// </summary>
        /// <param name="name">The word that follows AUTH on the line of the command.</param>
        /// <returns>true if the text is the name of the mechanism, false if not.</returns>
        internal bool IsNamed(ReadOnlySpan<byte> name)
        {
            // a digit, a hyphen or an underscore of the name could only be taken for a control character, and a line with one never gets here
            return SmtpSyntax.IsWord(name, _name);
        }

        static bool IsName(string name)
        {
            if (name.Length is 0 or > 20)
            {
                return false;
            }

            foreach (var character in name)
            {
                if (char.IsAsciiLetterOrDigit(character) == false && character != '-' && character != '_')
                {
                    return false;
                }
            }

            return true;
        }
    }
}
