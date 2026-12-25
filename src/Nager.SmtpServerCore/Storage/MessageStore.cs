using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Protocol;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Storage
{
    /// <summary>
    /// A message store that gets the complete message in memory. A store that reads the message while the client sends it,
    /// e.g. to write it to a file, implements <see cref="IMessageStore"/>.
    /// </summary>
    public abstract class MessageStore : IMessageStore
    {
        /// <summary>
        /// A message store that accepts every message with "250 Ok" and discards it, for a server that is only a sink (e.g. in tests).
        /// The server has no default store: a message is only discarded when the application says so.
        /// </summary>
        public static readonly IMessageStore Null = new NullMessageStore();

        /// <summary>
        /// Save the given message to the underlying storage system.
        /// </summary>
        /// <param name="context">The session level context.</param>
        /// <param name="transaction">The SMTP message transaction to store.</param>
        /// <param name="buffer">The buffer that contains the message content. It is only valid during the call.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The response code to return that indicates the result of the message being saved.</returns>
        public abstract Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer, CancellationToken cancellationToken);

        /// <inheritdoc />
        async Task<SmtpResponse> IMessageStore.SaveAsync(ISessionContext context, IMessageTransaction transaction, Stream message, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(message);

            var blocks = new List<byte[]>();

            try
            {
                var segments = new ByteArraySegmentList();

                // The store is called with a message that has been received completely and is accepted,
                // reading fails for every other one.
                while (true)
                {
                    // a small message needs one small block, a large one few large blocks
                    var block = ArrayPool<byte>.Shared.Rent(Math.Min(4096 << Math.Min(blocks.Count, 8), 1024 * 1024));
                    blocks.Add(block);

                    var length = 0;

                    while (length < block.Length)
                    {
                        var count = await message.ReadAsync(block.AsMemory(length), cancellationToken).ConfigureAwait(false);

                        if (count == 0)
                        {
                            break;
                        }

                        length += count;
                    }

                    if (length > 0)
                    {
                        segments.Append(block.AsMemory(0, length));
                    }

                    if (length < block.Length)
                    {
                        break;
                    }
                }

                return await SaveAsync(context, transaction, segments.Build(), cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                foreach (var block in blocks)
                {
                    ArrayPool<byte>.Shared.Return(block);
                }
            }
        }

        sealed class NullMessageStore : IMessageStore
        {
            /// <inheritdoc />
            public Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, Stream message, CancellationToken cancellationToken)
            {
                // the server reads a message that the store did not read
                return Task.FromResult(SmtpResponse.Ok);
            }
        }
    }
}
