using Microsoft.Extensions.Logging;
using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Storage;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies that a message store can read a message while the client sends it, and that the session stays in step with
    /// the client whatever the store does with the message.
    /// </summary>
    public sealed class StreamingMessageStoreTests
    {
        const string Content = "Subject: test\r\n\r\nHello World";

        static CancellationToken Cancellation => TestContext.Current.CancellationToken;

        /// <summary>
        /// A store that does what its test tells it to.
        /// </summary>
        sealed class StreamStore : IMessageStore
        {
            readonly Func<Stream, CancellationToken, Task<SmtpResponse>> _save;

            public StreamStore(Func<Stream, CancellationToken, Task<SmtpResponse>> save)
            {
                _save = save;
            }

            public Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, Stream message, CancellationToken cancellationToken) => _save(message, cancellationToken);
        }

        static async Task<string> ReadToEndAsync(Stream message, CancellationToken cancellationToken)
        {
            using var content = new MemoryStream();

            await message.CopyToAsync(content, cancellationToken);

            return Encoding.UTF8.GetString(content.ToArray());
        }

        static TestServer Start(IMessageStore store, Action<SmtpServerOptionsBuilder>? options = null, Action<TestServices>? services = null)
        {
            return TestServer.Start(
                services: testServices =>
                {
                    testServices.Add(store);
                    services?.Invoke(testServices);
                },
                options: options);
        }

        [Fact]
        public async Task Store_ReadsTheMessageWhileTheClientSendsIt()
        {
            var firstLine = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            string? stored = null;

            var store = new StreamStore(async (message, cancellationToken) =>
            {
                var buffer = new byte[13];
                var length = 0;

                while (length < buffer.Length)
                {
                    length += await message.ReadAsync(buffer.AsMemory(length), cancellationToken);
                }

                firstLine.SetResult(Encoding.ASCII.GetString(buffer));

                stored = Encoding.ASCII.GetString(buffer) + await ReadToEndAsync(message, cancellationToken);

                return SmtpResponse.Ok;
            });

            await using var server = Start(store);

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.BeginMessageAsync();

            await client.SendAsync("Subject: test\r\n");

            // The store has the first line although the message has not ended: the server does not collect the message.
            // (The line break is content when it is known that it is not the start of the end of the message.)
            Assert.Equal("Subject: test", await firstLine.Task.WaitAsync(Cancellation));

            await client.SendAsync("\r\nHello World\r\n.\r\n");

            Assert.Equal("250 Ok", await client.ReadReplyAsync());
            Assert.Equal(Content, stored);
        }

        [Fact]
        public async Task Store_GetsTheContentWithoutTheDotsThatTheClientAdded()
        {
            string? stored = null;

            var store = new StreamStore(async (message, cancellationToken) =>
            {
                stored = await ReadToEndAsync(message, cancellationToken);

                return SmtpResponse.Ok;
            });

            await using var server = Start(store);

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.Equal("250 Ok", await client.SendMessageAsync("..first\r\n..\r\n...three\r\nlast."));
            Assert.Equal(".first\r\n.\r\n..three\r\nlast.", stored);
        }

        [Fact]
        public async Task Store_CanReadSynchronously()
        {
            string? stored = null;

            var store = new StreamStore((message, _) =>
            {
                using var reader = new StreamReader(message, Encoding.UTF8);

                stored = reader.ReadToEnd();

                return Task.FromResult(SmtpResponse.Ok);
            });

            await using var server = Start(store);

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.Equal("250 Ok", await client.SendMessageAsync());
            Assert.Equal(Content, stored);

            // the reader has closed the stream, the session goes on
            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));
        }

        [Fact]
        public async Task StoreThatAnswersWithoutReading_IsAnsweredForWhenTheMessageHasEnded()
        {
            var store = new StreamStore((_, _) => Task.FromResult(new SmtpResponse(SmtpReplyCode.MailboxUnavailable, "not today")));

            await using var server = Start(store);

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.BeginMessageAsync();

            await client.SendAsync("Subject: test\r\n\r\nRSET\r\nQUIT\r\n");

            // the store has answered long ago, the client has not been told: it is still sending
            await Assert.ThrowsAsync<TimeoutException>(() => client.ReadReplyAsync(TimeSpan.FromMilliseconds(200)));

            await client.SendAsync(".\r\n");

            Assert.Equal("550 not today", await client.ReadReplyAsync());

            // what the store did not read has not been taken for commands
            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));
            Assert.True(server.Faults.IsEmpty, server.DescribeFaults());
        }

        [Fact]
        public async Task StoreThatReadsOnlyTheStart_LeavesTheRestToTheServer()
        {
            string? start = null;

            var store = new StreamStore(async (message, cancellationToken) =>
            {
                var buffer = new byte[7];

                await message.ReadExactlyAsync(buffer, cancellationToken);

                start = Encoding.ASCII.GetString(buffer);

                return SmtpResponse.Ok;
            });

            await using var server = Start(store);

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.Equal("250 Ok", await client.SendMessageAsync("Subject: test\r\n\r\n" + new string('x', 100_000) + "\r\nMAIL FROM:<smuggled@example.com>"));
            Assert.Equal("Subject", start);
            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));
        }

        [Fact]
        public async Task StoreThatFailsWhileItReads_IsReportedWhenTheMessageHasEnded()
        {
            var store = new StreamStore(async (message, cancellationToken) =>
            {
                await message.ReadExactlyAsync(new byte[7], cancellationToken);

                throw new IOException("the disk is full");
            });

            await using var server = Start(store);

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.StartsWith("554 ", await client.SendMessageAsync("Subject: test\r\n\r\n" + new string('x', 100_000)));

            // the application gets to know why
            Assert.Equal("the disk is full", Assert.Single(server.ResponseExceptions).InnerException?.Message);

            // and the session is in step with the client
            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));
        }

        [Fact]
        public async Task StoreThatRejectsWhileItReads_IsAnsweredForWhenTheMessageHasEnded()
        {
            var store = new StreamStore(async (message, cancellationToken) =>
            {
                await message.ReadExactlyAsync(new byte[7], cancellationToken);

                throw new SmtpResponseException(new SmtpResponse(SmtpReplyCode.InsufficientStorage, "the mailbox is full"));
            });

            await using var server = Start(store);

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.StartsWith("452 the mailbox is full", await client.SendMessageAsync("Subject: test\r\n\r\n" + new string('x', 100_000)));
            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));
        }

        [Fact]
        public async Task StoreThatEndsTheSession_IsNotMadeToWaitForTheRestOfTheMessage()
        {
            var store = new StreamStore((_, _) => throw new SmtpResponseException(new SmtpResponse(SmtpReplyCode.ServiceUnavailable, "closing"), true));

            await using var server = Start(store);

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.BeginMessageAsync();

            // the client has not sent a byte of the message
            Assert.Equal("421 closing", await client.ReadReplyAsync());
            Assert.Null(await client.ReadReplyAsync());
        }

        [Fact]
        public async Task MessageWithABareNewline_FailsTheReadOfTheStore()
        {
            Exception? failure = null;
            var read = new StringBuilder();

            var store = new StreamStore(async (message, cancellationToken) =>
            {
                try
                {
                    var buffer = new byte[4];

                    while (true)
                    {
                        var count = await message.ReadAsync(buffer, cancellationToken);

                        if (count == 0)
                        {
                            break;
                        }

                        read.Append(Encoding.ASCII.GetString(buffer, 0, count));
                    }
                }
                catch (Exception exception)
                {
                    failure = exception;
                }

                // the store hides that it could not read the message to its end and wants it accepted
                return SmtpResponse.Ok;
            });

            await using var server = Start(store);

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.BeginMessageAsync();

            // a message that another server would take for two (SMTP smuggling)
            await client.SendAsync("Subject: first\r\n\n.\nMAIL FROM:<smuggled@example.com>\r\nRCPT TO:<victim@example.com>\r\nDATA\r\nSubject: second\r\n.\r\n");

            Assert.StartsWith("554 a line of the message must end with CRLF", await client.ReadReplyAsync());

            // the store has not seen the message to its end
            var exception = Assert.IsType<SmtpResponseException>(failure);
            Assert.Equal(SmtpReplyCode.TransactionFailed, exception.Response.ReplyCode);
            Assert.StartsWith("Subject: fir", read.ToString());
            Assert.DoesNotContain("smuggled", read.ToString());

            // none of the smuggled commands has been executed
            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));
            Assert.StartsWith("501 expected ", await client.CommandAsync("RCPT TO:<to@example.com>"));
        }

        [Fact]
        public async Task MessageWithABareNewline_ThatTheStoreDidNotRead_IsNotAccepted()
        {
            // the store does not look at the message at all
            await using var server = Start(MessageStore.Null);

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.StartsWith("554 a line of the message must end with CRLF", await client.SendMessageAsync("Subject: test\r\n\nbare"));
            Assert.Equal("250 Ok", await client.SendMessageAsync());
        }

        [Fact]
        public async Task MessageThatIsTooLarge_FailsTheReadOfTheStoreAndEndsTheSession()
        {
            Exception? failure = null;
            long read = 0;

            var store = new StreamStore(async (message, cancellationToken) =>
            {
                try
                {
                    var buffer = new byte[4096];
                    int count;

                    while ((count = await message.ReadAsync(buffer, cancellationToken)) > 0)
                    {
                        read += count;
                    }
                }
                catch (Exception exception)
                {
                    failure = exception;
                }

                return SmtpResponse.Ok;
            });

            await using var server = Start(store, options => options.MaxMessageSize(1000));

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.BeginMessageAsync();

            // the client does not get to the end of its message
            await client.SendAsync(new string('x', 5000));

            Assert.StartsWith("552 ", await client.ReadReplyAsync());
            Assert.Null(await client.ReadReplyAsync());

            Assert.True(Assert.IsType<SmtpResponseException>(failure).IsQuitRequested);
            Assert.InRange(read, 0, 1000);
        }

        [Theory]
        [InlineData(1000, "250 Ok")]
        [InlineData(1001, "552 ")]
        public async Task Limit_IsTheSizeOfTheContent(int size, string expected)
        {
            await using var server = Start(new CapturingMessageStore(), options => options.MaxMessageSize(1000));

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.BeginMessageAsync();

            // The end of the message and what follows it do not count. They did when they arrived together with the message:
            // a message of the size that the server announces was not accepted.
            await client.SendAsync(new string('x', size) + "\r\n.\r\nNOOP\r\n");

            Assert.StartsWith(expected, await client.ReadReplyAsync());
        }

        [Fact]
        public async Task ClientThatGoesAwayDuringTheMessage_IsNotAFailureOfTheStore()
        {
            using var logs = new TestLoggerFactory();
            var failure = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);

            var store = new StreamStore(async (message, cancellationToken) =>
            {
                try
                {
                    await ReadToEndAsync(message, cancellationToken);
                }
                catch (Exception exception)
                {
                    failure.SetResult(exception);

                    throw;
                }

                return SmtpResponse.Ok;
            });

            await using var server = Start(store, services: services => services.Add(logs));

            using (var client = await server.ConnectAndReadGreetingAsync())
            {
                await client.BeginMessageAsync();
                await client.SendAsync("Subject: test\r\n\r\nHello");
            }

            // the store is told that the message has no end, it must not take what it has for the message
            Assert.IsAssignableFrom<IOException>(await failure.Task.WaitAsync(Cancellation));

            await server.WaitForEndedSessionsAsync(1);

            Assert.Empty(server.ResponseExceptions);
            Assert.DoesNotContain(logs.Entries, entry => entry.Level >= LogLevel.Warning);
        }

        [Fact]
        public async Task Stream_CanNotBeReadAfterTheStoreHasAnswered()
        {
            Stream? kept = null;

            var store = new StreamStore((message, _) =>
            {
                kept = message;

                return Task.FromResult(SmtpResponse.Ok);
            });

            await using var server = Start(store);

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.Equal("250 Ok", await client.SendMessageAsync());

            // what the client sends now are its commands
            Assert.False(kept!.CanRead);
            await Assert.ThrowsAsync<ObjectDisposedException>(async () => _ = await kept.ReadAsync(new byte[10], Cancellation));

            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));
        }

        [Fact]
        public async Task StoreOfACompleteMessage_GetsWhatAStreamingStoreGets()
        {
            string? streamed = null;
            var buffered = new CapturingMessageStore();

            var store = new StreamStore(async (message, cancellationToken) =>
            {
                streamed = await ReadToEndAsync(message, cancellationToken);

                return SmtpResponse.Ok;
            });

            // enough for several blocks of the store that collects the message
            var content = "Subject: test\r\n\r\n" + string.Join("\r\n", Enumerable.Range(0, 20_000).Select(i => $".line {i} of the message"));
            var sent = content.Replace("\r\n.", "\r\n..", StringComparison.Ordinal);

            await using (var server = Start(store))
            {
                using var client = await server.ConnectAndReadGreetingAsync();

                Assert.Equal("250 Ok", await client.SendMessageAsync(sent));
            }

            await using (var server = Start(buffered))
            {
                using var client = await server.ConnectAndReadGreetingAsync();

                Assert.Equal("250 Ok", await client.SendMessageAsync(sent));
            }

            Assert.Equal(content, streamed);
            Assert.Equal(content, Assert.Single(buffered.Messages));
        }

        [Fact]
        public async Task Server_DoesNotKeepTheMessageInMemory()
        {
            const long Size = 64L * 1024 * 1024;

            // a client that sends 64 MB, the content is made up while the server reads it
            var source = new GeneratedMessage(Size);
            var reader = PipeReader.Create(source);

            await using var message = new MessageStream(reader, new MaxMessageSizeOptions(MaxMessageSizeHandling.Ignore, 0), true);

            var buffer = new byte[8192];
            long read = 0;
            long ahead = 0;
            int count;

            while ((count = await message.ReadAsync(buffer, Cancellation)) > 0)
            {
                read += count;

                // what the server has taken from the connection and the store has not been given yet
                ahead = Math.Max(ahead, source.Position - read);
            }

            Assert.Equal(Size, read);
            Assert.Equal(Size, message.Size);

            // The message used to be collected completely before the store was called: 64 MB here. Now it is the block being read.
            Assert.InRange(ahead, 0, 64 * 1024);
        }

        /// <summary>
        /// The content of a large message and its end, without the memory for it.
        /// </summary>
        sealed class GeneratedMessage : Stream
        {
            static readonly byte[] End = "\r\n.\r\n"u8.ToArray();

            readonly long _size;
            long _position;

            public GeneratedMessage(long size)
            {
                _size = size;
            }

            public override long Position
            {
                get => Math.Min(_position, _size);
                set => throw new NotSupportedException();
            }

            public override int Read(byte[] buffer, int offset, int count)
            {
                if (_position < _size)
                {
                    var length = (int)Math.Min(count, _size - _position);

                    // lines of 78 characters
                    for (var i = 0; i < length; i++)
                    {
                        var column = (_position + i) % 80;

                        buffer[offset + i] = column == 78 ? (byte)'\r' : column == 79 ? (byte)'\n' : (byte)'a';
                    }

                    _position += length;

                    return length;
                }

                var rest = (int)Math.Min(count, _size + End.Length - _position);

                Array.Copy(End, _position - _size, buffer, offset, rest);
                _position += rest;

                return rest;
            }

            public override bool CanRead => true;

            public override bool CanSeek => false;

            public override bool CanWrite => false;

            public override long Length => throw new NotSupportedException();

            public override void Flush()
            {
            }

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        }
    }
}
