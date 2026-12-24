using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Net;
using Nager.SmtpServerCore.Storage;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies how the server starts, accepts connections and stops.
    /// </summary>
    public sealed class SmtpServerLifecycleTests
    {
        static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

        static CancellationToken Cancellation => TestContext.Current.CancellationToken;

        [Fact]
        public async Task StartAsync_Fails_WhenAnEndpointCannotBeOpened()
        {
            using var otherApplication = new TcpListener(IPAddress.Loopback, 0);
            otherApplication.Start();
            var occupiedEndpoint = (IPEndPoint)otherApplication.LocalEndpoint;

            var options = new SmtpServerOptionsBuilder()
                .ServerName("localhost")
                .Endpoint(endpoint => endpoint.Endpoint(TestServer.LoopbackEndpoint))
                .Endpoint(endpoint => endpoint.Endpoint(occupiedEndpoint))
                .Build();
            using var server = new SmtpServer(options, new ServiceProvider());

            var start = server.StartAsync(Cancellation);

            // the server kept running with the endpoints that could be opened and reported the error when it was stopped
            Assert.True(await Task.WhenAny(start, Task.Delay(WaitTimeout, Cancellation)) == start, "StartAsync does not report that an endpoint is not available");
            await Assert.ThrowsAnyAsync<SocketException>(() => start);
            Assert.True(server.ShutdownTask.IsCompleted);
        }

        [Fact]
        public async Task Shutdown_AllowsActiveSessionsToFinish()
        {
            var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var messageStore = new DelegatingTestMessageStore(async cancellationToken =>
            {
                saving.SetResult();
                await Task.Delay(500, cancellationToken);
            });
            await using var server = TestServer.Start(services: services => services.Add((IMessageStore)messageStore));
            using var client = await server.ConnectAndReadGreetingAsync();
            var reply = client.SendMessageAsync();
            await saving.Task.WaitAsync(WaitTimeout, Cancellation);

            server.Server.Shutdown();

            // the session was cancelled in the middle of the message
            Assert.Equal("250 Ok", await reply);
            await server.Server.ShutdownTask.WaitAsync(WaitTimeout, Cancellation);
            Assert.False(server.Completion.IsCompleted, "the session is still active");

            Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));
            await server.Completion.WaitAsync(WaitTimeout, Cancellation);
        }

        [Fact]
        public async Task Shutdown_StopsListening()
        {
            await using var server = TestServer.Start();
            using var client = await server.ConnectAndReadGreetingAsync();

            server.Server.Shutdown();
            await server.Server.ShutdownTask.WaitAsync(WaitTimeout, Cancellation);

            await Assert.ThrowsAnyAsync<SocketException>(async () =>
            {
                using var lateClient = await server.ConnectAsync();
            });
        }

        [Fact]
        public async Task CancellingTheStartToken_EndsActiveSessions()
        {
            using var cancellationTokenSource = new CancellationTokenSource();
            var listenerFactory = new CountingEndpointListenerFactory();
            var serviceProvider = new ServiceProvider();
            serviceProvider.Add(listenerFactory);
            var options = new SmtpServerOptionsBuilder().ServerName("localhost").Endpoint(endpoint => endpoint.Endpoint(TestServer.LoopbackEndpoint)).Build();
            using var server = new SmtpServer(options, serviceProvider);
            var start = server.StartAsync(cancellationTokenSource.Token);

            using var tcpClient = new TcpClient();
            await tcpClient.ConnectAsync(IPAddress.Loopback, listenerFactory.Port, Cancellation);
            using var client = new TestClient(tcpClient);
            Assert.StartsWith("220 ", await client.ReadReplyAsync());

            cancellationTokenSource.Cancel();

            await start.WaitAsync(WaitTimeout, Cancellation);

            // the connection has been closed, with or without a farewell
            var reply = await client.ReadReplyAsync();
            Assert.True(reply == null || reply.StartsWith("221 "), reply);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Dispose_WhileEverySessionSlotIsInUse_StopsTheServer(bool cancelFirst)
        {
            using var cancellationTokenSource = new CancellationTokenSource();
            var listenerFactory = new CountingEndpointListenerFactory();
            var serviceProvider = new ServiceProvider();
            serviceProvider.Add(listenerFactory);
            var options = new SmtpServerOptionsBuilder()
                .ServerName("localhost")
                .MaxConcurrentSessions(1)
                .Endpoint(endpoint => endpoint.Endpoint(TestServer.LoopbackEndpoint))
                .Build();
            var server = new SmtpServer(options, serviceProvider);
            var start = server.StartAsync(cancellationTokenSource.Token);

            using var tcpClient = new TcpClient();
            await tcpClient.ConnectAsync(IPAddress.Loopback, listenerFactory.Port, Cancellation);
            using var client = new TestClient(tcpClient);
            Assert.StartsWith("220 ", await client.ReadReplyAsync());

            if (cancelFirst)
            {
                cancellationTokenSource.Cancel();
            }

            server.Dispose();

            // the loop that accepts the connections is waiting for a session slot, it must not wait forever
            Assert.True(await Task.WhenAny(start, Task.Delay(WaitTimeout, Cancellation)) == start, "StartAsync does not complete after the server has been disposed");
            Assert.True(server.ShutdownTask.IsCompleted);
            await Assert.ThrowsAnyAsync<SocketException>(async () =>
            {
                using var lateClient = new TcpClient();
                await lateClient.ConnectAsync(IPAddress.Loopback, listenerFactory.Port, Cancellation);
            });
        }

        [Fact]
        public async Task SeveralEndpoints_ShareTheSessionLimit()
        {
            var listenerFactory = new CountingEndpointListenerFactory();
            var serviceProvider = new ServiceProvider();
            serviceProvider.Add(listenerFactory);
            var options = new SmtpServerOptionsBuilder()
                .ServerName("localhost")
                .MaxConcurrentSessions(1)
                .Endpoint(endpoint => endpoint.Endpoint(TestServer.LoopbackEndpoint))
                .Endpoint(endpoint => endpoint.Endpoint(TestServer.LoopbackEndpoint))
                .Build();
            using var server = new SmtpServer(options, serviceProvider);
            var start = server.StartAsync(Cancellation);
            Assert.Equal(2, listenerFactory.Ports.Count);

            using var firstTcpClient = new TcpClient();
            await firstTcpClient.ConnectAsync(IPAddress.Loopback, listenerFactory.Ports[0], Cancellation);
            using var first = new TestClient(firstTcpClient);
            Assert.StartsWith("220 ", await first.ReadReplyAsync());

            // the client of the other endpoint has to wait, whether its connection has already been accepted or not
            using var secondTcpClient = new TcpClient();
            await secondTcpClient.ConnectAsync(IPAddress.Loopback, listenerFactory.Ports[1], Cancellation);
            using var second = new TestClient(secondTcpClient);
            var greeting = second.ReadReplyAsync(WaitTimeout + WaitTimeout);
            await Task.Delay(300, Cancellation);
            Assert.False(greeting.IsCompleted, "a second session has been started although only one session is allowed");

            Assert.StartsWith("221 ", await first.CommandAsync("QUIT"));
            Assert.StartsWith("220 ", await greeting);

            server.Dispose();
            await start.WaitAsync(WaitTimeout, Cancellation);
        }

        [Fact]
        public async Task SlowSessionCreatedHandler_DoesNotBlockOtherClients()
        {
            using var releaseHandler = new ManualResetEventSlim();
            var sessions = 0;
            await using var server = TestServer.Start();
            server.Server.SessionCreated += (_, _) =>
            {
                if (Interlocked.Increment(ref sessions) == 1)
                {
                    releaseHandler.Wait(TimeSpan.FromSeconds(10));
                }
            };

            try
            {
                using var firstClient = await server.ConnectAsync();
                using var secondClient = await server.ConnectAsync();

                // the handler ran on the loop that accepts the connections, nobody else was served until it returned.
                // The sessions start in no particular order: the handler of one of them is waiting, the other one is served.
                var first = firstClient.ReadReplyAsync(WaitTimeout);
                var second = secondClient.ReadReplyAsync(WaitTimeout);
                var served = await Task.WhenAny(first, second);

                Assert.StartsWith("220 ", await served);

                // the session that had to wait for its handler is served as soon as the handler returns
                releaseHandler.Set();

                Assert.StartsWith("220 ", await (served == first ? second : first));
            }
            finally
            {
                releaseHandler.Set();
            }
        }

        [Fact]
        public async Task WaitingConnections_AreNotAcceptedUntilASessionCanBeStarted()
        {
            const int connections = 20;
            var listenerFactory = new CountingEndpointListenerFactory();
            await using var server = TestServer.Start(
                services: services => services.Add(listenerFactory),
                options: options => options.MaxConcurrentSessions(1));

            var clients = new List<TestClient>();
            try
            {
                for (var i = 0; i < connections; i++)
                {
                    clients.Add(await server.ConnectAsync());
                }

                Assert.StartsWith("220 ", await clients[0].ReadReplyAsync());
                await WaitUntilAsync(() => listenerFactory.AcceptedConnections == connections, TimeSpan.FromSeconds(1));

                // the server accepted every connection and held it until a session could be started,
                // so the number of open connections was not limited by MaxConcurrentSessions
                Assert.Equal(1, listenerFactory.AcceptedConnections);

                // the next client is served as soon as the first one is gone
                Assert.StartsWith("221 ", await clients[0].CommandAsync("QUIT"));
                Assert.StartsWith("220 ", await clients[1].ReadReplyAsync());
            }
            finally
            {
                clients.ForEach(client => client.Dispose());
            }
        }

        [Fact]
        public async Task FailingAccept_IsRetriedWithADelay()
        {
            // the listener fails permanently, e.g. because the process cannot open any more connections
            var listenerFactory = new FailingEndpointListenerFactory();
            var serviceProvider = new ServiceProvider();
            serviceProvider.Add(listenerFactory);
            var faults = 0;

            using var server = new SmtpServer(new SmtpServerOptionsBuilder().ServerName("localhost").Port(0).Build(), serviceProvider);
            server.SessionFaulted += (_, _) => Interlocked.Increment(ref faults);
            using var cancellationTokenSource = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));

            await server.StartAsync(cancellationTokenSource.Token);

            // the loop called the listener again right away, tens of thousands of times a second
            Assert.InRange(listenerFactory.AcceptCalls, 2, 50);
            Assert.Equal(listenerFactory.AcceptCalls, faults);
        }

        [Fact]
        public async Task ClientThatDoesNotRead_IsDisconnectedAfterTheSessionTimeout()
        {
            var sessionTimeout = TimeSpan.FromSeconds(3);
            await using var server = TestServer.Start(endpoint => endpoint.SessionTimeout(sessionTimeout));
            using var client = await server.ConnectAsync();
            var connected = Stopwatch.StartNew();

            await SendWithoutReadingUntilTheServerIsBlockedAsync(client, giveUpAfter: sessionTimeout);

            // the server waited without a limit until the client received the farewell, the session never ended
            await WaitUntilAsync(() => server.EndedSessions == 1, TimeSpan.FromSeconds(9) - connected.Elapsed);
            Assert.True(server.EndedSessions == 1, $"the session is still active after {connected.Elapsed.TotalSeconds:0} s, the timeout is {sessionTimeout.TotalSeconds} s");
        }

        // ----- test infrastructure -----

        static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
        {
            var elapsed = Stopwatch.StartNew();

            while (condition() == false && elapsed.Elapsed < timeout)
            {
                await Task.Delay(20, Cancellation);
            }
        }

        /// <summary>
        /// Sends commands and ignores the replies until the buffers of the connection are full in both directions.
        /// </summary>
        static async Task SendWithoutReadingUntilTheServerIsBlockedAsync(TestClient client, TimeSpan giveUpAfter)
        {
            var commands = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("EHLO client\r\n", 1000)));
            var elapsed = Stopwatch.StartNew();
            var lastProgress = TimeSpan.Zero;

            client.Socket.Blocking = false;

            while (elapsed.Elapsed < giveUpAfter && elapsed.Elapsed - lastProgress < TimeSpan.FromSeconds(1))
            {
                client.Socket.Send(commands, 0, commands.Length, SocketFlags.None, out var error);

                if (error == SocketError.Success)
                {
                    lastProgress = elapsed.Elapsed;
                }
                else
                {
                    await Task.Delay(5, Cancellation);
                }
            }

            Assert.True(elapsed.Elapsed < giveUpAfter, "the server was not blocked, the test proves nothing");
        }

        /// <summary>
        /// Counts the connections that the server has accepted.
        /// </summary>
        sealed class CountingEndpointListenerFactory : EndpointListenerFactory
        {
            int _acceptedConnections;

            public CountingEndpointListenerFactory()
            {
                EndpointStarted += (_, args) =>
                {
                    Port = ((IPEndPoint)args.LocalEndPoint).Port;
                    Ports.Add(Port);
                };
            }

            public int Port { get; private set; }

            public List<int> Ports { get; } = new();

            public int AcceptedConnections => Volatile.Read(ref _acceptedConnections);

            public override IEndpointListener CreateListener(IEndpointDefinition endpointDefinition)
                => new Listener(base.CreateListener(endpointDefinition), () => Interlocked.Increment(ref _acceptedConnections));

            sealed class Listener : IEndpointListener
            {
                readonly IEndpointListener _listener;
                readonly Action _accepted;

                public Listener(IEndpointListener listener, Action accepted)
                {
                    _listener = listener;
                    _accepted = accepted;
                }

                public async Task<ISecurableDuplexPipe> GetPipeAsync(ISessionContext context, CancellationToken cancellationToken)
                {
                    var pipe = await _listener.GetPipeAsync(context, cancellationToken);

                    _accepted();

                    return pipe;
                }

                public void Dispose() => _listener.Dispose();
            }
        }

        sealed class FailingEndpointListenerFactory : IEndpointListenerFactory, IEndpointListener
        {
            int _acceptCalls;

            public int AcceptCalls => Volatile.Read(ref _acceptCalls);

            public IEndpointListener CreateListener(IEndpointDefinition endpointDefinition) => this;

            public async Task<ISecurableDuplexPipe> GetPipeAsync(ISessionContext context, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _acceptCalls);

                await Task.Yield();

                throw new SocketException((int)SocketError.TooManyOpenSockets);
            }

            public void Dispose() { }
        }
    }
}
