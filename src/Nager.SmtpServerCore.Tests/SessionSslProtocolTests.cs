using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Storage;
using Nager.SmtpServerCore.Tests.Helpers;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies that the application can read the version of TLS that a connection is protected with from the context of the session:
    /// in the handlers of its events and in the message store.
    /// </summary>
    public sealed class SessionSslProtocolTests
    {
        static CancellationToken Cancellation => TestContext.Current.CancellationToken;

        /// <summary>
        /// What the application reads from the context of a session, at every place where it is given that context.
        /// </summary>
        sealed class Application : MessageStore
        {
            readonly ConcurrentQueue<(string Where, bool IsSecure, SslProtocols Protocol)> _seen = new ConcurrentQueue<(string, bool, SslProtocols)>();

            /// <summary>The context of the last session.</summary>
            public ISessionContext? Session { get; private set; }

            public void Observe(SmtpServer server)
            {
                server.SessionCreated += (_, args) =>
                {
                    Session = args.Context;

                    Read("SessionCreated", args.Context);

                    args.Context.CommandExecuting += (_, command) => Read($"{command.Command.Name} executing", command.Context);
                    args.Context.CommandExecuted += (_, command) => Read($"{command.Command.Name} executed", command.Context);
                };

                server.SessionCompleted += (_, args) => Read("SessionCompleted", args.Context);
            }

            public override Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer, CancellationToken cancellationToken)
            {
                Read("SaveAsync", context);

                return Task.FromResult(SmtpResponse.Ok);
            }

            /// <summary>What has been read at the given place, the first time it was reached.</summary>
            public SslProtocols At(string where)
            {
                var seen = _seen.FirstOrDefault(entry => entry.Where == where);

                Assert.True(seen.Where != null, $"the application has not been at '{where}', it has been at: {string.Join(", ", _seen.Select(entry => entry.Where))}");

                // the two properties say the same about the connection
                Assert.Equal(seen.Protocol != SslProtocols.None, seen.IsSecure);

                return seen.Protocol;
            }

            /// <summary>Everything that has been read, in the order of the session.</summary>
            public SslProtocols[] All => _seen.Select(entry => entry.Protocol).ToArray();

            void Read(string where, ISessionContext context) => _seen.Enqueue((where, context.IsSecure, context.SslProtocol));
        }

        static TestServer Start(Application application, Action<EndpointDefinitionBuilder> endpoint)
        {
            var server = TestServer.Start(endpoint, services => services.Add(application));

            application.Observe(server.Server);

            return server;
        }

        [Fact]
        public async Task SslProtocol_IsNone_OnAConnectionThatIsNotEncrypted()
        {
            var application = new Application();

            await using var server = Start(application, _ => { });

            using (var client = await server.ConnectAndReadGreetingAsync())
            {
                Assert.Equal("250 Ok", await client.SendMessageAsync());
                Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));
            }

            await server.WaitForEndedSessionsAsync(1);

            Assert.Equal(SslProtocols.None, application.At("SessionCreated"));
            Assert.Equal(SslProtocols.None, application.At("SaveAsync"));
            Assert.Equal(SslProtocols.None, application.At("SessionCompleted"));
            Assert.All(application.All, protocol => Assert.Equal(SslProtocols.None, protocol));
        }

        [Theory]
        [InlineData(SslProtocols.Tls12)]
        [InlineData(SslProtocols.Tls13)]
        public async Task SslProtocol_IsTheVersionThatHasBeenNegotiated_AfterStartTls(SslProtocols protocol)
        {
            var application = new Application();

            using var certificate = TestServer.CreateCertificate();
            await using var server = Start(application, endpoint => endpoint.Certificate(certificate));

            using (var client = await server.ConnectAndReadGreetingAsync())
            {
                Assert.Contains("STARTTLS", await client.CommandAsync("EHLO client"));
                Assert.StartsWith("220 ", await client.CommandAsync("STARTTLS"));

                await client.UpgradeToTlsAsync(new SslClientAuthenticationOptions { EnabledSslProtocols = protocol });

                // what the server says is what the client has negotiated
                Assert.Equal(protocol, client.SslProtocol);

                Assert.Equal("250 Ok", await client.SendMessageAsync());
                Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));
            }

            await server.WaitForEndedSessionsAsync(1);

            // the connection is not encrypted until the handshake that follows STARTTLS
            Assert.Equal(SslProtocols.None, application.At("SessionCreated"));
            Assert.Equal(SslProtocols.None, application.At("EHLO executed"));
            Assert.Equal(SslProtocols.None, application.At("STARTTLS executing"));

            // and it is from there on, for the command itself and for everything that follows
            Assert.Equal(protocol, application.At("STARTTLS executed"));
            Assert.Equal(protocol, application.At("MAIL executing"));
            Assert.Equal(protocol, application.At("DATA executing"));
            Assert.Equal(protocol, application.At("SaveAsync"));
            Assert.Equal(protocol, application.At("DATA executed"));
            Assert.Equal(protocol, application.At("QUIT executed"));
            Assert.Equal(protocol, application.At("SessionCompleted"));
        }

        [Theory]
        [InlineData(SslProtocols.Tls12)]
        [InlineData(SslProtocols.Tls13)]
        public async Task SslProtocol_IsTheVersionThatHasBeenNegotiated_OnASecureEndpoint(SslProtocols protocol)
        {
            var application = new Application();

            using var certificate = TestServer.CreateCertificate();
            await using var server = Start(application, endpoint => endpoint.IsSecure(true).Certificate(certificate));

            using (var client = await server.ConnectAsync())
            {
                await client.UpgradeToTlsAsync(new SslClientAuthenticationOptions { EnabledSslProtocols = protocol });

                Assert.Equal(protocol, client.SslProtocol);
                Assert.StartsWith("220 ", await client.ReadReplyAsync());

                Assert.Equal("250 Ok", await client.SendMessageAsync());
                Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));
            }

            await server.WaitForEndedSessionsAsync(1);

            // the session is created when the connection has been accepted, the handshake follows
            Assert.Equal(SslProtocols.None, application.At("SessionCreated"));

            // every command and the store see the version that has been negotiated
            Assert.Equal(protocol, application.At("EHLO executing"));
            Assert.Equal(protocol, application.At("SaveAsync"));
            Assert.Equal(protocol, application.At("SessionCompleted"));
            Assert.All(application.All.Skip(1), seen => Assert.Equal(protocol, seen));
        }

        [Fact]
        public async Task SslProtocol_CanBeReadWhenTheSessionHasEnded()
        {
            var application = new Application();

            using var certificate = TestServer.CreateCertificate();
            await using var server = Start(application, endpoint => endpoint.IsSecure(true).Certificate(certificate));

            using (var client = await server.ConnectAsync())
            {
                await client.UpgradeToTlsAsync();

                Assert.StartsWith("220 ", await client.ReadReplyAsync());
                Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));
                Assert.Null(await client.ReadReplyAsync());
            }

            await server.WaitForEndedSessionsAsync(1);

            // an application that kept the context, e.g. for a task that works on the message later, asks about a connection
            // that has been closed: there is no connection any more that could be encrypted
            Assert.True(await TestServer.WaitUntilAsync(() => application.Session!.IsSecure == false), "the connection of the session has not been closed");
            Assert.Equal(SslProtocols.None, application.Session!.SslProtocol);
        }

        [Fact]
        public async Task Pipe_RemembersTheVersion_WhenItsStreamHasBeenClosed()
        {
            using var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();

            using var tcpClient = new TcpClient();
            await tcpClient.ConnectAsync((IPEndPoint)listener.LocalEndpoint, Cancellation);

            using var connection = await listener.AcceptTcpClientAsync(Cancellation);
            using var certificate = TestServer.CreateCertificate();

            var pipe = new SecurableDuplexPipe(connection.GetStream(), () => { });

            Assert.False(pipe.IsSecure);
            Assert.Equal(SslProtocols.None, pipe.SslProtocol);

            await using var client = new SslStream(tcpClient.GetStream());

            var handshake = client.AuthenticateAsClientAsync(
                new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = (_, _, _, _) => true },
                Cancellation);

            await pipe.UpgradeAsync(certificate, SslProtocols.Tls12 | SslProtocols.Tls13, Cancellation);
            await handshake;

            Assert.True(pipe.IsSecure);
            Assert.Equal(client.SslProtocol, pipe.SslProtocol);

            // The session ends: it completes the reader, which closes the stream, and releases the pipe after that. A stream that
            // has been closed does not answer for its version any more, whoever asked in between got an ObjectDisposedException.
            await pipe.Input.CompleteAsync();

            Assert.Equal(client.SslProtocol, pipe.SslProtocol);

            pipe.Dispose();

            Assert.False(pipe.IsSecure);
            Assert.Equal(SslProtocols.None, pipe.SslProtocol);
        }
    }
}
