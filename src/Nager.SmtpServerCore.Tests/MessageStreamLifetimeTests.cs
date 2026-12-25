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

            /// <summary>Takes what the store reads and knows how much that has been.</summary>
            public CountingStream Received { get; } = new CountingStream();

            public Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, Stream message, CancellationToken cancellationToken)
            {
                Saving.TrySetResult();

                return _save(message, cancellationToken);
            }
        }

        /// <summary>
        /// Discards what is written to it and counts the bytes.
        /// </summary>
        sealed class CountingStream : Stream
        {
            long _count;

            public long Count => Interlocked.Read(ref _count);

            public override bool CanRead => false;

            public override bool CanSeek => false;

            public override bool CanWrite => true;

            public override long Length => Count;

            public override long Position { get => Count; set => throw new NotSupportedException(); }

            public override void Flush() { }

            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

            public override void SetLength(long value) => throw new NotSupportedException();

            public override void Write(byte[] buffer, int offset, int count) => Interlocked.Add(ref _count, count);

            public override void Write(ReadOnlySpan<byte> buffer) => Interlocked.Add(ref _count, buffer.Length);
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
            StreamStore? store = null;

            store = new StreamStore(async (message, cancellationToken) =>
            {
                var received = store!.Received;

                switch (how)
                {
                    case HowTheStoreReads.WithTheToken:
                        await message.CopyToAsync(received, cancellationToken);
                        break;

                    case HowTheStoreReads.WithoutTheToken:
                        await message.CopyToAsync(received, CancellationToken.None);
                        break;

                    default:
                        // the thread of the session is not blocked by the store of this test
                        await Task.Run(() => message.CopyTo(received), CancellationToken.None);
                        break;
                }

                return SmtpResponse.Ok;
            });

            return store;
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

            var sent = 0;

            // The store has read what the client sent and waits for more: that wait is the one that the timeout belongs to.
            // The clock of the test must not move before, the server would start to wait at the later time.
            async Task SendAsync(string text, int content)
            {
                var armed = clock.Armed;

                await client.SendAsync(text);

                sent += content;

                Assert.True(await TestServer.WaitUntilAsync(() => store.Received.Count == sent && clock.Armed > armed), $"the store has read {store.Received.Count} of {sent} bytes");
            }

            await SendAsync("Subject: test\r\n\r\nHello", 22);

            // a client that is slow is not one that sends nothing: the wait starts again with every part that arrives
            for (var part = 0; part < 3; part++)
            {
                clock.Advance(TimeSpan.FromMinutes(4));

                await SendAsync(" World", 6);
            }

            clock.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromSeconds(1));

            await Task.Delay(100, Cancellation);
            Assert.Equal(0, server.EndedSessions);

            clock.Advance(TimeSpan.FromSeconds(1));

            Assert.Equal("421 Timeout while waiting for input.", await client.ReadReplyAsync());
            Assert.Null(await client.ReadReplyAsync());

            await server.WaitForEndedSessionsAsync(1);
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

            await stream.CloseAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), Cancellation);

            // the read is over when the session has the message back, and it has not been the failure of anything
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

        // ---------------------------------------------------------------------------------------------------------------
        // a store that releases the stream whenever it gets to it, and what a read does that is ended
        // ---------------------------------------------------------------------------------------------------------------

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task StoreThatReleasesTheMessageLate_DoesNotDisturbTheSessionThatReadsOn(bool asynchronously)
        {
            var pipe = new Pipe();
            var clock = new TestTimeProvider();

            var stream = new MessageStream(pipe.Reader, NoLimit, true, TimeSpan.FromMinutes(5), clock, CancellationToken.None);

            await WriteAsync(pipe, "first\r\n");
            Assert.Equal("first", await ReadAsync(stream, Cancellation));

            // the store has returned, the session takes the message back and reads what is left of it
            await stream.CloseAsync();

            var drain = stream.DrainAsync(Cancellation).AsTask();

            Assert.True(await TestServer.WaitUntilAsync(() => clock.Armed == 1), "the session does not wait for the client");

            // A task of the store that read the message gets to release the stream only now, with 'await using' or 'using'.
            // It waited for the read of the session, took the timer of that read away, and the session failed with a NullReferenceException.
            if (asynchronously)
            {
                Assert.True(stream.DisposeAsync().IsCompleted, "the store waits for the session");
            }
            else
            {
                stream.Dispose();
            }

            await Task.Delay(50, Cancellation);
            Assert.False(drain.IsCompleted);

            // the read of the session has not even been woken to find that nobody wants it to end
            Assert.Equal(1, clock.Armed);

            for (var part = 0; part < 3; part++)
            {
                var armed = clock.Armed;

                await WriteAsync(pipe, "more\r\n");

                Assert.True(await TestServer.WaitUntilAsync(() => clock.Armed > armed), "the session does not wait for the next part");

                // a second release is not an error and does not change anything either
                await stream.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
            }

            await WriteAsync(pipe, ".\r\nQUIT\r\n");
            await drain.WaitAsync(TimeSpan.FromSeconds(5), Cancellation);

            Assert.Null(stream.Fault);
            Assert.True(stream.IsCompleted);

            // first, three times more, and the line breaks between them
            Assert.Equal(23, stream.Size);
            Assert.Equal("QUIT", await pipe.Reader.ReadLineAsync(0, Cancellation));

            // and the one timer of the message has been released by the session
            Assert.Equal(1, clock.Timers);
            Assert.Equal(1, clock.Released);
        }

        [Fact]
        public async Task SessionThatDoesNotReadOn_ReleasesTheTimerOfTheMessage()
        {
            var pipe = new Pipe();
            var clock = new TestTimeProvider();

            var stream = new MessageStream(pipe.Reader, NoLimit, true, TimeSpan.FromMinutes(5), clock, CancellationToken.None);

            var read = stream.ReadAsync(new byte[1024], CancellationToken.None).AsTask();

            Assert.True(await TestServer.WaitUntilAsync(() => clock.Armed == 1), "the store does not wait for the client");

            // the store returns a reply that ends the session, what is left of the message is not read
            await stream.CloseAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), Cancellation);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(5), Cancellation));

            Assert.Equal(1, clock.Timers);
            Assert.Equal(1, clock.Released);
        }

        [Fact]
        public async Task SessionThatReadsOnAfterTheStoreReleasedTheMessage_StillGivesUpOnAClientThatSendsNothing()
        {
            var pipe = new Pipe();
            var clock = new TestTimeProvider();

            var stream = new MessageStream(pipe.Reader, NoLimit, true, TimeSpan.FromMinutes(5), clock, CancellationToken.None);

            await stream.CloseAsync();

            var drain = stream.DrainAsync(Cancellation).AsTask();

            Assert.True(await TestServer.WaitUntilAsync(() => clock.Armed == 1), "the session does not wait for the client");

            await stream.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), Cancellation);

            clock.Advance(TimeSpan.FromMinutes(5));

            await drain.WaitAsync(TimeSpan.FromSeconds(5), Cancellation);

            Assert.Equal("Timeout while waiting for input.", Assert.IsType<SmtpResponseException>(stream.Fault).Response.Message);
            Assert.Equal(1, clock.Released);
        }

        /// <summary>
        /// A clock that only moves when the test moves it and that knows when a timeout is started. The release of a timer can be held
        /// back until a timeout is started again: that is the moment at which a thread that releases the timer of a read is overtaken
        /// by the read.
        /// </summary>
        sealed class ClockThatReleasesLate : Microsoft.Extensions.Time.Testing.FakeTimeProvider
        {
            readonly ManualResetEventSlim _armedAgain = new ManualResetEventSlim(true);
            int _armed;

            /// <summary>How often a timeout has been started.</summary>
            public int Armed => Volatile.Read(ref _armed);

            public void HoldReleasesUntilATimeoutIsStartedAgain() => _armedAgain.Reset();

            public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            {
                var timer = new Timer(this, base.CreateTimer(callback, state, dueTime, period));

                OnSet(dueTime);

                return timer;
            }

            void OnSet(TimeSpan dueTime)
            {
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    Interlocked.Increment(ref _armed);
                    _armedAgain.Set();
                }
            }

            sealed class Timer : ITimer
            {
                readonly ClockThatReleasesLate _clock;
                readonly ITimer _timer;

                public Timer(ClockThatReleasesLate clock, ITimer timer)
                {
                    _clock = clock;
                    _timer = timer;
                }

                public bool Change(TimeSpan dueTime, TimeSpan period)
                {
                    var changed = _timer.Change(dueTime, period);

                    _clock.OnSet(dueTime);

                    return changed;
                }

                public void Dispose()
                {
                    _clock._armedAgain.Wait(TimeSpan.FromSeconds(1));
                    _timer.Dispose();
                }

                public ValueTask DisposeAsync()
                {
                    Dispose();

                    return ValueTask.CompletedTask;
                }
            }
        }

        [Fact]
        public async Task StoreWhoseReaderReleasesTheMessageAfterTheStoreHasFailed_GetsItsClientAnswered()
        {
            var clock = new ClockThatReleasesLate();
            var armedAtTheStart = 0;

            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var fail = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var readEnded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reader = Task.CompletedTask;

            // A store that reads the message in a task of its own and fails in the one that does not read. The message is taken away
            // from the reader then, which cleans up and releases the stream as it would have done at the end: with 'await using'.
            var store = new StreamStore(async (message, cancellationToken) =>
            {
                // the timeouts of the commands are over, the next one that is started is the one of the message
                armedAtTheStart = clock.Armed;
                started.SetResult();

                reader = Task.Run(
                    async () =>
                    {
                        await using (message)
                        {
                            try
                            {
                                await message.CopyToAsync(Stream.Null, cancellationToken);
                            }
                            catch (OperationCanceledException)
                            {
                                // what has been read so far is thrown away, e.g. a temporary file is deleted
                                readEnded.TrySetResult();

                                await release.Task;
                            }
                        }
                    },
                    CancellationToken.None);

                await fail.Task;

                throw new IOException("the database is not available");
            });

            await using var server = TestServer.Start(services: services =>
            {
                services.Add(store);
                services.Add(clock);
            });

            using var client = await server.ConnectAndReadGreetingAsync();

            await client.BeginMessageAsync();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancellation);

            // the reader of the store waits for the client
            Assert.True(await TestServer.WaitUntilAsync(() => clock.Armed > armedAtTheStart), "the store does not wait for the client");

            // the store fails: the session takes the message away from the reader and reads what is left of it, to answer the client
            fail.SetResult();

            await readEnded.Task.WaitAsync(TimeSpan.FromSeconds(5), Cancellation);
            Assert.True(await TestServer.WaitUntilAsync(() => clock.Armed > armedAtTheStart + 1), "the session does not wait for the client");

            // The reader has cleaned up and releases the stream. That waited for the read of the session, and when the next part of
            // the message arrived it took the timer away that the session had just started to wait with.
            clock.HoldReleasesUntilATimeoutIsStartedAgain();
            release.SetResult();

            await reader.WaitAsync(TimeSpan.FromSeconds(5), Cancellation);

            await client.SendAsync("Hello\r\n");
            await Task.Delay(50, Cancellation);

            // the store failed, the client is told so when it has sent its message: the session failed with a NullReferenceException
            Assert.StartsWith("554 ", await client.CommandAsync("World\r\n."));
            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));
            Assert.True(server.Faults.IsEmpty, server.DescribeFaults());
        }

        [Fact]
        public async Task Dispose_EndsAReadOfTheStore()
        {
            var pipe = new Pipe();

            var stream = new MessageStream(pipe.Reader, NoLimit, true);

            // the store reads in one task and gives the message up in another
            var read = stream.ReadAsync(new byte[1024], CancellationToken.None).AsTask();

            await Task.Delay(50, Cancellation);
            Assert.False(read.IsCompleted);

            stream.Dispose();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read.WaitAsync(TimeSpan.FromSeconds(5), Cancellation));
            Assert.Null(stream.Fault);

            // the session can read the rest
            await stream.CloseAsync();
            await WriteAsync(pipe, "first\r\n.\r\n");
            await stream.DrainAsync(Cancellation);

            Assert.True(stream.IsCompleted);
            Assert.Equal(5, stream.Size);
        }

        /// <summary>
        /// A reader of a connection whose next read comes back as ended from outside, with what has arrived.
        /// </summary>
        sealed class ReaderWhoseReadIsEnded : PipeReader
        {
            readonly PipeReader _reader;

            public ReaderWhoseReadIsEnded(PipeReader reader)
            {
                _reader = reader;
            }

            /// <summary>Called when the next read is ended, it is the one who wants it to end.</summary>
            public Action? EndNextRead { get; set; }

            public override async ValueTask<ReadResult> ReadAsync(CancellationToken cancellationToken = default)
            {
                var read = await _reader.ReadAsync(cancellationToken);

                if (EndNextRead is { } end)
                {
                    EndNextRead = null;
                    end();

                    return new ReadResult(read.Buffer, true, read.IsCompleted);
                }

                return read;
            }

            public override bool TryRead(out ReadResult result) => _reader.TryRead(out result);

            public override void AdvanceTo(SequencePosition consumed) => _reader.AdvanceTo(consumed);

            public override void AdvanceTo(SequencePosition consumed, SequencePosition examined) => _reader.AdvanceTo(consumed, examined);

            public override void CancelPendingRead() => _reader.CancelPendingRead();

            public override void Complete(Exception? exception = null) => _reader.Complete(exception);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ReadThatIsEndedWhenSomethingHasArrived_TakesNothingOfIt(bool bySession)
        {
            var pipe = new Pipe();
            var reader = new ReaderWhoseReadIsEnded(pipe.Reader);
            using var session = new CancellationTokenSource();
            using var patience = new CancellationTokenSource();

            await using var stream = new MessageStream(reader, NoLimit, true, Timeout.InfiniteTimeSpan, TimeProvider.System, session.Token);

            // the request to end the read and the next part of the message come at the same time
            await WriteAsync(pipe, "first\r\nsecond\r\n");
            reader.EndNextRead = bySession ? session.Cancel : patience.Cancel;

            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.ReadAsync(new byte[1024], patience.Token).AsTask());

            Assert.Equal(bySession ? session.Token : patience.Token, exception.CancellationToken);
            Assert.Null(stream.Fault);

            if (bySession)
            {
                // the session is over, and so is every further read
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.ReadAsync(new byte[1024], CancellationToken.None).AsTask());

                return;
            }

            // a read that is ended does not return anything, so it must not have taken anything: whoever reads on gets all of it
            Assert.Equal("first\r\nsecond", await ReadAsync(stream, Cancellation).WaitAsync(TimeSpan.FromSeconds(5), Cancellation));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ReadWithATokenThatIsCancelledAlready_TakesNothing(bool bySession)
        {
            var pipe = new Pipe();
            using var session = new CancellationTokenSource();
            using var patience = new CancellationTokenSource();

            await using var stream = new MessageStream(pipe.Reader, NoLimit, true, Timeout.InfiniteTimeSpan, TimeProvider.System, session.Token);

            await WriteAsync(pipe, "first\r\n.\r\nQUIT\r\n");

            await (bySession ? session : patience).CancelAsync();

            // what has arrived could be returned at once, the read is not started all the same
            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => stream.ReadAsync(new byte[1024], patience.Token).AsTask());

            Assert.Equal(bySession ? session.Token : patience.Token, exception.CancellationToken);
            Assert.False(stream.IsCompleted);
            Assert.Equal(0, stream.Size);

            // nothing has been taken from the connection
            Assert.Equal("first", await pipe.Reader.ReadLineAsync(0, Cancellation));
        }

        [Fact]
        public async Task ClientThatSendsSomething_HasTheWholeTimeAgain()
        {
            var pipe = new Pipe();
            var clock = new TestTimeProvider();

            await using var stream = new MessageStream(pipe.Reader, NoLimit, true, TimeSpan.FromMinutes(5), clock, CancellationToken.None);

            var read = stream.ReadAsync(new byte[1024], Cancellation).AsTask();

            Assert.True(await TestServer.WaitUntilAsync(() => clock.Armed == 1), "the read does not wait for the client");

            clock.Advance(TimeSpan.FromMinutes(4));

            // The client sends a CR. It may be the start of the end of the message, so nothing of it is content yet and the read
            // goes on to wait: with the whole time, not with the minute that was left.
            await WriteAsync(pipe, "\r");

            Assert.True(await TestServer.WaitUntilAsync(() => clock.Armed == 2), "the read does not wait for the client again");

            clock.Advance(TimeSpan.FromMinutes(4));

            await Task.Delay(50, Cancellation);
            Assert.False(read.IsCompleted, "the client sent something a minute before the timeout and has been given up four minutes later");

            clock.Advance(TimeSpan.FromMinutes(1));

            await Assert.ThrowsAsync<SmtpResponseException>(() => read.WaitAsync(TimeSpan.FromSeconds(5), Cancellation));
        }

        [Fact]
        public async Task RequestToEndAnEarlierRead_DoesNotGiveTheClientMoreTime()
        {
            var pipe = new Pipe();
            var clock = new TestTimeProvider();

            await using var stream = new MessageStream(pipe.Reader, NoLimit, true, TimeSpan.FromMinutes(5), clock, CancellationToken.None);

            var read = stream.ReadAsync(new byte[1024], Cancellation).AsTask();

            Assert.True(await TestServer.WaitUntilAsync(() => clock.Armed == 1), "the read does not wait for the client");

            clock.Advance(TimeSpan.FromMinutes(3));

            // a request that was meant for an earlier read wakes this one: it goes on to wait, for the two minutes that are left
            pipe.Reader.CancelPendingRead();

            Assert.True(await TestServer.WaitUntilAsync(() => clock.Armed == 2), "the read does not wait for the client again");
            Assert.False(read.IsCompleted);

            clock.Advance(TimeSpan.FromMinutes(2));

            var exception = await Assert.ThrowsAsync<SmtpResponseException>(() => read.WaitAsync(TimeSpan.FromSeconds(5), Cancellation));

            Assert.Equal("Timeout while waiting for input.", exception.Response.Message);
        }
    }
}
