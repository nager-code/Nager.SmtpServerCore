using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Mail;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Storage;
using Nager.SmtpServerCore.Tests.Helpers;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies that the message content a client can make the server buffer is limited by default.
    /// </summary>
    public sealed class MaxMessageSizeTests
    {
        const long SixtyFourMegabytes = 64L * 1024 * 1024;

        static CancellationToken Cancellation => TestContext.Current.CancellationToken;

        [Fact]
        public void Default_IsAStrictLimit()
        {
            var options = new SmtpServerOptionsBuilder().Build();

            Assert.Equal(SmtpServerOptionsBuilder.DefaultMaxMessageSize, options.MaxMessageSizeOptions.Length);
            Assert.Equal(MaxMessageSizeHandling.Strict, options.MaxMessageSizeOptions.Handling);
        }

        [Fact]
        public void MaxMessageSize_IsStrictUnlessSpecifiedOtherwise()
        {
            var options = new SmtpServerOptionsBuilder().MaxMessageSize(1024).Build();

            Assert.Equal(1024, options.MaxMessageSizeOptions.Length);
            Assert.Equal(MaxMessageSizeHandling.Strict, options.MaxMessageSizeOptions.Handling);
        }

        [Fact]
        public async Task Default_IsAdvertisedInEhlo()
        {
            var (context, output) = CreateContext(new SmtpServerOptionsBuilder().ServerName("localhost").Build());

            await new EhloCommand("client.example.com").ExecuteAsync(context.CommandContext, Cancellation);

            Assert.Contains($"SIZE {SmtpServerOptionsBuilder.DefaultMaxMessageSize}\r\n", Encoding.ASCII.GetString(output.ToArray()));
        }

        [Fact]
        public async Task Default_RejectsADeclaredSizeAboveTheLimit()
        {
            var (context, output) = CreateContext(new SmtpServerOptionsBuilder().ServerName("localhost").Build());
            var parameters = new Dictionary<string, string?> { { "SIZE", (SmtpServerOptionsBuilder.DefaultMaxMessageSize + 1L).ToString() } };

            var successful = await new MailCommand(new Mailbox("sender@example.com"), parameters).ExecuteAsync(context.CommandContext, Cancellation);

            Assert.False(successful);
            Assert.StartsWith("552 ", Encoding.ASCII.GetString(output.ToArray()));
        }

        [Theory]
        [InlineData("3000000000")]
        [InlineData("99999999999999999999")]
        public async Task DeclaredSize_AboveTheRangeOfAnInteger_IsRejected(string size)
        {
            var (context, output) = CreateContext(new SmtpServerOptionsBuilder().ServerName("localhost").MaxMessageSize(1000).Build());
            var parameters = new Dictionary<string, string?> { { "SIZE", size } };

            var successful = await new MailCommand(new Mailbox("sender@example.com"), parameters).ExecuteAsync(context.CommandContext, Cancellation);

            Assert.False(successful);
            Assert.StartsWith("552 ", Encoding.ASCII.GetString(output.ToArray()));
        }

        [Theory]
        [InlineData("-1")]
        [InlineData("1e3")]
        [InlineData("large")]
        public async Task DeclaredSize_ThatIsNotANumber_IsRejected(string size)
        {
            var (context, output) = CreateContext(new SmtpServerOptionsBuilder().ServerName("localhost").MaxMessageSize(1000).Build());
            var parameters = new Dictionary<string, string?> { { "SIZE", size } };

            var successful = await new MailCommand(new Mailbox("sender@example.com"), parameters).ExecuteAsync(context.CommandContext, Cancellation);

            Assert.False(successful);
            Assert.StartsWith("501 ", Encoding.ASCII.GetString(output.ToArray()));
        }

        [Fact]
        public async Task WithoutLength_SizeIsNotAdvertisedInEhlo()
        {
            var (context, output) = CreateContext(new SmtpServerOptionsBuilder().ServerName("localhost").MaxMessageSize(0).Build());

            await new EhloCommand("client.example.com").ExecuteAsync(context.CommandContext, Cancellation);

            Assert.DoesNotContain("SIZE", Encoding.ASCII.GetString(output.ToArray()));
        }

        [Fact]
        public void MaxMessageSize_MustNotBeNegative()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new SmtpServerOptionsBuilder().MaxMessageSize(-1));
        }

        [Fact]
        public async Task UnterminatedMessage_WithDefaultOptions_IsRejectedBeforeMuchMoreThanTheLimitIsConsumed()
        {
            var options = new SmtpServerOptionsBuilder().Build();
            var stream = new EndlessContentStream(SixtyFourMegabytes);

            var exception = await Assert.ThrowsAsync<SmtpResponseException>(
                () => ReadDotBlockAsync(PipeReader.Create(stream), options.MaxMessageSizeOptions));

            Assert.Same(SmtpResponse.MaxMessageSizeExceeded, exception.Response);
            Assert.True(exception.IsQuitRequested, "the session must be closed");
            Assert.True(stream.BytesProduced < SmtpServerOptionsBuilder.DefaultMaxMessageSize + 1024 * 1024,
                $"the server consumed {stream.BytesProduced} bytes for a message that is limited to {SmtpServerOptionsBuilder.DefaultMaxMessageSize} bytes");
        }

        [Fact]
        public async Task StrictHandling_WithoutLength_DoesNotLimitTheMessage()
        {
            var content = "Subject: test\r\n\r\n" + new string('A', 10000);
            var reader = PipeReader.Create(new MemoryStream(Encoding.ASCII.GetBytes(content + "\r\n.\r\n")));

            var text = await ReadDotBlockAsync(reader, new MaxMessageSizeOptions(MaxMessageSizeHandling.Strict, 0));

            Assert.Equal(content, text);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task MessageWithinTheLimit_IsAcceptedHoweverItArrives(bool inOnePacket)
        {
            await using var server = TestServer.Start(
                services: services => services.Add(MessageStore.Null),
                options: options => options.MaxMessageSize(1000));

            using var client = await server.ConnectAndReadGreetingAsync();
            Assert.Contains("250-PIPELINING", await client.CommandAsync("EHLO client"));

            // a message of 990 bytes, the server announced SIZE 1000
            var envelope = "MAIL FROM:<from@example.com>\r\nRCPT TO:<to@example.com>\r\nDATA\r\n";
            var message = new string('x', 990) + "\r\n.\r\n";

            if (inOnePacket)
            {
                // The limit was compared with everything that had arrived when a command was read: the envelope and the message
                // together are more than 1000 bytes, and MAIL was answered with "552" although the message is within the limit.
                await client.SendAsync(envelope + message);
            }
            else
            {
                await client.SendAsync(envelope);
                await Task.Delay(200, Cancellation);
                await client.SendAsync(message);
            }

            Assert.Equal("250 Ok", await client.ReadReplyAsync());
            Assert.Equal("250 Ok", await client.ReadReplyAsync());
            Assert.StartsWith("354 ", await client.ReadReplyAsync());
            Assert.Equal("250 Ok", await client.ReadReplyAsync());
        }

        static (SmtpSessionContext Context, MemoryStream Output) CreateContext(SmtpServerOptions options)
        {
            var output = new MemoryStream();

            var context = new SmtpSessionContext(new TestServices(), options, new EndpointDefinitionBuilder().Build())
            {
                Pipe = new SecurableDuplexPipe(output, () => { })
            };

            return (context, output);
        }

        static async Task<string?> ReadDotBlockAsync(PipeReader reader, MaxMessageSizeOptions maxMessageSizeOptions)
        {
            string? text = null;

            await reader.ReadDotBlockAsync(
                buffer =>
                {
                    text = Encoding.ASCII.GetString(buffer.ToArray());
                    return Task.CompletedTask;
                },
                maxMessageSizeOptions,
                Cancellation);

            return text;
        }

        /// <summary>
        /// A client that keeps sending message content up to the given amount and never sends the terminating dot.
        /// </summary>
        sealed class EndlessContentStream : Stream
        {
            readonly long _limit;

            public EndlessContentStream(long limit)
            {
                _limit = limit;
            }

            public long BytesProduced { get; private set; }

            public override int Read(byte[] buffer, int offset, int count)
            {
                var length = (int)Math.Min(count, _limit - BytesProduced);

                Array.Fill(buffer, (byte)'A', offset, length);

                BytesProduced += length;

                return length;
            }

            public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                var length = (int)Math.Min(buffer.Length, _limit - BytesProduced);

                buffer.Span.Slice(0, length).Fill((byte)'A');

                BytesProduced += length;

                return new ValueTask<int>(length);
            }

            public override bool CanRead => true;
            public override bool CanSeek => false;
            public override bool CanWrite => false;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
