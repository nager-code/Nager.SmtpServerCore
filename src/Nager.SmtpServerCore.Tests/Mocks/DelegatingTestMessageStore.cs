using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Storage;
using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Tests.Mocks
{
    /// <summary>
    /// A store that runs the given function for every message, e.g. to take some time.
    /// </summary>
    internal sealed class DelegatingTestMessageStore : MessageStore
    {
        readonly Func<CancellationToken, Task> _save;

        public DelegatingTestMessageStore(Func<CancellationToken, Task> save)
        {
            _save = save;
        }

        public override async Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer, CancellationToken cancellationToken)
        {
            await _save(cancellationToken);

            return SmtpResponse.Ok;
        }
    }
}
