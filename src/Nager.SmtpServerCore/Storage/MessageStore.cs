using Nager.SmtpServerCore.Protocol;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Storage
{
    /// <summary>
    /// Message Store
    /// </summary>
    public abstract class MessageStore : IMessageStore
    {
        /// <summary>
        /// A message store that accepts every message with "250 Ok" and discards it, for a server that is only a sink (e.g. in tests).
        /// The server has no default store: a message is only discarded when the application says so.
        /// </summary>
        public static readonly IMessageStore Null = new NullMessageStore();

        /// <inheritdoc />
        public abstract Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer, CancellationToken cancellationToken);

        sealed class NullMessageStore : MessageStore
        {
            /// <inheritdoc />
            public override Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer, CancellationToken cancellationToken)
            {
                return Task.FromResult(SmtpResponse.Ok);
            }
        }
    }
}
