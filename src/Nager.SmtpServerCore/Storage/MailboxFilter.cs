using Nager.SmtpServerCore.Mail;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Storage
{
    /// <summary>
    /// Mailbox Filter
    /// </summary>
    public abstract class MailboxFilter : IMailboxFilter
    {
        /// <summary>
        /// A mailbox filter that accepts every sender and every recipient.
        /// </summary>
        public static readonly IMailboxFilter Default = new DefaultMailboxFilter();

        /// <inheritdoc />
        public virtual Task<MailboxFilterResult> CanAcceptFromAsync(
            ISessionContext context,
            IMailbox @from,
            long size,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(MailboxFilterResult.Accepted);
        }

        /// <inheritdoc />
        public virtual Task<MailboxFilterResult> CanDeliverToAsync(
            ISessionContext context,
            IMailbox to,
            IMailbox @from,
            CancellationToken cancellationToken)
        {
            return Task.FromResult(MailboxFilterResult.Accepted);
        }

        sealed class DefaultMailboxFilter : MailboxFilter { }
    }
}
