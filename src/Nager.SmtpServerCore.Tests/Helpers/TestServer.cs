using Microsoft.Extensions.DependencyInjection;
using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.Net;
using Nager.SmtpServerCore.Protocol;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests.Helpers
{
    /// <summary>
    /// A running <see cref="SmtpServer"/> that listens on a free loopback port, so the tests can run in parallel.
    /// </summary>
    internal sealed class TestServer : IAsyncDisposable
    {
        static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);

        readonly CancellationTokenSource _cancellationTokenSource = new CancellationTokenSource();
        readonly List<int> _ports = new List<int>();
        int _endedSessions;
        ServiceProvider? _serviceProvider;

        TestServer(SmtpServerOptions options, EndpointListenerFactory listenerFactory, Func<SmtpServer> createServer)
        {
            listenerFactory.EndpointStarted += (_, args) => _ports.Add(((IPEndPoint)args.LocalEndPoint).Port);

            Server = createServer();
            Server.SessionCreated += (_, args) => args.Context.ResponseException += (_, e) => ResponseExceptions.Enqueue(e.Exception);
            Server.SessionCompleted += (_, _) => Interlocked.Increment(ref _endedSessions);
            Server.SessionCancelled += (_, _) => Interlocked.Increment(ref _endedSessions);
            Server.SessionFaulted += (_, args) =>
            {
                Faults.Enqueue(args.Exception);
                Interlocked.Increment(ref _endedSessions);
            };

            Completion = Server.RunAsync(_cancellationTokenSource.Token);
        }

        /// <summary>
        /// An endpoint on the loopback address, the operating system assigns a free port.
        /// </summary>
        public static IPEndPoint LoopbackEndpoint => new IPEndPoint(IPAddress.Loopback, 0);

        /// <summary>
        /// Starts a server with a single endpoint.
        /// </summary>
        public static TestServer Start(
            Action<EndpointDefinitionBuilder>? endpoint = null,
            Action<TestServices>? services = null,
            Action<SmtpServerOptionsBuilder>? options = null)
        {
            var serviceProvider = new TestServices();
            services?.Invoke(serviceProvider);

            var optionsBuilder = new SmtpServerOptionsBuilder()
                .ServerName("localhost")
                .Endpoint(endpointBuilder =>
                {
                    endpointBuilder.Endpoint(LoopbackEndpoint);
                    endpoint?.Invoke(endpointBuilder);
                });

            options?.Invoke(optionsBuilder);

            return Start(optionsBuilder.Build(), serviceProvider);
        }

        /// <summary>
        /// Starts a server with the given options, the endpoints should use <see cref="LoopbackEndpoint"/>.
        /// </summary>
        public static TestServer Start(SmtpServerOptions options, TestServices services)
        {
            if (services.EndpointListenerFactory is EndpointListenerFactory == false)
            {
                services.Add(new EndpointListenerFactory());
            }

            return new TestServer(options, (EndpointListenerFactory)services.EndpointListenerFactory, () => new SmtpServer(options, services.Build()));
        }

        /// <summary>
        /// Starts a server that takes its services from a dependency injection container.
        /// </summary>
        public static TestServer Start(SmtpServerOptions options, Action<IServiceCollection> configure)
        {
            var listenerFactory = new EndpointListenerFactory();

            var services = new ServiceCollection();
            services.AddSingleton<IEndpointListenerFactory>(listenerFactory);
            configure(services);

            var serviceProvider = services.BuildServiceProvider(validateScopes: true);

            return new TestServer(options, listenerFactory, () => new SmtpServer(options, serviceProvider)) { _serviceProvider = serviceProvider };
        }

        public SmtpServer Server { get; }

        /// <summary>The port of the first endpoint.</summary>
        public int Port => _ports[0];

        /// <summary>The task returned by <see cref="SmtpServer.RunAsync"/>.</summary>
        public Task Completion { get; }

        /// <summary>The exceptions of the sessions that faulted.</summary>
        public ConcurrentQueue<Exception> Faults { get; } = new ConcurrentQueue<Exception>();

        /// <summary>The error replies that have been reported through <see cref="ISessionContext.ResponseException"/>.</summary>
        public ConcurrentQueue<SmtpResponseException> ResponseExceptions { get; } = new ConcurrentQueue<SmtpResponseException>();

        /// <summary>The number of sessions that completed, have been cancelled or faulted.</summary>
        public int EndedSessions => Volatile.Read(ref _endedSessions);

        public string DescribeFaults() => Faults.IsEmpty ? "no session faulted" : $"session faulted with: {string.Join(" | ", Faults)}";

        /// <summary>
        /// Another address of the host than the one that the clients of the tests connect from. To the server it is another client.
        /// </summary>
        public static IPAddress OtherLocalAddress { get; } = IPAddress.Parse("127.0.0.2");

        /// <summary>
        /// Connects a client without reading the greeting.
        /// </summary>
        /// <param name="endpointIndex">The index of the endpoint to connect to.</param>
        /// <param name="from">The address that the client connects from, 127.0.0.1 if it is null.</param>
        public async Task<TestClient> ConnectAsync(int endpointIndex = 0, IPAddress? from = null)
        {
            var tcpClient = from == null ? new TcpClient() : new TcpClient(new IPEndPoint(from, 0));
            await tcpClient.ConnectAsync(new IPEndPoint(IPAddress.Loopback, _ports[endpointIndex]));

            return new TestClient(tcpClient);
        }

        /// <summary>
        /// Connects a client and reads the greeting.
        /// </summary>
        /// <param name="from">The address that the client connects from, 127.0.0.1 if it is null.</param>
        public async Task<TestClient> ConnectAndReadGreetingAsync(IPAddress? from = null)
        {
            var client = await ConnectAsync(from: from);
            var greeting = await client.ReadReplyAsync();

            // a client that is refused (421) or gets no answer is not one that a test can go on with
            Assert.True(greeting?.StartsWith("220 ", StringComparison.Ordinal) == true, $"the server did not greet the client but answered: {greeting ?? "nothing"}");

            return client;
        }

        /// <summary>
        /// Waits until the condition is met, the server works on other threads than the test.
        /// </summary>
        public static async Task<bool> WaitUntilAsync(Func<bool> condition)
        {
            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            while (condition() == false)
            {
                if (stopwatch.Elapsed > StopTimeout)
                {
                    return false;
                }

                await Task.Delay(10);
            }

            return true;
        }

        /// <summary>
        /// Waits until the given number of sessions have ended.
        /// </summary>
        public async Task WaitForEndedSessionsAsync(int count)
        {
            Assert.True(await WaitUntilAsync(() => EndedSessions >= count), $"{EndedSessions} of {count} sessions have ended");
        }

        /// <summary>
        /// Waits until the server holds nothing any more for the sessions that have ended. The application is told that a session
        /// ended before its connection is closed and its slots are free: a client that connects right after that can still be
        /// counted as one that has the session open.
        /// </summary>
        /// <param name="open">The number of sessions that are still open.</param>
        public async Task WaitForReleasedSessionsAsync(int open = 0)
        {
            Assert.True(await WaitUntilAsync(() => Server.SessionCount <= open), $"the server still holds {Server.SessionCount} session(s), {open} are open");
        }

        /// <summary>
        /// Stops the server.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            _cancellationTokenSource.Cancel();

            await Task.WhenAny(Completion, Task.Delay(StopTimeout));

            Server.Dispose();

            if (_serviceProvider != null)
            {
                await _serviceProvider.DisposeAsync();
            }
        }

        /// <summary>
        /// Creates a self signed certificate for localhost.
        /// </summary>
        public static X509Certificate2 CreateCertificate() => SmtpServerTests.CreateSelfSignedCertificate("localhost");
    }
}
