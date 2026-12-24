using System;
using System.Globalization;

namespace Nager.SmtpServerCore.Mail
{
    /// <summary>
    /// Mailbox Interface
    /// </summary>
    public interface IMailbox
    {
        /// <summary>
        /// Gets the user/account name.
        /// </summary>
        string User { get; }

        /// <summary>
        /// Gets the host server. It is empty for the postmaster when the client addressed it without a domain (RCPT TO:&lt;Postmaster&gt;).
        /// </summary>
        string Host { get; }
    }

    /// <summary>
    /// Mailbox Extension Methods
    /// </summary>
    public static class MailboxExtensionMethods
    {
        /// <summary>
        /// Returns the Mailbox as an Address string.
        /// The user is quoted when it contains characters that would otherwise change the meaning of the address,
        /// e.g. the user "user@department" of the host "example.com" is returned as "user@department"@example.com (with the quotes).
        /// A mailbox without a host is returned as its user, without an @.
        /// </summary>
        /// <param name="mailbox">The mailbox to perform the operation on.</param>
        /// <returns>The address string that represents the mailbox.</returns>
        public static string? AsAddress(this IMailbox mailbox)
        {
            if (mailbox == null)
            {
                throw new ArgumentNullException(nameof(mailbox));
            }

            if (string.IsNullOrWhiteSpace(mailbox.User) && string.IsNullOrWhiteSpace(mailbox.Host))
            {
                return null;
            }

            if (string.IsNullOrEmpty(mailbox.Host))
            {
                return LocalPart.Quote(mailbox.User);
            }

            return string.Format(CultureInfo.InvariantCulture, "{0}@{1}", LocalPart.Quote(mailbox.User), mailbox.Host);
        }
    }
}
