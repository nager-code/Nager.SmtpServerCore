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

            await started.Server.StopAsync(Cancellation);

            // stopping twice is not an error either
            await started.Server.StartAsync(Cancellation);
            await started.Server.StopAsync(Cancellation);
            await started.Server.StopAsync(Cancellation);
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
