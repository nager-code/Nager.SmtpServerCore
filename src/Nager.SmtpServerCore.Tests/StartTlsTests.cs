using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Mail;
using Nager.SmtpServerCore.Storage;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies the upgrade of a connection with STARTTLS.
    /// </summary>
    public sealed class StartTlsTests
    {
        static readonly string Credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes("\0user\0password"));

        [Fact]
        public async Task StartTls_DiscardsTheAuthenticationOfTheUnprotectedConnection()
        {
            using var certificate = TestServer.CreateCertificate();
            await using var server = TestServer.Start(
                endpoint => endpoint.AllowUnsecureAuthentication().Certificate(certificate),
                services => services.Add((IUserAuthenticator)new RecordingUserAuthenticator()));

            ISessionContext? session = null;
            server.Server.SessionCreated += (_, args) => session = args.Context;

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");
            Assert.StartsWith("235 ", await client.CommandAsync($"AUTH PLAIN {Credentials}"));
            Assert.StartsWith("220 ", await client.CommandAsync("STARTTLS"));
            await client.UpgradeToTlsAsync();
            Assert.StartsWith("250", await client.CommandAsync("EHLO client"));

            Assert.True(session!.IsSecure);
            Assert.False(session.Authentication.IsAuthenticated, $"still authenticated as '{session.Authentication.User}'");

            // the client authenticates again over the protected connection
            Assert.StartsWith("235 ", await client.CommandAsync($"AUTH PLAIN {Credentials}"));
            Assert.True(session.Authentication.IsAuthenticated);
        }

        [Fact]
        public async Task StartTls_ProtectsTheCommandsThatFollow()
        {
            using var certificate = TestServer.CreateCertificate();
            await using var server = TestServer.Start(endpoint => endpoint.Certificate(certificate));
            using var client = await server.ConnectAndReadGreetingAsync();
            Assert.Contains("STARTTLS", await client.CommandAsync("EHLO client"));

            Assert.StartsWith("220 ", await client.CommandAsync("STARTTLS"));
            await client.UpgradeToTlsAsync();

            // STARTTLS is not offered a second time
            Assert.DoesNotContain("STARTTLS", await client.CommandAsync("EHLO client"));
            Assert.Equal("250 Ok", await client.SendMessageAsync());
        }

        /// <summary>
        /// Starts a server and collects the names of the commands that it executes.
        /// </summary>
        static TestServer StartAndRecordCommands(X509Certificate2 certificate, MockMessageStore store, ConcurrentQueue<string> commands)
        {
            var server = TestServer.Start(endpoint => endpoint.Certificate(certificate), services => services.Add((IMessageStore)store));

            server.Server.SessionCreated += (_, args) => args.Context.CommandExecuting += (_, e) => commands.Enqueue(e.Command.Name);

            return server;
        }

        [Fact]
        public async Task StartTls_DoesNotExecuteWhatArrivedInPlainTextBehindIt()
        {
            using var certificate = TestServer.CreateCertificate();
            var store = new MockMessageStore();
            var commands = new ConcurrentQueue<string>();
            await using var server = StartAndRecordCommands(certificate, store, commands);
            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            // Somebody between the client and the server adds commands to the packet with STARTTLS (CVE-2011-0411). A server that
            // reads them with the command and executes them after the handshake takes them for commands of the client that the
            // handshake has been made with: here it would start a message of the attacker in the protected session of the client.
            await client.SendAsync("STARTTLS\r\nMAIL FROM:<attacker@example.com>\r\nRCPT TO:<victim@example.com>\r\nDATA\r\n");
            Assert.StartsWith("220 ", await client.ReadReplyAsync());
            await client.UpgradeToTlsAsync();

            // the first reply over the protected connection answers the first command that has been sent over it
            var reply = await client.CommandAsync("EHLO client");

            Assert.StartsWith("250-", reply);
            Assert.Equal(new[] { "EHLO", "STARTTLS", "EHLO" }, commands);

            // the message of the client is its own
            Assert.Equal("250 Ok", await client.SendMessageAsync());

            var message = Assert.Single(store.Messages);

            Assert.Equal("from@example.com", message.Transaction.From.AsAddress());
            Assert.Equal("to@example.com", Assert.Single(message.Transaction.To).AsAddress());
            Assert.Equal(new[] { "EHLO", "STARTTLS", "EHLO", "EHLO", "MAIL", "RCPT", "DATA" }, commands);
        }

        [Fact]
        public async Task StartTls_EndsTheSession_WhenPlainTextArrivesWhereTheHandshakeIsExpected()
        {
            using var certificate = TestServer.CreateCertificate();
            var commands = new ConcurrentQueue<string>();
            await using var server = StartAndRecordCommands(certificate, new MockMessageStore(), commands);
            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            Assert.StartsWith("220 ", await client.CommandAsync("STARTTLS"));

            // the same attack, a moment later: the commands arrive when the server already waits for the handshake
            await client.SendAsync("MAIL FROM:<attacker@example.com>\r\n");

            // they are not a handshake, and nothing but a handshake is read from here on: the session ends without a reply
            Assert.Null(await client.ReadReplyAsync());
            await server.WaitForEndedSessionsAsync(1);
            Assert.Equal(new[] { "EHLO", "STARTTLS" }, commands);
        }

        [Fact]
        public void Handshake_IsMadeOnce()
        {
            using var certificate = TestServer.CreateCertificate();

            var options = SecurableDuplexPipe.CreateAuthenticationOptions(certificate, SslProtocols.Tls12 | SslProtocols.Tls13);

            // a client must not be able to make the server do the handshake again and again on one connection
            Assert.False(options.AllowRenegotiation);
            Assert.Same(certificate, options.ServerCertificate);
            Assert.Equal(SslProtocols.Tls12 | SslProtocols.Tls13, options.EnabledSslProtocols);
            Assert.False(options.ClientCertificateRequired);
        }

        [Fact]
        public void DefaultEndpoint_SupportsTls12AndTls13()
        {
            var protocols = new EndpointDefinitionBuilder().Build().SupportedSslProtocols;

            Assert.Equal(SslProtocols.Tls12 | SslProtocols.Tls13, protocols);
        }

        [Theory]
        [InlineData(SslProtocols.Tls12)]
        [InlineData(SslProtocols.Tls13)]
        public async Task DefaultEndpoint_AcceptsAClientThatOnlySupports(SslProtocols protocol)
        {
            using var certificate = TestServer.CreateCertificate();
            await using var server = TestServer.Start(endpoint => endpoint.IsSecure(true).Certificate(certificate));
            using var client = await server.ConnectAsync();

            // only TLS 1.2 was enabled, a client that requires TLS 1.3 could not connect
            await client.UpgradeToTlsAsync(new SslClientAuthenticationOptions { EnabledSslProtocols = protocol });

            Assert.Equal(protocol, client.SslProtocol);
            Assert.StartsWith("220 ", await client.ReadReplyAsync());
        }
    }
}
