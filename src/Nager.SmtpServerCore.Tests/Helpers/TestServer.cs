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

        TestServer(ISmtpServerOptions options, IServiceProvider serviceProvider)
        {
            var listenerFactory = serviceProvider.GetService(typeof(IEndpointListenerFactory)) as EndpointListenerFactory ?? new EndpointListenerFactory();
            listenerFactory.EndpointStarted += (_, args) => _ports.Add(((IPEndPoint)args.LocalEndPoint).Port);

            Server = new SmtpServer(options, new ListenerFactoryOverride(serviceProvider, listenerFactory));
            Server.SessionCreated += (_, args) => args.Context.ResponseException += (_, e) => ResponseExceptions.Enqueue(e.Exception);
            Server.SessionCompleted += (_, _) => Interlocked.Increment(ref _endedSessions);
            Server.SessionCancelled += (_, _) => Interlocked.Increment(ref _endedSessions);
            Server.SessionFaulted += (_, args) =>
            {
                Faults.Enqueue(args.Exception);
                Interlocked.Increment(ref _endedSessions);
            };

            Completion = Server.StartAsync(_cancellationTokenSource.Token);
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
            Action<ServiceProvider>? services = null,
            Action<SmtpServerOptionsBuilder>? options = null)
        {
            var serviceProvider = new ServiceProvider();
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
        public static TestServer Start(ISmtpServerOptions options, IServiceProvider serviceProvider)
        {
            return new TestServer(options, serviceProvider);
        }

        public SmtpServer Server { get; }

        /// <summary>The task returned by <see cref="SmtpServer.StartAsync"/>.</summary>
        public Task Completion { get; }

        /// <summary>The exceptions of the sessions that faulted.</summary>
        public ConcurrentQueue<Exception> Faults { get; } = new ConcurrentQueue<Exception>();

        /// <summary>The error replies that have been reported through <see cref="ISessionContext.ResponseException"/>.</summary>
        public ConcurrentQueue<SmtpResponseException> ResponseExceptions { get; } = new ConcurrentQueue<SmtpResponseException>();

        /// <summary>The number of sessions that completed, have been cancelled or faulted.</summary>
        public int EndedSessions => Volatile.Read(ref _endedSessions);

        public string DescribeFaults() => Faults.IsEmpty ? "no session faulted" : $"session faulted with: {string.Join(" | ", Faults)}";

        /// <summary>
        /// Connects a client without reading the greeting.
        /// </summary>
        public async Task<TestClient> ConnectAsync(int endpointIndex = 0)
        {
            var tcpClient = new TcpClient();
            await tcpClient.ConnectAsync(new IPEndPoint(IPAddress.Loopback, _ports[endpointIndex]));

            return new TestClient(tcpClient);
        }

        /// <summary>
        /// Connects a client and reads the greeting.
        /// </summary>
        public async Task<TestClient> ConnectAndReadGreetingAsync()
        {
            var client = await ConnectAsync();
            await client.ReadReplyAsync();

            return client;
        }

        /// <summary>
        /// Stops the server.
        /// </summary>
        public async ValueTask DisposeAsync()
        {
            _cancellationTokenSource.Cancel();

            await Task.WhenAny(Completion, Task.Delay(StopTimeout));

            Server.Dispose();
        }

        /// <summary>
        /// Creates a self signed certificate for localhost.
        /// </summary>
        public static X509Certificate2 CreateCertificate() => SmtpServerTests.CreateSelfSignedCertificate("localhost");

        sealed class ListenerFactoryOverride : IServiceProvider
        {
            readonly IServiceProvider _inner;
            readonly IEndpointListenerFactory _listenerFactory;

            public ListenerFactoryOverride(IServiceProvider inner, IEndpointListenerFactory listenerFactory)
            {
                _inner = inner;
                _listenerFactory = listenerFactory;
            }

            public object? GetService(Type serviceType)
                => serviceType == typeof(IEndpointListenerFactory) ? _listenerFactory : _inner.GetService(serviceType);
        }
    }
}
