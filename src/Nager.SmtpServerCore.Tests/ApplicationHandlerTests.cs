using Microsoft.Extensions.Logging;
using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Net;
using Nager.SmtpServerCore.Storage;
using Nager.SmtpServerCore.Tests.Helpers;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies that a handler of the application for an event of the server does not change what the server does when it fails.
    /// </summary>
    public sealed class ApplicationHandlerTests
    {
        static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

        static CancellationToken Cancellation => TestContext.Current.CancellationToken;

        static SmtpServerOptions Options(int endpoints)
        {
            var builder = new SmtpServerOptionsBuilder().ServerName("localhost");

            for (var i = 0; i < endpoints; i++)
            {
                builder.Endpoint(endpoint => endpoint.Endpoint(TestServer.LoopbackEndpoint));
            }

            return builder.Build();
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

        static async Task<string> ReadGreetingAsync(int port)
        {
            try
            {
                var tcpClient = new TcpClient();
                await tcpClient.ConnectAsync(IPAddress.Loopback, port, Cancellation);

                using var client = new TestClient(tcpClient);

                return await client.ReadReplyAsync(TimeSpan.FromSeconds(2)) ?? "connection closed";
            }
            catch (SocketException)
            {
                return "connection refused";
            }
            catch (TimeoutException)
            {
                return "connected, no greeting";
            }
        }

        /// <summary>
        /// A factory that knows the ports of its endpoints and whose first accepts fail, as they do when the process has run out of file descriptors.
        /// </summary>
        sealed class ListenerFactory : EndpointListenerFactory
        {
            int _failingAccepts;

            public ListenerFactory(int failingAccepts = 0)
            {
                _failingAccepts = failingAccepts;

                EndpointStarted += (_, args) => Ports.Add(((IPEndPoint)args.LocalEndPoint).Port);
            }

            public List<int> Ports { get; } = new List<int>();

            public TaskCompletionSource AcceptFailed { get; } = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            public override IEndpointListener CreateListener(EndpointDefinition endpointDefinition)
            {
                return new Listener(base.CreateListener(endpointDefinition), this);
            }

            sealed class Listener : IEndpointListener
            {
                readonly IEndpointListener _listener;
                readonly ListenerFactory _factory;

                public Listener(IEndpointListener listener, ListenerFactory factory)
                {
                    _listener = listener;
                    _factory = factory;
                }

                public async Task<ISecurableDuplexPipe> GetPipeAsync(ISessionContext context, CancellationToken cancellationToken)
                {
                    if (Interlocked.Decrement(ref _factory._failingAccepts) >= 0)
                    {
                        await Task.Yield();

                        _factory.AcceptFailed.TrySetResult();

                        throw new SocketException((int)SocketError.TooManyOpenSockets);
                    }

                    return await _listener.GetPipeAsync(context, cancellationToken);
                }

                public void Dispose() => _listener.Dispose();
            }
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        public async Task HandlerThatFailsForAConnectionThatCouldNotBeAccepted_DoesNotStopTheEndpointFromAccepting(int endpoints)
        {
            var logs = new TestLoggerFactory();
            var listenerFactory = new ListenerFactory(failingAccepts: 1);

            using var server = new SmtpServer(Options(endpoints), new SmtpServerServices { MessageStore = MessageStore.Null, EndpointListenerFactory = listenerFactory, LoggerFactory = logs });

            // A handler that takes the address of the client from the context, as a handler for the sessions that faulted does.
            // The session of a connection that could not be accepted has no client: KeyNotFoundException.
            server.SessionFaulted += (_, args) => GC.KeepAlive(args.Context.Properties[EndpointListener.RemoteEndPointKey]);

            await server.StartAsync(Cancellation);
            await listenerFactory.AcceptFailed.Task.WaitAsync(WaitTimeout, Cancellation);

            Assert.True(await TestServer.WaitUntilAsync(() => logs.Find("EventHandlerFailed") != null), "the failure of the handler has not been logged");

            // The exception of the handler left the loop that accepts the connections. With one endpoint the server stopped listening
            // without a word, with two the endpoint kept its port and never accepted a connection again.
            foreach (var port in listenerFactory.Ports)
            {
                Assert.StartsWith("220 ", await ReadGreetingAsync(port));
            }

            Assert.False(server.ShutdownTask.IsCompleted);

            // the reason is logged before the application is told, and its own failure as an error
            var entries = logs.Entries.Where(entry => entry.EventId.Name is "AcceptFailed" or "EventHandlerFailed").ToList();

            Assert.Equal(["AcceptFailed", "EventHandlerFailed"], entries.Select(entry => entry.EventId.Name));
            Assert.IsType<SocketException>(entries[0].Exception);
            Assert.Equal(LogLevel.Error, entries[1].Level);
            Assert.IsType<KeyNotFoundException>(entries[1].Exception);
            Assert.Contains("SessionFaulted", entries[1].Message, StringComparison.Ordinal);

            await server.StopAsync(new CancellationToken(true)).WaitAsync(WaitTimeout, Cancellation);
        }

        [Fact]
        public async Task HandlerOfEndpointStartedThatFails_DoesNotLeaveTheEndpointOpen()
        {
            // a port that is free
            int port;
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }

            var fail = true;
            var listenerFactory = new EndpointListenerFactory();

            listenerFactory.EndpointStarted += (_, _) =>
            {
                if (fail)
                {
                    fail = false;

                    throw new InvalidOperationException("the handler of the application failed");
                }
            };

            var options = new SmtpServerOptionsBuilder().ServerName("localhost").Endpoint(endpoint => endpoint.Endpoint(new IPEndPoint(IPAddress.Loopback, port))).Build();

            using var server = new SmtpServer(options, new SmtpServerServices { MessageStore = MessageStore.Null, EndpointListenerFactory = listenerFactory });

            // the start fails with the exception of the handler, the application is the one that called it
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => server.StartAsync(Cancellation));
            Assert.Equal("the handler of the application failed", exception.Message);

            // the endpoint had been opened already and nobody closed it: the port stayed taken as long as the process lived
            Assert.False(await CanConnectAsync(port), "the port is still open");

            // and a start that failed can be repeated, it failed with 'address already in use' on the port of the server itself
            await server.StartAsync(Cancellation);

            Assert.StartsWith("220 ", await ReadGreetingAsync(port));
        }

        [Fact]
        public async Task HandlerOfEndpointStoppedThatFails_DoesNotKeepTheServerFromStopping()
        {
            var ports = new List<int>();
            var stopped = 0;
            var listenerFactory = new EndpointListenerFactory();

            listenerFactory.EndpointStarted += (_, args) => ports.Add(((IPEndPoint)args.LocalEndPoint).Port);
            listenerFactory.EndpointStopped += (_, _) =>
            {
                Interlocked.Increment(ref stopped);

                throw new InvalidOperationException("the handler of the application failed");
            };

            var logs = new TestLoggerFactory();

            using var server = new SmtpServer(Options(endpoints: 2), new SmtpServerServices { MessageStore = MessageStore.Null, EndpointListenerFactory = listenerFactory, LoggerFactory = logs });

            await server.StartAsync(Cancellation);

            // a client that is connected when the server stops
            using var tcpClient = new TcpClient();
            await tcpClient.ConnectAsync(IPAddress.Loopback, ports[0], Cancellation);
            using var client = new TestClient(tcpClient);
            Assert.StartsWith("220 ", await client.ReadReplyAsync());

            // whoever stops the server gets to know that something failed
            var failure = await Assert.ThrowsAnyAsync<Exception>(() => server.StopAsync(new CancellationToken(true)).WaitAsync(WaitTimeout, Cancellation));

            // The server has stopped all the same. The exception of the first endpoint ended the stop: the second endpoint stayed open,
            // ShutdownTask never completed and the sessions were not waited for.
            Assert.Equal(2, stopped);

            foreach (var port in ports)
            {
                Assert.False(await CanConnectAsync(port), $"the endpoint {port} is still open");
            }

            Assert.True(server.ShutdownTask.IsCompleted);
            Assert.Equal("421 The session has been cancelled.", await client.ReadReplyAsync());
            Assert.NotNull(logs.Find("ServerStopped"));

            var failures = Assert.IsType<AggregateException>(failure).InnerExceptions;

            Assert.Equal(2, failures.Count);
            Assert.All(failures, exception => Assert.Equal("the handler of the application failed", Assert.IsType<InvalidOperationException>(exception).Message));
        }

        [Fact]
        public async Task HandlerOfEndpointStoppedThatFails_DoesNotKeepTheServerFromWaitingForItsSessions()
        {
            var ports = new List<int>();
            var listenerFactory = new EndpointListenerFactory();

            listenerFactory.EndpointStarted += (_, args) => ports.Add(((IPEndPoint)args.LocalEndPoint).Port);
            listenerFactory.EndpointStopped += (_, _) => throw new InvalidOperationException("the handler of the application failed");

            using var server = new SmtpServer(Options(endpoints: 1), new SmtpServerServices { MessageStore = MessageStore.Null, EndpointListenerFactory = listenerFactory });

            await server.StartAsync(Cancellation);

            // a client that is connected when the server stops, it may finish
            using var tcpClient = new TcpClient();
            await tcpClient.ConnectAsync(IPAddress.Loopback, ports[0], Cancellation);
            using var client = new TestClient(tcpClient);
            Assert.StartsWith("220 ", await client.ReadReplyAsync());

            var stop = server.StopAsync(Cancellation);

            await server.ShutdownTask.WaitAsync(WaitTimeout, Cancellation);

            // The exception of the handler is reported when the server has stopped, and that is when the client has finished:
            // it ended the stop, the task of StopAsync failed while the session was still active.
            await Task.Delay(200, Cancellation);

            Assert.False(stop.IsCompleted, $"the server has not waited for its session, the status of its task: {stop.Status}");
            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));
            Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));

            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => stop.WaitAsync(WaitTimeout, Cancellation));

            Assert.Equal("the handler of the application failed", failure.Message);
        }

        [Fact]
        public async Task EndpointThatIsClosedBecauseAHandlerOfEndpointStartedFailed_IsReportedAsStopped()
        {
            var listenerFactory = new EndpointListenerFactory();
            var open = new List<EndPoint>();

            // one part of the application keeps track of the endpoints that are open, e.g. it registers them where the clients find them
            listenerFactory.EndpointStarted += (_, args) => open.Add(args.LocalEndPoint);
            listenerFactory.EndpointStopped += (_, args) => open.Remove(args.LocalEndPoint);

            // another part of it fails
            listenerFactory.EndpointStarted += (_, _) => throw new InvalidOperationException("the handler of the application failed");

            // and what is told about an endpoint that is gone again does not decide what the caller gets to know
            listenerFactory.EndpointStopped += (_, _) => throw new NotSupportedException("the handler of the application failed again");

            using var server = new SmtpServer(Options(endpoints: 1), new SmtpServerServices { MessageStore = MessageStore.Null, EndpointListenerFactory = listenerFactory });

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => server.StartAsync(Cancellation));
            Assert.Equal("the handler of the application failed", exception.Message);

            // the endpoint has been closed by the factory and nobody was told: the application kept an endpoint that does not exist
            Assert.Empty(open);
        }

        public enum HowTheSessionEnds
        {
            Completed,
            Cancelled,
            Faulted,
        }

        [Theory]
        [InlineData(HowTheSessionEnds.Completed)]
        [InlineData(HowTheSessionEnds.Cancelled)]
        [InlineData(HowTheSessionEnds.Faulted)]
        public async Task HandlerThatFailsForTheEndOfASession_ChangesNothingAboutTheSession(HowTheSessionEnds how)
        {
            var logs = new TestLoggerFactory();
            var meters = new TestMeterFactory();
            var events = new ConcurrentQueue<string>();
            var fail = true;

            await using var server = TestServer.Start(
                endpoint => endpoint.SessionTimeout(how == HowTheSessionEnds.Cancelled ? TimeSpan.FromMilliseconds(200) : TimeSpan.FromMinutes(2)),
                services =>
                {
                    services.Add(logs);
                    services.Add(meters);
                });

            void Handle(string name)
            {
                events.Enqueue(name);

                if (fail)
                {
                    throw new InvalidOperationException("the handler of the application failed");
                }
            }

            server.Server.SessionCreated += (_, _) =>
            {
                if (how == HowTheSessionEnds.Faulted && fail)
                {
                    throw new NotSupportedException("the session fails");
                }
            };

            server.Server.SessionCompleted += (_, _) => Handle("SessionCompleted");
            server.Server.SessionCancelled += (_, _) => Handle("SessionCancelled");
            server.Server.SessionFaulted += (_, _) => Handle("SessionFaulted");

            using (var client = await server.ConnectAsync())
            {
                switch (how)
                {
                    case HowTheSessionEnds.Completed:
                        Assert.StartsWith("220 ", await client.ReadReplyAsync());
                        Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));
                        break;

                    case HowTheSessionEnds.Cancelled:
                        Assert.StartsWith("220 ", await client.ReadReplyAsync());
                        Assert.StartsWith("421 ", await client.ReadReplyAsync());
                        break;
                }

                // the connection is closed in every case
                Assert.Null(await client.ReadReplyAsync());
            }

            var expected = "Session" + how;

            Assert.True(await TestServer.WaitUntilAsync(() => logs.Find("EventHandlerFailed") != null), "the failure of the handler has not been logged");
            await Task.Delay(100, Cancellation);

            // The session is reported once, as what it was. A session that completed was reported as faulted as well when the
            // handler for its end failed, and the exception of a handler for a cancelled or faulted session was lost with its task.
            Assert.Equal([expected], events);

            var failure = logs.Find("EventHandlerFailed")!;

            Assert.Equal(LogLevel.Error, failure.Level);
            Assert.Contains(expected, failure.Message, StringComparison.Ordinal);
            Assert.Equal("the handler of the application failed", Assert.IsType<InvalidOperationException>(failure.Exception).Message);

            var reported = logs.Entries.Select(entry => entry.EventId.Name).Where(name => name is "SessionCompleted" or "SessionCancelled" or "SessionFaulted").ToList();

            Assert.Equal([expected], reported);
            Assert.Single(meters.Of("smtp.server.session.duration"));

            // the server goes on as if nothing had happened
            fail = false;

            using (var client = await server.ConnectAndReadGreetingAsync())
            {
                Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));
            }

            Assert.True(await TestServer.WaitUntilAsync(() => events.Count == 2), "the second session has not been reported");
            Assert.Equal([expected, "SessionCompleted"], events);
        }
    }
}
