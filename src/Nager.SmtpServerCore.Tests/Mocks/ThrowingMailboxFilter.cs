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

        public Task<bool> CanAcceptFromAsync(ISessionContext context, IMailbox from, int size, CancellationToken cancellationToken)
            => _acceptSender ? Task.FromResult(true) : throw _exception;

        public Task<bool> CanDeliverToAsync(ISessionContext context, IMailbox to, IMailbox from, CancellationToken cancellationToken)
            => throw _exception;
    }
}
