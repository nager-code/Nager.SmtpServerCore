using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Storage;
using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Tests.Mocks
{
    /// <summary>
    /// A store that owns a resource, e.g. a database connection, and cannot be used after it has been disposed.
    /// </summary>
    internal sealed class DisposableMessageStore : MessageStore, IDisposable
    {
        int _messages;

        public bool IsDisposed { get; private set; }

        public int Messages => Volatile.Read(ref _messages);

        public override Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer, CancellationToken cancellationToken)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);

            Interlocked.Increment(ref _messages);

            return Task.FromResult(SmtpResponse.Ok);
        }

        public void Dispose() => IsDisposed = true;
    }
}
