using Microsoft.Extensions.DependencyInjection;
using Nager.SmtpServerCore.Net;
using Nager.SmtpServerCore.Storage;
using Nager.SmtpServerCore.Tests.Helpers;
using System;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies StartAsync, which returns when the server listens, and StopAsync, which waits for the sessions.
    /// </summary>
    public sealed class SmtpServerStartStopTests
    {
        static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

        static CancellationToken Cancellation => TestContext.Current.CancellationToken;

        sealed class StartedServer : IDisposable
        {
            readonly EndpointListenerFactory _listenerFactory = new EndpointListenerFactory();

            public StartedServer(Action<SmtpServerOptionsBuilder>? configure = null)
            {
                _listenerFactory.EndpointStarted += (_, args) => Port = ((IPEndPoint)args.LocalEndPoint).Port;

                var options = new SmtpServerOptionsBuilder()
                    .ServerName("localhost")
                    .Endpoint(endpoint => endpoint.Endpoint(TestServer.LoopbackEndpoint));

                configure?.Invoke(options);

                Server = new SmtpServer(options.Build(), new SmtpServerServices { MessageStore = MessageStore.Null, EndpointListenerFactory = _listenerFactory });
            }

            public SmtpServer Server { get; }

            public int Port { get; private set; }

            public async Task<TestClient> ConnectAsync()
            {
                var tcpClient = new TcpClient();
                await tcpClient.ConnectAsync(IPAddress.Loopback, Port, Cancellation);

                return new TestClient(tcpClient);
            }

            public void Dispose() => Server.Dispose();
        }

        static async Task<bool> CompletesAsync(Task task)
        {
            return await Task.WhenAny(task, Task.Delay(WaitTimeout, Cancellation)) == task;
        }

        static async Task<bool> CanConnectAsync(int port)
        {
            try
            {
                using var tcpClient = new TcpClient();
                await tcpClient.ConnectAsync(IPAddress.Loopback, port, Cancellation);

                return true;
            }
            catch (SocketException)
            {
                return false;
            }
        }

        /// <summary>
        /// A factory that holds the start of the server up while it opens its endpoint.
        /// </summary>
        sealed class GatedListenerFactory : EndpointListenerFactory
        {
            int _stopped;

            public GatedListenerFactory()
            {
                EndpointStarted += (_, args) => Port = ((IPEndPoint)args.LocalEndPoint).Port;
                EndpointStopped += (_, _) => Interlocked.Increment(ref _stopped);
            }

            public int Port { get; private set; }

            /// <summary>How often an endpoint has been closed.</summary>
            public int Stopped => Volatile.Read(ref _stopped);

            /// <summary>Set when the server starts to open its endpoint.</summary>
            public ManualResetEventSlim Opening { get; } = new ManualResetEventSlim();

            /// <summary>The server goes on when this is set.</summary>
            public ManualResetEventSlim Continue { get; } = new ManualResetEventSlim();

            /// <summary>The endpoint cannot be opened.</summary>
            public bool Fail { get; set; }

            public override IEndpointListener CreateListener(EndpointDefinition endpointDefinition)
            {
                Opening.Set();
                Continue.Wait(TimeSpan.FromSeconds(10));

                if (Fail)
                {
                    throw new SocketException((int)SocketError.AddressAlreadyInUse);
                }

                return base.CreateListener(endpointDefinition);
            }

            public SmtpServer CreateServer()
            {
                var options = new SmtpServerOptionsBuilder().ServerName("localhost").Endpoint(endpoint => endpoint.Endpoint(TestServer.LoopbackEndpoint)).Build();

                return new SmtpServer(options, new SmtpServerServices { MessageStore = MessageStore.Null, EndpointListenerFactory = this });
            }
        }

        [Fact]
        public async Task StartAsync_ReturnsWhenTheServerListens()
        {
            using var started = new StartedServer();

            var start = started.Server.StartAsync(Cancellation);

            // the endpoints are open when the method returns, the caller does not have to wait for anything else
            Assert.True(start.IsCompletedSuccessfully, "StartAsync has to return when the server listens, RunAsync is the method that runs until the server stops");
            Assert.NotEqual(0, started.Port);

            using var client = await started.ConnectAsync();

            Assert.StartsWith("220 ", await client.ReadReplyAsync());
            Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));

            await started.Server.StopAsync(Cancellation);
        }

        [Fact]
        public async Task StartAsync_Fails_WhenAnEndpointCannotBeOpened_AndCanBeRepeated()
        {
            using var otherApplication = new TcpListener(IPAddress.Loopback, 0);
            otherApplication.Start();
            var occupiedEndpoint = (IPEndPoint)otherApplication.LocalEndpoint;

            var options = new SmtpServerOptionsBuilder()
                .ServerName("localhost")
                .Endpoint(endpoint => endpoint.Endpoint(occupiedEndpoint))
                .Build();
            using var server = new SmtpServer(options, new SmtpServerServices { MessageStore = MessageStore.Null });

            await Assert.ThrowsAnyAsync<SocketException>(() => server.StartAsync(Cancellation));
            Assert.True(server.ShutdownTask.IsCompleted, "the server does not listen");

            // the port is free now
            otherApplication.Stop();

            await server.StartAsync(Cancellation);
            Assert.False(server.ShutdownTask.IsCompleted, "the server listens");

            await server.StopAsync(Cancellation);
            Assert.True(server.ShutdownTask.IsCompleted, "the server has been stopped");
        }

        [Fact]
        public async Task StartAsync_ForTheSecondTime_Fails()
        {
            using var started = new StartedServer();

            await started.Server.StartAsync(Cancellation);

            await Assert.ThrowsAsync<InvalidOperationException>(() => started.Server.StartAsync(Cancellation));
            await Assert.ThrowsAsync<InvalidOperationException>(() => started.Server.RunAsync(Cancellation));

            await started.Server.StopAsync(Cancellation);
        }

        [Fact]
        public async Task StartAsync_WithACancelledToken_DoesNotStartTheServer()
        {
            using var started = new StartedServer();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => started.Server.StartAsync(new CancellationToken(true)));

            Assert.Equal(0, started.Port);

            // the server has not been started and can be
            await started.Server.StartAsync(Cancellation);
            await started.Server.StopAsync(Cancellation);
        }

        [Fact]
        public async Task TokenOfStartAsync_DoesNotStopTheServerOnceItHasStarted()
        {
            using var started = new StartedServer();
            using var startTokenSource = new CancellationTokenSource();

            await started.Server.StartAsync(startTokenSource.Token);

            // the token belongs to the start, as the token of IHostedService.StartAsync does
            startTokenSource.Cancel();

            using var client = await started.ConnectAsync();

            Assert.StartsWith("220 ", await client.ReadReplyAsync());
            Assert.StartsWith("250 ", await client.CommandAsync("HELO client"));
            Assert.False(started.Server.ShutdownTask.IsCompleted);

            Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));

            await started.Server.StopAsync(Cancellation);
        }

        [Fact]
        public async Task StopAsync_StopsListeningAndWaitsForTheActiveSessions()
        {
            using var started = new StartedServer();

            await started.Server.StartAsync(Cancellation);

            using var client = await started.ConnectAsync();
            Assert.StartsWith("220 ", await client.ReadReplyAsync());

            var stop = started.Server.StopAsync(Cancellation);

            Assert.True(await CompletesAsync(started.Server.ShutdownTask), "the server did not stop listening");
            await Assert.ThrowsAnyAsync<SocketException>(async () =>
            {
                using var lateClient = new TcpClient();
                await lateClient.ConnectAsync(IPAddress.Loopback, started.Port, Cancellation);
            });

            // the session that is active can finish its work
            Assert.Equal("250 Ok", await client.SendMessageAsync());
            Assert.False(stop.IsCompleted, "StopAsync has to wait for the session that is still active");

            Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));

            Assert.True(await CompletesAsync(stop), "StopAsync does not complete after the last session has ended");
            await stop;
        }

        [Fact]
        public async Task StopAsync_CancelsTheSessions_WhenItsTokenIsCancelled()
        {
            using var started = new StartedServer();
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            started.Server.SessionCancelled += (_, _) => cancelled.TrySetResult();

            await started.Server.StartAsync(Cancellation);

            // a client that does not finish
            using var client = await started.ConnectAsync();
            Assert.StartsWith("220 ", await client.ReadReplyAsync());

            using var gracePeriod = new CancellationTokenSource();
            var stop = started.Server.StopAsync(gracePeriod.Token);

            Assert.True(await CompletesAsync(started.Server.ShutdownTask), "the server did not stop listening");
            Assert.False(stop.IsCompleted, "StopAsync has to wait for the session that is still active");

            gracePeriod.Cancel();

            Assert.True(await CompletesAsync(stop), "StopAsync does not complete after the time for the sessions is over");
            await stop;
            Assert.True(await CompletesAsync(cancelled.Task), "the session has not been reported as cancelled");
        }

        [Fact]
        public async Task StopAsync_OfAServerThatHasNotBeenStarted_Completes()
        {
            using var started = new StartedServer();

            // the host stops and disposes in an order it chooses, also a server that it did not get to start
            await started.Server.StopAsync(Cancellation);
            await started.Server.StopAsync(Cancellation);
        }

        [Fact]
        public async Task StopAsync_Twice_IsNotAnError()
        {
            using var started = new StartedServer();

            await started.Server.StartAsync(Cancellation);
            await started.Server.StopAsync(Cancellation);
            await started.Server.StopAsync(Cancellation);

            Assert.False(await CanConnectAsync(started.Port));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ServerThatIsStoppedBeforeItHasBeenStarted_DoesNotStart(bool shutdown)
        {
            using var started = new StartedServer();

            // Whoever stops a server cannot know how far the code that starts it has come, e.g. on another thread.
            // Stopping is final whenever it comes: otherwise the server would run after it has been stopped.
            if (shutdown)
            {
                started.Server.Shutdown();
            }
            else
            {
                await started.Server.StopAsync(Cancellation);
            }

            // StartAsync reported a server that listens: after Shutdown it opened the endpoints and closed them at once
            await Assert.ThrowsAsync<InvalidOperationException>(() => started.Server.StartAsync(Cancellation));

            // RunAsync runs the server until it is stopped, that is now
            await started.Server.RunAsync(Cancellation).WaitAsync(WaitTimeout, Cancellation);

            Assert.True(started.Port == 0, "an endpoint has been opened");
        }

        public enum HowTheServerIsStopped
        {
            Shutdown,
            StopAsync,
            Dispose,
        }

        [Theory]
        [InlineData(HowTheServerIsStopped.Shutdown)]
        [InlineData(HowTheServerIsStopped.StopAsync)]
        [InlineData(HowTheServerIsStopped.Dispose)]
        public async Task ShutdownTask_OfAServerThatIsStoppedBeforeItHasBeenStarted_Completes(HowTheServerIsStopped how)
        {
            using var started = new StartedServer();

            // the stop wins the race against the start, e.g. Ctrl+C right after the launch
            switch (how)
            {
                case HowTheServerIsStopped.Shutdown:
                    started.Server.Shutdown();
                    break;

                case HowTheServerIsStopped.StopAsync:
                    await started.Server.StopAsync(Cancellation);
                    break;

                default:
                    started.Server.Dispose();
                    break;
            }

            // The server does not listen and never will. An application that waits for that, as the shutdown example does with
            // 'server.Shutdown(); await server.ShutdownTask;', waited for ever.
            Assert.True(started.Server.ShutdownTask.IsCompleted, "the server does not listen and never will, ShutdownTask has to say so");

            if (how != HowTheServerIsStopped.Dispose)
            {
                // and it stays that way when the code that starts the server gets to it
                await started.Server.RunAsync(Cancellation).WaitAsync(WaitTimeout, Cancellation);

                Assert.True(started.Server.ShutdownTask.IsCompleted);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ShutdownTask_OfAServerThatCannotBeStarted_Completes(bool withoutAnEndpoint)
        {
            // the server has no endpoint to listen on, or no store for its messages
            var options = new SmtpServerOptionsBuilder().ServerName("localhost");

            if (withoutAnEndpoint == false)
            {
                options.Endpoint(endpoint => endpoint.Endpoint(TestServer.LoopbackEndpoint));
            }

            await using var noServices = new ServiceCollection().BuildServiceProvider();

            using var server = withoutAnEndpoint
                ? new SmtpServer(options.Build(), new SmtpServerServices { MessageStore = MessageStore.Null })
                : new SmtpServer(options.Build(), noServices);

            await Assert.ThrowsAsync<InvalidOperationException>(() => server.StartAsync(Cancellation));

            // as it does when an endpoint cannot be opened: the server does not listen
            Assert.True(server.ShutdownTask.IsCompleted, "the server could not be started, ShutdownTask has to say so");
        }

        [Fact]
        public async Task StartThatFails_ClosesTheEndpointsThatItHasOpened()
        {
            using var otherApplication = new TcpListener(IPAddress.Loopback, 0);
            otherApplication.Start();
            var occupiedEndpoint = (IPEndPoint)otherApplication.LocalEndpoint;

            var listenerFactory = new EndpointListenerFactory();
            var opened = new System.Collections.Generic.List<int>();
            var closed = new System.Collections.Generic.List<int>();

            listenerFactory.EndpointStarted += (_, args) => opened.Add(((IPEndPoint)args.LocalEndPoint).Port);
            listenerFactory.EndpointStopped += (_, args) => closed.Add(((IPEndPoint)args.LocalEndPoint).Port);

            // the first endpoint can be opened, the second one cannot
            var options = new SmtpServerOptionsBuilder()
                .ServerName("localhost")
                .Endpoint(endpoint => endpoint.Endpoint(TestServer.LoopbackEndpoint))
                .Endpoint(endpoint => endpoint.Endpoint(occupiedEndpoint))
                .Build();

            using var server = new SmtpServer(options, new SmtpServerServices { MessageStore = MessageStore.Null, EndpointListenerFactory = listenerFactory });

            await Assert.ThrowsAnyAsync<SocketException>(() => server.StartAsync(Cancellation));

            // a server that could not be started does not keep a port
            var port = Assert.Single(opened);

            Assert.Equal(opened, closed);
            Assert.False(await CanConnectAsync(port), "the endpoint that has been opened is still open");
            Assert.True(server.ShutdownTask.IsCompleted);

            // and there is nothing to stop
            await server.StopAsync(Cancellation).WaitAsync(WaitTimeout, Cancellation);
        }

        [Fact]
        public async Task StopAsync_WhileTheServerStarts_StopsTheServer()
        {
            var listenerFactory = new GatedListenerFactory();
            using var server = listenerFactory.CreateServer();

            var start = Task.Run(() => server.StartAsync(Cancellation), Cancellation);
            Assert.True(listenerFactory.Opening.Wait(WaitTimeout, Cancellation));

            // the host is stopped while it starts
            var stop = server.StopAsync(new CancellationToken(true));

            await Task.Delay(100, Cancellation);

            // The stop was taken for the stop of a server that has not been started: it completed, and then the server started and ran.
            Assert.False(stop.IsCompleted, "the stop completed while the server was still starting");

            listenerFactory.Continue.Set();

            await start;
            await stop.WaitAsync(WaitTimeout, Cancellation);

            Assert.NotEqual(0, listenerFactory.Port);
            Assert.False(await CanConnectAsync(listenerFactory.Port), "the server has been stopped and listens");
            Assert.Equal(1, listenerFactory.Stopped);
            Assert.True(server.ShutdownTask.IsCompleted);
        }

        [Fact]
        public async Task StopAsync_WhileAStartFails_Completes()
        {
            var listenerFactory = new GatedListenerFactory { Fail = true };
            using var server = listenerFactory.CreateServer();

            var start = Task.Run(() => server.StartAsync(Cancellation), Cancellation);
            Assert.True(listenerFactory.Opening.Wait(WaitTimeout, Cancellation));

            var stop = server.StopAsync(new CancellationToken(true));

            listenerFactory.Continue.Set();

            // the start fails with its own reason, the stop has nothing left to wait for
            await Assert.ThrowsAsync<SocketException>(() => start);
            await stop.WaitAsync(WaitTimeout, Cancellation);

            // a start that failed can be repeated, but not after the server has been stopped
            listenerFactory.Fail = false;

            await Assert.ThrowsAsync<InvalidOperationException>(() => server.StartAsync(Cancellation));
            Assert.Equal(0, listenerFactory.Port);
        }

        [Fact]
        public async Task Dispose_WhileTheServerStarts_ClosesTheEndpoints()
        {
            var listenerFactory = new GatedListenerFactory();
            var server = listenerFactory.CreateServer();

            var start = Task.Run(() => server.StartAsync(Cancellation), Cancellation);
            Assert.True(listenerFactory.Opening.Wait(WaitTimeout, Cancellation));

            server.Dispose();

            listenerFactory.Continue.Set();

            await start;

            // The endpoint that the start opened was never closed: the server asked a cancellation source for its token
            // that had been disposed. The port stayed taken as long as the process lived.
            Assert.True(await TestServer.WaitUntilAsync(() => listenerFactory.Stopped == 1), "the endpoint has not been closed");
            Assert.False(await CanConnectAsync(listenerFactory.Port), "the server has been disposed and listens");
        }

        [Fact]
        public async Task Shutdown_OfADisposedServer_DoesNotThrow()
        {
            var started = new StartedServer();

            await started.Server.StartAsync(Cancellation);

            started.Dispose();

            // what the host does at its end comes in an order that it chooses: StopAsync and a second Dispose have always been fine
            await started.Server.StopAsync(new CancellationToken(true)).WaitAsync(WaitTimeout, Cancellation);
            started.Dispose();

            started.Server.Shutdown();

            Assert.False(await CanConnectAsync(started.Port));
        }

        [Fact]
        public async Task CodeThatAwaitsShutdownTask_CanWaitForTheServerToStop()
        {
            using var started = new StartedServer();

            var run = started.Server.RunAsync(Cancellation);

            async Task<bool> AfterShutdownAsync()
            {
                await started.Server.ShutdownTask.ConfigureAwait(false);

                // The server no longer accepts connections, now the sessions are waited for: there is none. This code ran inside
                // the stop of the server, which could not go on before it returned.
                return run.Wait(TimeSpan.FromSeconds(3), Cancellation);
            }

            var afterShutdown = AfterShutdownAsync();

            started.Server.Shutdown();

            Assert.True(await afterShutdown.WaitAsync(WaitTimeout, Cancellation), "RunAsync did not complete after Shutdown although no session is active");
        }

        [Fact]
        public async Task RunAsync_CompletesWhenTheServerIsStoppedWithStopAsync()
        {
            using var started = new StartedServer();

            var run = started.Server.RunAsync(Cancellation);

            Assert.False(run.IsCompleted, "RunAsync runs until the server is stopped");

            await started.Server.StopAsync(Cancellation);

            Assert.True(await CompletesAsync(run), "RunAsync does not complete after the server has been stopped");
            await run;
        }

        [Fact]
        public async Task StartAsync_OfADisposedServer_Fails()
        {
            var started = new StartedServer();
            started.Dispose();

            await Assert.ThrowsAsync<ObjectDisposedException>(() => started.Server.StartAsync(Cancellation));

            // stopping a server that has been disposed is not an error, the host stops and disposes in an order it chooses
            await started.Server.StopAsync(Cancellation);
        }
    }
}
