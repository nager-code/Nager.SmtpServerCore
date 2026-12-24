namespace Nager.SmtpServerCore.Mail
{
    /// <summary>
    /// Mailbox
    /// </summary>
    public sealed class Mailbox : IMailbox
    {
        /// <summary>
        /// Empty Mailbox
        /// </summary>
        public static readonly IMailbox Empty = new Mailbox(string.Empty, string.Empty);

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="user">The user/account name.</param>
        /// <param name="host">The host server.</param>
        public Mailbox(string user, string host)
        {
            User = user;
            Host = host;
        }

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="address">The email address to create the mailbox from, e.g. as returned by <see cref="MailboxExtensionMethods.AsAddress"/>. An address without an @ is taken as a user without a host.</param>
        public Mailbox(string address)
        {
            // the host cannot contain an @, the user can when it is quoted: "user@department"@example.com
            var index = address.LastIndexOf('@');

            // an address without a host is the user only, this is how the postmaster can be addressed
            var user = (index < 0 ? address : address.Substring(0, index)).Trim();

            User = LocalPart.IsQuoted(user) ? LocalPart.Unquote(user) : user.Replace(" ", string.Empty);
            Host = index < 0 ? string.Empty : address.Substring(index + 1).Replace(" ", string.Empty);
        }

        /// <summary>
        /// Gets the user/account name.
        /// </summary>
        public string User { get; }

        /// <summary>
        /// Gets the host server.
        /// </summary>
        public string Host { get; }
    }
}
