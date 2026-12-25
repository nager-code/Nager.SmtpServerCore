using Nager.SmtpServerCore.IO;
using System;
using System.Buffers;
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests.Helpers
{
    /// <summary>
    /// Reads the content of a message the way the DATA command does, for the tests of how a message is read from a connection.
    /// </summary>
    internal static class MessageReader
    {
        /// <summary>
        /// Reads a dot terminated block (the message content) from the reader.
        /// </summary>
        /// <param name="reader">The reader to read from.</param>
        /// <param name="func">The action to process the content, it is not called when the connection ends before the message does.</param>
        /// <param name="maxMessageSizeOptions">Handling of MaxMessageSize, this is the only limit that applies to the block.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <param name="rejectBareNewlines">true if a message with a bare CR or LF is not accepted.</param>
        internal static async ValueTask ReadDotBlockAsync(
            this PipeReader reader,
            Func<ReadOnlySequence<byte>, Task> func,
            MaxMessageSizeOptions maxMessageSizeOptions,
            CancellationToken cancellationToken = default,
            bool rejectBareNewlines = false)
        {
            await using var message = new MessageStream(reader, maxMessageSizeOptions, rejectBareNewlines);
            using var content = new MemoryStream();

            try
            {
                // a few bytes at a time, the content must not depend on the size of the buffer that it is read into
                var buffer = new byte[7];

                while (true)
                {
                    var count = await message.ReadAsync(buffer, cancellationToken);

                    if (count == 0)
                    {
                        break;
                    }

                    content.Write(buffer, 0, count);
                }
            }
            catch (EndOfStreamException) when (message.IsConnectionClosed)
            {
                return;
            }

            Assert.True(message.IsCompleted);
            Assert.Equal(content.Length, message.Size);

            await func(new ReadOnlySequence<byte>(content.ToArray()));
        }
    }
}
