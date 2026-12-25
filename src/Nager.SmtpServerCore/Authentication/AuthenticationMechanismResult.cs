using System;

namespace Nager.SmtpServerCore.Authentication
{
    /// <summary>
    /// How the exchange of an <see cref="AuthenticationMechanism"/> with a client ended.
    /// </summary>
    public sealed class AuthenticationMechanismResult
    {
        AuthenticationMechanismResult(bool isAuthenticated, bool isInvalid, string? user)
        {
            IsAuthenticated = isAuthenticated;
            IsInvalid = isInvalid;
            User = user;
        }

        /// <summary>
        /// What the client sent is not a response of the mechanism, e.g. it is not encoded with base64 or the client has given up
        /// with <c>*</c>. The client gets <c>501</c>. Nobody tried to log in, so it does not count as a failed attempt.
        /// </summary>
        public static AuthenticationMechanismResult Invalid { get; } = new AuthenticationMechanismResult(false, true, null);

        /// <summary>
        /// Gets a value indicating whether the client has authenticated.
        /// </summary>
        public bool IsAuthenticated { get; }

        /// <summary>
        /// Gets the user: the one that has authenticated, or the one that the client tried to log in as, if it is known.
        /// </summary>
        public string? User { get; }

        /// <summary>
        /// The response of the client could not be read.
        /// </summary>
        internal bool IsInvalid { get; }

        /// <summary>
        /// The client has authenticated.
        /// </summary>
        /// <param name="user">The user that has authenticated, the session knows the client by this name from now on.</param>
        /// <returns>The result of the exchange.</returns>
        public static AuthenticationMechanismResult Succeeded(string user)
        {
            ArgumentNullException.ThrowIfNull(user);

            return new AuthenticationMechanismResult(true, false, user);
        }

        /// <summary>
        /// The credentials are wrong. The client gets <c>535</c> and the attempt counts,
        /// the session ends after <see cref="SmtpServerOptions.MaxAuthenticationAttempts"/> of them.
        /// </summary>
        /// <param name="user">The user that the client tried to log in as, for the log. null if it is not known.</param>
        /// <returns>The result of the exchange.</returns>
        public static AuthenticationMechanismResult Failed(string? user = null)
        {
            return new AuthenticationMechanismResult(false, false, user);
        }
    }
}
