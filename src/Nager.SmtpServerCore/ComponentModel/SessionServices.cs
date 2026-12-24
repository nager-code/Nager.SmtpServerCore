using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Storage;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.ComponentModel
{
    /// <summary>
    /// The services of the application for one session. A service is resolved once, when the session needs it for the first time.
    /// </summary>
    internal abstract class SessionServices
    {
        /// <summary>
        /// Gets the store that receives the messages.
        /// </summary>
        internal abstract IMessageStore MessageStore { get; }

        /// <summary>
        /// Gets the filter that decides which senders and recipients are accepted.
        /// </summary>
        internal abstract IMailboxFilter MailboxFilter { get; }

        /// <summary>
        /// Gets the authenticator that verifies the credentials of a user, null if the application has none.
        /// </summary>
        internal abstract IUserAuthenticator? UserAuthenticator { get; }

        /// <summary>
        /// Gets the factory that creates the commands.
        /// </summary>
        internal abstract ISmtpCommandFactory CommandFactory { get; }

        /// <summary>
        /// Releases the services that have been created for the session.
        /// </summary>
        /// <returns>A task that completes when the services have been released.</returns>
        internal virtual ValueTask DisposeAsync()
        {
            return ValueTask.CompletedTask;
        }
    }
}
