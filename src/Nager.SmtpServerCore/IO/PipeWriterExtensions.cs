using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Text;
using System;
using System.IO.Pipelines;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.IO
{
    /// <summary>
    /// Pipe Writer Extensions
    /// </summary>
    public static class PipeWriterExtensions
    {
        /// <summary>
        /// Write a line of text to the pipe.
        /// </summary>
        /// <param name="writer">The writer to perform the operation on.</param>
        /// <param name="text">The text to write to the writer.</param>
        internal static void WriteLine(this PipeWriter writer, string text)
        {
            ArgumentNullException.ThrowIfNull(writer);

            WriteLine(writer, Encoding.ASCII, text);
        }

        /// <summary>
        /// Write a line of text to the writer.
        /// </summary>
        /// <param name="writer">The writer to perform the operation on.</param>
        /// <param name="encoding">The encoding to use for the text.</param>
        /// <param name="text">The text to write to the writer.</param>
        static void WriteLine(this PipeWriter writer, Encoding encoding, string text)
        {
            ArgumentNullException.ThrowIfNull(writer);

            int byteCount = encoding.GetByteCount(text);
            Span<byte> span = writer.GetSpan(byteCount + 2);
            int bytesWritten = encoding.GetBytes(text, span);

            span[bytesWritten] = 13;     // CR
            span[bytesWritten + 1] = 10; // LF

            writer.Advance(bytesWritten + 2);
        }

        /// <summary>
        /// Write a reply to the client.
        /// </summary>
        /// <param name="writer">The writer to perform the operation on.</param>
        /// <param name="response">The response to write.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task which performs the operation.</returns>
        public static ValueTask<FlushResult> WriteReplyAsync(this PipeWriter writer, SmtpResponse response, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(writer);

            writer.WriteReply(response);

            return writer.FlushReplyAsync(cancellationToken);
        }

        /// <summary>
        /// Writes a reply without sending it, <see cref="FlushReplyAsync"/> sends it.
        /// </summary>
        /// <param name="writer">The writer to perform the operation on.</param>
        /// <param name="response">The response to write.</param>
        internal static void WriteReply(this PipeWriter writer, SmtpResponse response)
        {
            // A reply is one line. A message that was built with text of the client must not start a second reply:
            // the client would take it for the reply to its next command.
            writer.WriteLine($"{(int)response.ReplyCode} {SingleLine.WithoutControlCharacters(response.Message)}");
        }

        /// <summary>
        /// Sends what has been written to the client.
        /// </summary>
        /// <param name="writer">The writer to perform the operation on.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task which performs the operation.</returns>
        /// <remarks>
        /// The writer of a stream cancels a flush through a token of its own (<see cref="PipeWriter.CancelPendingFlush"/>). When the token of a
        /// flush is cancelled at the moment at which the flush is done, that cancellation stays pending and hits the next flush: it returns
        /// without an exception and without having sent anything. That next flush is the farewell of a session that has been cancelled.
        /// </remarks>
        internal static async ValueTask<FlushResult> FlushReplyAsync(this PipeWriter writer, CancellationToken cancellationToken)
        {
            // A flush whose token is cancelled already is not started, the reply stays in the buffer and whoever ends the session can
            // still send it. Started, it would be lost on a connection with TLS, and everything after it as well: the reply is
            // encrypted before the connection refuses to send it, and the client cannot read a record that follows a missing one.
            cancellationToken.ThrowIfCancellationRequested();

            var result = await writer.FlushAsync(cancellationToken).ConfigureAwait(false);

            if (result.IsCanceled)
            {
                // the pending cancellation is used up and the reply is still in the buffer of the writer
                result = await writer.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            return result;
        }
    }
}
