using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Tests.Mocks;
using System;
using System.IO;
using System.IO.Pipelines;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies the stream that a message store reads the content of a message from.
    /// </summary>
    public sealed class MessageStreamTests
    {
        static CancellationToken Cancellation => TestContext.Current.CancellationToken;

        static MessageStream Create(string sent, int maxSize = 0, bool rejectBareNewlines = false)
        {
            return Create(PipeReader.Create(new MemoryStream(Encoding.Latin1.GetBytes(sent))), maxSize, rejectBareNewlines);
        }

        static MessageStream Create(PipeReader reader, int maxSize = 0, bool rejectBareNewlines = false)
        {
            return new MessageStream(reader, new MaxMessageSizeOptions(MaxMessageSizeHandling.Strict, maxSize), rejectBareNewlines);
        }

        static async Task<string> ReadAsync(Stream stream, int bufferSize)
        {
            var content = new MemoryStream();
            var buffer = new byte[bufferSize];
            int count;

            while ((count = await stream.ReadAsync(buffer, Cancellation)) > 0)
            {
                content.Write(buffer, 0, count);
            }

            return Encoding.Latin1.GetString(content.ToArray());
        }

        [Theory]
        [InlineData(".\r\n", "")]
        [InlineData("\r\n.\r\n", "")]
        [InlineData("a\r\n.\r\n", "a")]
        [InlineData("a\r\n\r\n.\r\n", "a\r\n")]
        [InlineData("first\r\nsecond\r\n.\r\n", "first\r\nsecond")]
        [InlineData("..\r\n.\r\n", ".")]
        [InlineData("..first\r\n..\r\n...three\r\n.\r\n", ".first\r\n.\r\n..three")]
        [InlineData("a..b\r\n. c\r\n.\r\n", "a..b\r\n. c")]
        [InlineData(".a\r\n.b\r\n.\r\n", ".a\r\n.b")]
        [InlineData("a\r\n.\r\r\n.\r\n", "a\r\n.\r")]
        [InlineData("a\r\n.\n\r\n.\r\n", "a\r\n.\n")]
        [InlineData("a\rb\nc\r\r\n.\r\n", "a\rb\nc\r")]
        [InlineData("\r\n\r\n..\r\n\r\n.\r\n", "\r\n\r\n.\r\n")]
        public async Task Content_IsTheSameHoweverItArrivesAndIsRead(string sent, string expected)
        {
            var data = Encoding.Latin1.GetBytes(sent + "NOOP\r\n");

            // the data arrives in up to three parts and is read into buffers of every small size
            for (var first = 0; first <= data.Length; first++)
            {
                for (var second = first; second <= data.Length; second += 3)
                {
                    for (var bufferSize = 1; bufferSize <= 6; bufferSize++)
                    {
                        var reader = PipeReader.Create(
                            new ChunkedStream(data[..first], data[first..second], data[second..]),
                            new StreamPipeReaderOptions(bufferSize: 16, minimumReadSize: 1));

                        await using var stream = Create(reader);

                        var content = await ReadAsync(stream, bufferSize);

                        Assert.True(expected == content, $"{first} + {second - first} + {data.Length - second} bytes, read {bufferSize} at a time: '{content}'");
                        Assert.True(stream.IsCompleted);
                        Assert.Equal(expected.Length, stream.Size);

                        // nothing has been read beyond the end of the message
                        Assert.Equal("NOOP", await reader.ReadLineAsync(new MaxMessageSizeOptions(), 0, Cancellation));
                    }
                }
            }
        }

        [Fact]
        public async Task Stream_EndsWithTheMessageAndStaysAtItsEnd()
        {
            await using var stream = Create("abc\r\n.\r\nQUIT\r\n");

            Assert.Equal("abc", await ReadAsync(stream, 100));
            Assert.Equal(0, await stream.ReadAsync(new byte[10], Cancellation));
            Assert.Equal(-1, stream.ReadByte());
        }

        [Fact]
        public void Stream_CanBeReadSynchronously()
        {
            using var stream = Create("..a\r\nb\r\n.\r\n");

            var content = new StringBuilder();
            int value;

            while ((value = stream.ReadByte()) >= 0)
            {
                content.Append((char)value);
            }

            Assert.Equal(".a\r\nb", content.ToString());
        }

        [Fact]
        public async Task Stream_IsForReadingOnly()
        {
            await using var stream = Create("abc\r\n.\r\n");

            Assert.True(stream.CanRead);
            Assert.False(stream.CanSeek);
            Assert.False(stream.CanWrite);
            Assert.Throws<NotSupportedException>(() => stream.Length);
            Assert.Throws<NotSupportedException>(() => stream.Position);
            Assert.Throws<NotSupportedException>(() => stream.Position = 0);
            Assert.Throws<NotSupportedException>(() => stream.Seek(0, SeekOrigin.Begin));
            Assert.Throws<NotSupportedException>(() => stream.SetLength(0));
            Assert.Throws<NotSupportedException>(() => stream.Write(new byte[1], 0, 1));

            // a read into an empty buffer reads nothing and is not the end of the message
            Assert.Equal(0, await stream.ReadAsync(Memory<byte>.Empty, Cancellation));
            Assert.Equal("abc", await ReadAsync(stream, 2));
        }

        [Fact]
        public async Task MessageWithoutEnd_FailsEveryRead()
        {
            await using var stream = Create("Subject: test\r\n\r\nHello\r\n.");

            // what has been read is not the message, the stream must not end as if it were
            var exception = await Assert.ThrowsAsync<EndOfStreamException>(() => ReadAsync(stream, 100));

            Assert.True(stream.IsConnectionClosed);
            Assert.False(stream.IsCompleted);
            Assert.Same(exception, stream.Fault);
            Assert.Same(exception, await Assert.ThrowsAsync<EndOfStreamException>(async () => _ = await stream.ReadAsync(new byte[10], Cancellation)));
        }

        [Theory]
        [InlineData(10, 10, true)]
        [InlineData(10, 11, false)]
        [InlineData(10, 12, false)]
        [InlineData(1, 0, true)]
        [InlineData(1, 1, true)]
        [InlineData(1, 2, false)]
        [InlineData(0, 5000, true)]
        public async Task Limit_IsTheSizeOfTheContent(int maxSize, int size, bool accepted)
        {
            // the dots that the client adds and the end of the message do not count
            var sent = "." + new string('.', size) + "\r\n.\r\nQUIT\r\n";

            await using var stream = Create(size == 0 ? ".\r\n" : sent, maxSize);

            if (accepted)
            {
                Assert.Equal(new string('.', size), await ReadAsync(stream, 4));
                Assert.Equal(size, stream.Size);

                return;
            }

            var exception = await Assert.ThrowsAsync<SmtpResponseException>(() => ReadAsync(stream, 4));

            Assert.Same(SmtpResponse.MaxMessageSizeExceeded, exception.Response);
            Assert.True(exception.IsQuitRequested, "nothing tells where the message ends, the session has to end");
            Assert.Same(exception, stream.Fault);
            Assert.Same(exception, await Assert.ThrowsAsync<SmtpResponseException>(async () => _ = await stream.ReadAsync(new byte[10], Cancellation)));
        }

        [Fact]
        public async Task Limit_IsNotAppliedWhenItIsIgnored()
        {
            var reader = PipeReader.Create(new MemoryStream(Encoding.ASCII.GetBytes(new string('x', 500) + "\r\n.\r\n")));

            await using var stream = new MessageStream(reader, new MaxMessageSizeOptions(MaxMessageSizeHandling.Ignore, 10), false);

            Assert.Equal(500, (await ReadAsync(stream, 64)).Length);
        }

        [Theory]
        [InlineData("first\nsecond\r\n.\r\nQUIT\r\n")]
        [InlineData("first\rsecond\r\n.\r\nQUIT\r\n")]
        [InlineData("first\r\n.\rsecond\r\n.\r\nQUIT\r\n")]
        [InlineData("first\r\n\n.\r\nsecond\r\n.\r\nQUIT\r\n")]
        public async Task BareNewline_FailsEveryReadAndTheRestIsReadByTheServer(string sent)
        {
            var reader = PipeReader.Create(new MemoryStream(Encoding.ASCII.GetBytes(sent)));

            await using var stream = Create(reader, rejectBareNewlines: true);

            var exception = await Assert.ThrowsAsync<SmtpResponseException>(() => ReadAsync(stream, 3));

            Assert.Equal(SmtpReplyCode.TransactionFailed, exception.Response.ReplyCode);
            Assert.False(exception.IsQuitRequested, "the message has an end, the session goes on after it");
            Assert.Same(exception, stream.Rejection);
            Assert.Same(exception, await Assert.ThrowsAsync<SmtpResponseException>(async () => _ = await stream.ReadAsync(new byte[10], Cancellation)));

            // the server reads the message to its end, the next command of the client follows it
            await stream.DrainAsync(Cancellation);

            Assert.True(stream.IsCompleted);
            Assert.Null(stream.Fault);
            Assert.Equal("QUIT", await reader.ReadLineAsync(new MaxMessageSizeOptions(), 0, Cancellation));
        }

        [Fact]
        public async Task BareNewline_IsContentWhenItIsAllowed()
        {
            await using var stream = Create("first\nsecond\rthird\r\n.\r\n");

            Assert.Equal("first\nsecond\rthird", await ReadAsync(stream, 3));
            Assert.Null(stream.Rejection);
        }

        [Fact]
        public async Task Drain_FindsWhatTheStoreDidNotRead()
        {
            // the store reads the first bytes and answers, the bare newline comes later
            var reader = PipeReader.Create(new MemoryStream(Encoding.ASCII.GetBytes("Subject: test\r\n\nbare\r\n.\r\nQUIT\r\n")));

            await using var stream = Create(reader, rejectBareNewlines: true);

            Assert.Equal(4, await stream.ReadAsync(new byte[4], Cancellation));
            Assert.Null(stream.Rejection);

            await stream.DrainAsync(Cancellation);

            Assert.NotNull(stream.Rejection);
            Assert.True(stream.IsCompleted);
            Assert.Equal(20, stream.Size);
            Assert.Equal("QUIT", await reader.ReadLineAsync(new MaxMessageSizeOptions(), 0, Cancellation));
        }

        [Fact]
        public async Task Drain_AppliesTheLimit()
        {
            await using var stream = Create(new string('x', 5000) + "\r\n.\r\n", maxSize: 100);

            Assert.Equal(4, await stream.ReadAsync(new byte[4], Cancellation));

            // a store that does not read the message must not be a way around the limit
            await stream.DrainAsync(Cancellation);

            Assert.Same(SmtpResponse.MaxMessageSizeExceeded, Assert.IsType<SmtpResponseException>(stream.Fault).Response);
            Assert.False(stream.IsCompleted);
        }

        [Fact]
        public async Task Read_ThatIsCancelled_CanBeRepeated()
        {
            var pipe = new Pipe();

            await using var stream = Create(pipe.Reader);

            using var cancellation = new CancellationTokenSource();

            var read = stream.ReadAsync(new byte[10], cancellation.Token);

            cancellation.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await read);

            // the store gave up waiting, the message is still there
            await pipe.Writer.WriteAsync(Encoding.ASCII.GetBytes("abc\r\n.\r\n"), Cancellation);

            Assert.Equal("abc", await ReadAsync(stream, 10));
            Assert.Null(stream.Fault);
        }

        [Fact]
        public async Task Read_AfterTheStreamIsClosed_Fails()
        {
            var stream = Create("abc\r\n.\r\n");

            await stream.DisposeAsync();

            Assert.False(stream.CanRead);
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => _ = await stream.ReadAsync(new byte[10], Cancellation));

            // the server can still read the message to its end
            await stream.DrainAsync(Cancellation);

            Assert.True(stream.IsCompleted);
            Assert.Equal(3, stream.Size);
        }
    }
}
