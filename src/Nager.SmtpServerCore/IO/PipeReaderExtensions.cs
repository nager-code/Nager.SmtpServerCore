using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Text;
using System;
using System.Buffers;
using System.IO.Pipelines;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.IO
{
    internal static class PipeReaderExtensions
    {
        // ReSharper disable once InconsistentNaming
        static readonly byte[] CRLF = { 13, 10 };

        /// <summary>
        /// Read from the reader until the sequence is found.
        /// </summary>
        /// <param name="reader">The reader to read from.</param>
        /// <param name="sequence">The sequence to find to terminate the read operation.</param>
        /// <param name="func">The callback to execute to process the buffer. It is not called when the connection ends before the sequence has been found.</param>
        /// <param name="maxLength">The maximum number of bytes that may precede the sequence, 0 for no limit.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The value that was read from the buffer.</returns>
        static async ValueTask ReadUntilAsync(PipeReader reader, byte[] sequence, Func<ReadOnlySequence<byte>, Task> func, long maxLength, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(reader);

            // where the search continues when more has arrived, what has been searched is not searched again
            SequencePosition? searched = null;

            while (true)
            {
                var read = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                var buffer = read.Buffer;
                var head = searched ?? buffer.Start;

                if (buffer.TryFind(sequence, ref head, out var tail))
                {
                    var found = buffer.Slice(buffer.Start, head);

                    if (maxLength > 0 && found.Length > maxLength)
                    {
                        throw new SmtpResponseException(SmtpResponse.LineTooLong, true);
                    }

                    try
                    {
                        await func(found).ConfigureAwait(false);
                    }
                    finally
                    {
                        reader.AdvanceTo(tail);
                    }

                    return;
                }

                if (maxLength > 0 && buffer.Length > maxLength)
                {
                    // the sequence has not been found yet and the buffered data already exceeds the limit,
                    // the data is not consumed any further otherwise a client could make the server buffer an unbounded amount of data
                    throw new SmtpResponseException(SmtpResponse.LineTooLong, true);
                }

                reader.AdvanceTo(buffer.Start, buffer.End);

                if (read.IsCompleted)
                {
                    // the connection has ended, what it left behind is not what has been looked for
                    return;
                }

                if (read.IsCanceled)
                {
                    // Somebody asked a read to end (PipeReader.CancelPendingRead, which the reader of a stream also does when the token
                    // of a read is cancelled) and was too late for the read that was meant: that one had its data already. The
                    // request then ends the next read, this one, although nothing is wrong with it. Whoever wants to end this
                    // read does it with its token, otherwise the wait goes on.
                    cancellationToken.ThrowIfCancellationRequested();
                }

                searched = head.GetObject() != null ? head : null;
            }
        }

        /// <summary>
        /// Reads a line from the reader.
        /// </summary>
        /// <param name="reader">The reader to read from.</param>
        /// <param name="func">The action to process the buffer.</param>
        /// <param name="maxLineLength">The maximum number of bytes allowed in a line (excluding the CRLF), 0 for no limit.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that can be used to wait on the operation on complete.</returns>
        internal static ValueTask ReadLineAsync(this PipeReader reader, Func<ReadOnlySequence<byte>, Task> func, int maxLineLength, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(reader);

            return ReadUntilAsync(reader, CRLF, func, maxLineLength, cancellationToken);
        }

        /// <summary>
        /// Reads a line from the reader.
        /// </summary>
        /// <param name="reader">The reader to read from.</param>
        /// <param name="maxLineLength">The maximum number of bytes allowed in a line (excluding the CRLF), 0 for no limit.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that can be used to wait on the operation on complete.</returns>
        internal static ValueTask<string> ReadLineAsync(this PipeReader reader, int maxLineLength, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(reader);

            return reader.ReadLineAsync(Encoding.ASCII, maxLineLength, cancellationToken);
        }

        /// <summary>
        /// Reads a line from the reader.
        /// </summary>
        /// <param name="reader">The reader to read from.</param>
        /// <param name="encoding">The encoding to use when converting the input.</param>
        /// <param name="maxLineLength">The maximum number of bytes allowed in a line (excluding the CRLF), 0 for no limit.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that can be used to wait on the operation on complete.</returns>
        internal static async ValueTask<string> ReadLineAsync(this PipeReader reader, Encoding encoding, int maxLineLength, CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(reader);

            var text = string.Empty;

            await reader.ReadLineAsync(
                buffer =>
                {
                    text = StringUtil.Create(buffer, encoding);

                    return Task.CompletedTask;
                },
                maxLineLength,
                cancellationToken).ConfigureAwait(false);

            return text;
        }
    }
}

