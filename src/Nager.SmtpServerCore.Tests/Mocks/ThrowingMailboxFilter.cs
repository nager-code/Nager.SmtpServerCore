using Nager.SmtpServerCore.Mail;
using Nager.SmtpServerCore.Storage;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Tests.Mocks
{
    /// <summary>
    /// A mailbox filter that cannot decide, e.g. because its database is not available.
    /// </summary>
    internal sealed class ThrowingMailboxFilter : IMailboxFilter
    {
        readonly Exception _exception;
        readonly bool _acceptSender;

        public ThrowingMailboxFilter(Exception exception, bool acceptSender = false)
        {
            _exception = exception;
            _acceptSender = acceptSender;
        }

        public Task<MailboxFilterResult> CanAcceptFromAsync(ISessionContext context, IMailbox from, long size, CancellationToken cancellationToken)
            => _acceptSender ? Task.FromResult(MailboxFilterResult.Accepted) : throw _exception;

        public Task<MailboxFilterResult> CanDeliverToAsync(ISessionContext context, IMailbox to, IMailbox from, CancellationToken cancellationToken)
            => throw _exception;
    }
}
