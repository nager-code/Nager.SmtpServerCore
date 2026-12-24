using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Storage;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Tests.Mocks
{
    /// <summary>
    /// A store with a mistake: it does not say whether the message has been stored.
    /// </summary>
    internal sealed class NullResponseMessageStore : MessageStore
    {
        public override Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer, CancellationToken cancellationToken)
            => Task.FromResult<SmtpResponse>(null!);
    }
}
