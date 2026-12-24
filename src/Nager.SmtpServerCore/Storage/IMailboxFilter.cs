using Nager.SmtpServerCore.Mail;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Storage
{
    /// <summary>
    /// Mailbox Filter Interface
    /// </summary>
    public interface IMailboxFilter
    {
        /// <summary>
        /// Decides whether the given mailbox is accepted as a sender.
        /// </summary>
        /// <param name="context">The session context.</param>
        /// <param name="from">The mailbox to test.</param>
        /// <param name="size">The size of the message that the client announced with the SIZE parameter, 0 if it did not.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns><see cref="MailboxFilterResult.Accepted"/>, <see cref="MailboxFilterResult.Rejected"/> or a rejection with a reply
        /// of its own (<see cref="MailboxFilterResult.Reject"/>). A method can also return true or false.</returns>
        Task<MailboxFilterResult> CanAcceptFromAsync(
            ISessionContext context,
            IMailbox from,
            long size,
            CancellationToken cancellationToken);

        /// <summary>
        /// Decides whether the given mailbox is accepted as a recipient of the given sender.
        /// </summary>
        /// <param name="context">The session context.</param>
        /// <param name="to">The mailbox to test.</param>
        /// <param name="from">The sender's mailbox.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns><see cref="MailboxFilterResult.Accepted"/>, <see cref="MailboxFilterResult.Rejected"/> or a rejection with a reply
        /// of its own (<see cref="MailboxFilterResult.Reject"/>). A method can also return true or false.</returns>
        Task<MailboxFilterResult> CanDeliverToAsync(
            ISessionContext context,
            IMailbox to,
            IMailbox from,
            CancellationToken cancellationToken);
    }
}
