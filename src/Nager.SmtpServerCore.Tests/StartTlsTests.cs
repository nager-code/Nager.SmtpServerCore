using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using System;
using System.Net.Security;
using System.Security.Authentication;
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

            Assert.True(session!.Pipe.IsSecure);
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
