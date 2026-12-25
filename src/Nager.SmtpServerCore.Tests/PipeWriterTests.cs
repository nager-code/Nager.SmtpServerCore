using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Protocol;
using System;
using System.IO;
using System.IO.Pipelines;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    public sealed class PipeWriterTests
    {
        /// <summary>
        /// A connection on which a write is done at the very moment at which the token of the write is cancelled.
        /// </summary>
        sealed class CancelsWhenWritten : MemoryStream
        {
            public CancellationTokenSource? Cancellation { get; set; }

            public override Task FlushAsync(CancellationToken cancellationToken)
            {
                // the bytes are out, the cancellation comes too late for them (a socket has nothing to flush and does not look at the token)
                Cancellation?.Cancel();
                Cancellation = null;

                return Task.CompletedTask;
            }
        }

        [Fact]
        public async Task WriteReplyAsync_WritesTheReply_AfterAFlushWhoseTokenWasCancelledTooLate()
        {
            using var stream = new CancelsWhenWritten();
            var writer = PipeWriter.Create(stream);

            using var session = new CancellationTokenSource();
            stream.Cancellation = session;

            // the reply is written although its token is cancelled at that moment
            var first = await writer.WriteReplyAsync(SmtpResponse.Ok, session.Token);

            Assert.False(first.IsCanceled);
            Assert.True(session.IsCancellationRequested);

            // The writer of a stream cancels a flush through a token of its own, and the cancellation that came too late
            // was still pending: the farewell of a session was not written, without an exception.
            var second = await writer.WriteReplyAsync(new SmtpResponse(SmtpReplyCode.ServiceUnavailable, "The session has been cancelled."), CancellationToken.None);

            Assert.False(second.IsCanceled);
            Assert.Equal("250 Ok\r\n421 The session has been cancelled.\r\n", Encoding.ASCII.GetString(stream.ToArray()));
        }

        [Fact]
        public async Task WriteReplyAsync_WritesTheReply_AlthoughACancellationIsPending()
        {
            using var stream = new MemoryStream();
            var writer = PipeWriter.Create(stream);

            writer.CancelPendingFlush();

            var result = await writer.WriteReplyAsync(SmtpResponse.Ok, CancellationToken.None);

            Assert.False(result.IsCanceled);
            Assert.Equal("250 Ok\r\n", Encoding.ASCII.GetString(stream.ToArray()));
        }

        [Fact]
        public async Task WriteReplyAsync_IsCancelledByItsToken()
        {
            using var stream = new MemoryStream();
            var writer = PipeWriter.Create(stream);

            writer.CancelPendingFlush();

            // the pending cancellation does not hide the cancellation of the reply itself
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await writer.WriteReplyAsync(SmtpResponse.Ok, new CancellationToken(true)));

            Assert.Equal(0, stream.Length);
        }
    }
}
