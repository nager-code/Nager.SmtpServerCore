using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Storage;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using System;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies who ends a read of a message that waits for the client: the session, whatever token the store passed to the read,
    /// the timeout for a client that sends nothing, and the server itself when the store returns and leaves a read behind.
    /// </summary>
    public sealed class MessageStreamLifetimeTests
    {
        const string SessionCancelled = "421 The session has been cancelled.";

        static readonly MaxMessageSizeOptions NoLimit = new MaxMessageSizeOptions(MaxMessageSizeHandling.Ignore, 0);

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

            /// <summary>Set when the store has been given a message.</summary>
            public TaskCompletionSource Saving { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            public Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, Stream message, CancellationToken cancellationToken)
            {
                Saving.TrySetResult();

                return _save(message, cancellationToken);
            }
        }

        public enum HowTheStoreReads
        {
            /// <summary>message.CopyToAsync(target, cancellationToken)</summary>
            WithTheToken,

            /// <summary>message.CopyToAsync(target): the token has been forgotten, or the library that reads the stream does not take one.</summary>
            WithoutTheToken,

            /// <summary>new StreamReader(message).ReadToEnd(): Stream.Read has no token.</summary>
            Synchronously,
        }

        static StreamStore StoreThatReads(HowTheStoreReads how)
        {
            return new StreamStore(async (message, cancellationToken) =>
            {
                switch (how)
                {
                    case HowTheStoreReads.WithTheToken:
                        await message.CopyToAsync(Stream.Null, cancellationToken);
                        break;

                    case HowTheStoreReads.WithoutTheToken:
                        await message.CopyToAsync(Stream.Null, CancellationToken.None);
                        break;

                    default:
                        // the thread of the session is not blocked by the store of this test
                        await Task.Run(
                            () =>
                            {
                                using var reader = new StreamReader(message, Encoding.UTF8);

                                reader.ReadToEnd();
                            },
                            CancellationToken.None);
                        break;
                }

                return SmtpResponse.Ok;
            });
        }

        static TestServer Start(IMessageStore store, bool tls, X509Certificate2 certificate, Action<EndpointDefinitionBuilder>? endpoint = null, TestTimeProvider? clock = null, Action<SmtpServerOptionsBuilder>? options = null)
        {
            return TestServer.Start(
                endpointBuilder =>
                {
                    if (tls)
                    {
                        endpointBuilder.Certificate(certificate).IsSecure(true);
                    }

                    endpoint?.Invoke(endpointBuilder);
                },
                services =>
                {
                    services.Add(store);

                    if (clock != null)
                    {
                        services.Add(clock);
                    }
                },
                options);
        }

        static async Task<TestClient> ConnectAndBeginMessageAsync(TestServer server, bool tls)
        {
            var client = await server.ConnectAsync();

            if (tls)
            {
                await client.UpgradeToTlsAsync();
            }

            Assert.StartsWith("220 ", await client.ReadReplyAsync());

            await client.BeginMessageAsync();

            return client;
        }

        [Theory]
        [InlineData(HowTheStoreReads.WithTheToken, false)]
        [InlineData(HowTheStoreReads.WithoutTheToken, false)]
        [InlineData(HowTheStoreReads.Synchronously, false)]
        [InlineData(HowTheStoreReads.WithTheToken, true)]
        [InlineData(HowTheStoreReads.WithoutTheToken, true)]
        [InlineData(HowTheStoreReads.Synchronously, true)]
        public async Task ClientThatStopsSendingItsMessage_IsEndedByTheTimeoutOfTheSession(HowTheStoreReads how, bool tls)
        {
            var clock = new TestTimeProvider();
            var store = StoreThatReads(how);

            using var certificate = TestServer.CreateCertificate();
            await using var server = Start(store, tls, certificate, endpoint => endpoint.SessionTimeout(TimeSpan.FromMinutes(2)), clock, options => options.CommandWaitTimeout(Timeout.InfiniteTimeSpan));

            using var client = await ConnectAndBeginMessageAsync(server, tls);

            // the client sends the start of a message and then nothing more, it keeps its connection
            await client.SendAsync("Subject: test\r\n\r\nHello");
            await store.Saving.Task.WaitAsync(Cancellation);
            await Task.Delay(100, Cancellation);

            clock.Advance(TimeSpan.FromMinutes(2));

            // Only a read that had been given the token of the session ended. The session of every other store waited for the client
            // for good, with its connection, its session slot and, for a store that reads synchronously, its thread.
            Assert.Equal(SessionCancelled, await client.ReadReplyAsync());
            Assert.Null(await client.ReadReplyAsync());

            await server.WaitForEndedSessionsAsync(1);
            Assert.True(server.Faults.IsEmpty, server.DescribeFaults());
        }

        [Theory]
        [InlineData(HowTheStoreReads.WithTheToken)]
        [InlineData(HowTheStoreReads.WithoutTheToken)]
        [InlineData(HowTheStoreReads.Synchronously)]
        public async Task ClientThatStopsSendingItsMessage_DoesNotKeepTheServerFromStopping(HowTheStoreReads how)
        {
            var store = StoreThatReads(how);

            using var certificate = TestServer.CreateCertificate();
            await using var server = Start(store, false, certificate);

            using var client = await ConnectAndBeginMessageAsync(server, false);

            await client.SendAsync("Subject: test\r\n\r\nHello");
            await store.Saving.Task.WaitAsync(Cancellation);
            await Task.Delay(100, Cancellation);

            // the server is stopped and its sessions are cancelled at once: StopAsync waited for the client
            await server.Server.StopAsync(new CancellationToken(true)).WaitAsync(TimeSpan.FromSeconds(5), Cancellation);

            Assert.Equal(SessionCancelled, await client.ReadReplyAsync());
        }

        [Theory]
        [InlineData(HowTheStoreReads.WithTheToken)]
        [InlineData(HowTheStoreReads.WithoutTheToken)]
        [InlineData(HowTheStoreReads.Synchronously)]
        public async Task ClientThatStopsSendingItsMessage_IsNotWaitedForLongerThanForACommand(HowTheStoreReads how)
        {
            var clock = new TestTimeProvider();
            var store = StoreThatReads(how);

            // the timeout of the session is switched off, nothing else ended a session that waits for the rest of a message
            using var certificate = TestServer.CreateCertificate();
            await using var server = Start(store, false, certificate, endpoint => endpoint.SessionTimeout(Timeout.InfiniteTimeSpan), clock, options => options.CommandWaitTimeout(TimeSpan.FromMinutes(5)));

            using var client = await ConnectAndBeginMessageAsync(server, false);

            await client.SendAsync("Subject: test\r\n\r\nHello");
            await store.Saving.Task.WaitAsync(Cancellation);
            await Task.Delay(100, Cancellation);

            // a client that is slow is not one that sends nothing: the wait starts again with every part that arrives
            for (var part = 0; part < 3; part++)
            {
                clock.Advance(TimeSpan.FromMinutes(4));
                await client.SendAsync(" World");
                await Task.Delay(100, Cancellation);
            }

            Assert.Equal(0, server.EndedSessions);

            // the clock is moved until the server gives up, however long it took the server to see the last part
            var minutes = 0;

            Assert.True(
                await TestServer.WaitUntilAsync(() =>
                {
                    if (server.EndedSessions == 1)
                    {
                        return true;
                    }

                    clock.Advance(TimeSpan.FromMinutes(1));
                    minutes++;

                    return false;
                }),
                "the session is still there");

            Assert.InRange(minutes, 5, 6);
            Assert.Equal("421 Timeout while waiting for input.", await client.ReadReplyAsync());
            Assert.Null(await client.ReadReplyAsync());
            Assert.True(server.Faults.IsEmpty, server.DescribeFaults());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task StoreThatGivesUpWaitingForARead_LeavesTheSessionInStepWithTheClient(bool tls)
        {
            var bufferOfTheStore = new byte[4096];
            var gaveUp = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            // a store with a timeout of its own for a client that is too slow, written with Task.WaitAsync: the read goes on
            var store = new StreamStore(async (message, cancellationToken) =>
            {
                try
                {
                    while (await message.ReadAsync(bufferOfTheStore, cancellationToken).AsTask().WaitAsync(TimeSpan.FromMilliseconds(200), cancellationToken) > 0)
                    {
                    }
                }
                catch (TimeoutException)
                {
                    gaveUp.SetResult();

                    return new SmtpResponse(SmtpReplyCode.Aborted, "too slow");
                }

                return SmtpResponse.Ok;
            });

            using var certificate = TestServer.CreateCertificate();
            await using var server = Start(store, tls, certificate);

            using var client = await ConnectAndBeginMessageAsync(server, tls);

            await client.SendAsync("Subject: test\r\n\r\n");

            // the store gives up and answers, its read of the message still waits for the client
            await gaveUp.Task.WaitAsync(Cancellation);
            await Task.Delay(100, Cancellation);
            Array.Clear(bufferOfTheStore);

            // The client ends its message and is answered with the reply of the store, like for every store that answers early.
            // The read that the store left behind took these bytes: the session never saw the end of the message.
            Assert.Equal("451 too slow", await client.CommandAsync("Hello World\r\n."));
            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));

            // and nothing has been written into a buffer that the store may have given to somebody else
            Assert.All(bufferOfTheStore, value => Assert.Equal(0, value));
            Assert.True(server.Faults.IsEmpty, server.DescribeFaults());
        }

        [Fact]
        public async Task StoreThatFailsWhileItsCopyOfTheMessageIsRunning_LeavesTheSessionInStepWithTheClient()
        {
            var failed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            // a store that writes the message to a file while it does something else, e.g. inserts a row into a database: that fails
            var store = new StreamStore(async (message, cancellationToken) =>
            {
                var copy = message.CopyToAsync(Stream.Null, cancellationToken);

                await Task.Delay(100, cancellationToken);

                if (copy.IsCompleted == false)
                {
                    failed.SetResult();

                    throw new IOException("the database is not available");
                }

                await copy;

                return SmtpResponse.Ok;
            });

            using var certificate = TestServer.CreateCertificate();
            await using var server = Start(store, false, certificate);

            using var client = await ConnectAndBeginMessageAsync(server, false);

            await client.SendAsync("Subject: test\r\n\r\n");
            await failed.Task.WaitAsync(Cancellation);
            await Task.Delay(100, Cancellation);

            // a store that fails is answered for when the client has sent the complete message
            Assert.StartsWith("554 ", await client.CommandAsync("Hello World\r\n."));
            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));
            Assert.IsType<IOException>(Assert.Single(server.ResponseExceptions).InnerException);
        }

        [Fact]
        public async Task TimeoutOfTheStoreAtTheMomentTheEndOfTheMessageArrives_DoesNotEndTheSessionWithoutAWord()
        {
            var connection = new ScriptedConnection();
            using var timeoutOfTheStore = new CancellationTokenSource();

            // a store that reads with a token of its own, the way to give up on a client that is too slow
            var store = new StreamStore(async (message, cancellationToken) =>
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutOfTheStore.Token);

                var buffer = new byte[4096];
                var read = await message.ReadAsync(buffer, linked.Token);

                // the complete message arrived with that read
                Assert.Equal("Subject: test", Encoding.ASCII.GetString(buffer, 0, read));
                Assert.Equal(0, await message.ReadAsync(buffer, cancellationToken));

                return SmtpResponse.Ok;
            });

            connection.Add("EHLO client\r\n");
            connection.Add("MAIL FROM:<from@example.com>\r\n");
            connection.Add("RCPT TO:<to@example.com>\r\n");
            connection.Add("DATA\r\n");

            // the timeout of the store elapses at the moment at which the message has arrived
            connection.Add("Subject: test\r\n.\r\n", timeoutOfTheStore.Cancel);
            connection.Add("NOOP\r\n");
            connection.Add("QUIT\r\n");

            var services = new TestServices();
            services.Add(store);

            var options = new SmtpServerOptionsBuilder().ServerName("localhost").Build();

            var context = new SmtpSessionContext(services, options, new EndpointDefinitionBuilder().Build())
            {
                Pipe = new SecurableDuplexPipe(connection, () => { })
            };

            await new SmtpSession(context).RunAsync(Cancellation).WaitAsync(TimeSpan.FromSeconds(5), Cancellation);

            // the message, NOOP and QUIT
            Assert.Equal(["354 end with <CRLF>.<CRLF>", "250 Ok", "250 Ok", "221 bye"], connection.Replies.TakeLast(4));
        }

        // ---------------------------------------------------------------------------------------------------------------
        // the stream itself
        // ---------------------------------------------------------------------------------------------------------------

        static async Task WriteAsync(Pipe pipe, string text)
        {
            await pipe.Writer.WriteAsync(Encoding.ASCII.GetBytes(text), Cancellation);
        }

        static async Task<string> ReadAsync(Stream stream, CancellationToken cancellationToken)
        {
            var buffer = new byte[1024];
            var count = await stream.ReadAsync(buffer, cancellationToken);

            return Encoding.ASCII.GetString(buffer, 0, count);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Read_IsEndedByTheSession_WhateverTokenItHasBeenGiven(bool synchronously)
        {
            var pipe = new Pipe();
            using var session = new CancellationTokenSource();

            await using var stream = new MessageStream(pipe.Reader, NoLimit, true, Timeout.InfiniteTimeSpan, TimeProvider.System, session.Token);

            await WriteAsync(pipe, "first\r\n");
            Assert.Equal("first", await ReadAsync(stream, CancellationToken.None));

            var read = synchronously
                ? Task.Run(() => stream.Read(new byte[1024], 0, 1024), CancellationToken.None)
                : stream.ReadAsync(new byte[1024], CancellationToken.None).AsTask();

            await Task.Delay(50, Cancellation);
            Assert.False(read.IsCompleted);

            await session.CancelAsync();

            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(5), Cancellation));
            Assert.Equal(session.Token, exception.CancellationToken);

            // it is the session that ended, nothing is wrong with the connection or with the message
            Assert.Null(stream.Fault);
        }

        [Fact]
        public async Task ReadThatIsEndedByItsToken_LosesNothing()
        {
            var pipe = new Pipe();
            using var patience = new CancellationTokenSource();

            await using var stream = new MessageStream(pipe.Reader, NoLimit, true);

            await WriteAsync(pipe, "first\r");
            Assert.Equal("first", await ReadAsync(stream, patience.Token));

            // the CR has arrived and is no content yet, the read waits for what follows it
            var read = stream.ReadAsync(new byte[1024], patience.Token).AsTask();

            await Task.Delay(50, Cancellation);
            await patience.CancelAsync();

            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(5), Cancellation));
            Assert.Equal(patience.Token, exception.CancellationToken);
            Assert.Null(stream.Fault);

            // whoever reads on gets everything
            await WriteAsync(pipe, "\nsecond\r\n.\r\nQUIT\r\n");

            Assert.Equal("\r\nsecond", await ReadAsync(stream, Cancellation));
            Assert.Equal(string.Empty, await ReadAsync(stream, Cancellation));
            Assert.Equal("QUIT", await pipe.Reader.ReadLineAsync(0, Cancellation));
        }

        [Fact]
        public async Task ReadThatTheStoreLeftBehind_IsEndedBeforeTheSessionReadsOn()
        {
            var pipe = new Pipe();
            var buffer = new byte[1024];

            var stream = new MessageStream(pipe.Reader, NoLimit, true);

            await WriteAsync(pipe, "first\r\n");
            Assert.Equal("first", await ReadAsync(stream, Cancellation));

            // the store returns, this read of it still waits for the client
            var read = stream.ReadAsync(buffer, CancellationToken.None).AsTask();

            await Task.Delay(50, Cancellation);
            Assert.False(read.IsCompleted);

            await stream.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), Cancellation);

            // the read is over when the stream is closed, and it has not been the failure of anything
            Assert.True(read.IsCanceled);

            await WriteAsync(pipe, "second\r\n.\r\nQUIT\r\n");
            await stream.DrainAsync(Cancellation);

            // the session read the rest of the message, the buffer of the store has not been touched
            Assert.True(stream.IsCompleted);
            Assert.Equal(13, stream.Size);
            Assert.All(buffer, value => Assert.Equal(0, value));
            Assert.Equal("QUIT", await pipe.Reader.ReadLineAsync(0, Cancellation));

            await Assert.ThrowsAsync<ObjectDisposedException>(() => stream.ReadAsync(buffer, Cancellation).AsTask());
        }

        [Fact]
        public async Task MessageThatIsReadAlready_IsNotReadASecondTimeAtTheSameTime()
        {
            var pipe = new Pipe();

            await using var stream = new MessageStream(pipe.Reader, NoLimit, true);

            var first = stream.ReadAsync(new byte[1024], Cancellation).AsTask();

            // two reads of one connection take each other's bytes
            await Assert.ThrowsAsync<InvalidOperationException>(() => stream.ReadAsync(new byte[1024], Cancellation).AsTask());

            await WriteAsync(pipe, "first\r\n.\r\n");

            Assert.Equal(5, await first);
        }

        [Fact]
        public async Task ClientThatSendsNothing_EndsTheReadAndTheSession()
        {
            var pipe = new Pipe();
            var clock = new TestTimeProvider();

            await using var stream = new MessageStream(pipe.Reader, NoLimit, true, TimeSpan.FromMinutes(5), clock, CancellationToken.None);

            await WriteAsync(pipe, "first\r\n");
            Assert.Equal("first", await ReadAsync(stream, Cancellation));

            var read = stream.ReadAsync(new byte[1024], Cancellation).AsTask();

            await clock.WaitForTimersAsync(1);
            clock.Advance(TimeSpan.FromMinutes(4));

            await Task.Delay(50, Cancellation);
            Assert.False(read.IsCompleted);

            clock.Advance(TimeSpan.FromMinutes(1));

            var exception = await Assert.ThrowsAsync<SmtpResponseException>(() => read.WaitAsync(TimeSpan.FromSeconds(5), Cancellation));

            Assert.Equal("Timeout while waiting for input.", exception.Response.Message);
            Assert.True(exception.IsQuitRequested);
            Assert.Same(exception, stream.Fault);

            // nothing tells where the message ends, it cannot be read any further
            Assert.Same(exception, await Assert.ThrowsAsync<SmtpResponseException>(() => stream.ReadAsync(new byte[1024], Cancellation).AsTask()));
        }

        [Fact]
        public async Task RequestToEndAnEarlierRead_DoesNotEndTheReadOfTheMessage()
        {
            var pipe = new Pipe();
            var clock = new TestTimeProvider();

            await using var stream = new MessageStream(pipe.Reader, NoLimit, true, TimeSpan.FromMinutes(5), clock, CancellationToken.None);

            // a timeout that elapsed at the moment at which the command before the message arrived
            pipe.Reader.CancelPendingRead();

            var read = stream.ReadAsync(new byte[1024], Cancellation).AsTask();

            await Task.Delay(50, Cancellation);
            pipe.Reader.CancelPendingRead();

            await Task.Delay(50, Cancellation);
            Assert.False(read.IsCompleted);

            await WriteAsync(pipe, "first\r\n.\r\n");

            Assert.Equal(5, await read.WaitAsync(TimeSpan.FromSeconds(5), Cancellation));
            Assert.Null(stream.Fault);
        }
    }
}
