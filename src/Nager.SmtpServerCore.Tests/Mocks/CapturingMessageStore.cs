using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Storage;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Tests.Mocks
{
    /// <summary>
    /// Keeps the content of the received messages exactly as it has been passed to the store.
    /// </summary>
    internal sealed class CapturingMessageStore : MessageStore
    {
        public List<string> Messages { get; } = new();

        public override Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer, CancellationToken cancellationToken)
        {
            Messages.Add(Encoding.UTF8.GetString(buffer.ToArray()));

            return Task.FromResult(SmtpResponse.Ok);
        }
    }
}
