using Microsoft.Extensions.Logging;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Tests.Helpers;
using System;
using System.Linq;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies what happens around the TLS handshake, after STARTTLS and on an endpoint that speaks TLS from the first byte:
    /// how long the server waits for it, what a client is told that cannot get one and what a failed one is taken for.
    /// </summary>
    public sealed class TlsHandshakeTests
    {
        static CancellationToken Cancellation => TestContext.Current.CancellationToken;

        /// <summary>
        /// A certificate store that does not answer until the test lets it.
        /// </summary>
        sealed class UnreliableCertificateFactory : ICertificateFactory
        {
            readonly X509Certificate _certificate;

            public UnreliableCertificateFactory(X509Certificate certificate)
            {
                _certificate = certificate;
            }

            public bool IsAvailable { get; set; }

            public X509Certificate GetServerCertificate(ISessionContext sessionContext)
            {
                return IsAvailable ? _certificate : throw new InvalidOperationException("the certificate store does not answer");
            }
        }

        /// <summary>
        /// A command of the application that fails with the exception of a TLS handshake, e.g. of a connection of its own.
        /// </summary>
        sealed class FailingCommand : SmtpCommand
        {
            public FailingCommand() : base("XFAIL") { }

            public override Task<bool> ExecuteAsync(SmtpCommandContext context, CancellationToken cancellationToken)
            {
                throw new AuthenticationException("the directory of the application does not trust us");
            }
        }

        /// <summary>
        /// Connects a client and brings it to the point at which the server waits for the handshake.
        /// </summary>
        static async Task<TestClient> ConnectAndAwaitHandshakeAsync(TestServer server, bool implicitTls)
        {
            var client = await server.ConnectAsync();

            if (implicitTls == false)
            {
                Assert.StartsWith("220 ", await client.ReadReplyAsync());
                Assert.Contains("STARTTLS", await client.CommandAsync("EHLO client"));
                Assert.Equal("220 ready when you are", await client.CommandAsync("STARTTLS"));
            }

            return client;
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ClientThatDoesNotStartTheHandshake_IsNotWaitedForLongerThanForACommand(bool implicitTls)
        {
            var clock = new TestTimeProvider();
            using var logs = new TestLoggerFactory();
            using var certificate = TestServer.CreateCertificate();

            // the timeout of the session is switched off, nothing else ends a session that waits
            await using var server = TestServer.Start(
                endpoint => endpoint.Certificate(certificate).IsSecure(implicitTls).SessionTimeout(Timeout.InfiniteTimeSpan),
                services =>
                {
                    services.Add(clock);
                    services.Add(logs);
                },
                options => options.CommandWaitTimeout(TimeSpan.FromMinutes(5)));

            using var client = await ConnectAndAwaitHandshakeAsync(server, implicitTls);

            // the timeout of the session, of every command that has been read, and of the handshake
            await clock.WaitForTimersAsync(implicitTls ? 2 : 4);

            clock.Advance(TimeSpan.FromMinutes(4));
            await Task.Delay(100, Cancellation);
            Assert.Equal(0, server.EndedSessions);

            clock.Advance(TimeSpan.FromMinutes(1));
            await server.WaitForEndedSessionsAsync(1);

            // the session ends like every session whose handshake failed
            var fault = Assert.IsType<AuthenticationException>(Assert.Single(server.Faults));
            Assert.IsType<TimeoutException>(fault.InnerException);

            // the client would read a reply in plain text as a part of the handshake, the connection is closed without one
            Assert.Null(await client.ReadReplyAsync());

            // every port scanner does that
            Assert.DoesNotContain(logs.Entries, entry => entry.Level >= LogLevel.Warning);
            Assert.NotNull(logs.Find("HandshakeFailed"));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task SessionThatIsCancelledDuringTheHandshake_WritesNothingInPlainText(bool implicitTls)
        {
            var clock = new TestTimeProvider();
            using var certificate = TestServer.CreateCertificate();

            await using var server = TestServer.Start(
                endpoint => endpoint.Certificate(certificate).IsSecure(implicitTls).SessionTimeout(TimeSpan.FromMinutes(2)),
                services => services.Add(clock),
                options => options.CommandWaitTimeout(TimeSpan.FromMinutes(5)));

            using var client = await ConnectAndAwaitHandshakeAsync(server, implicitTls);
            await clock.WaitForTimersAsync(implicitTls ? 2 : 4);

            // the timeout of the session elapses while the server waits for the handshake
            clock.Advance(TimeSpan.FromMinutes(2));
            await server.WaitForEndedSessionsAsync(1);

            // "421 The session has been cancelled." would arrive where the client expects the answer to its handshake
            Assert.Null(await client.ReadReplyAsync());
            Assert.True(server.Faults.IsEmpty, server.DescribeFaults());
        }

        [Fact]
        public async Task StartTls_WithoutACertificateAtTheMoment_IsRefusedAndTheSessionGoesOn()
        {
            using var certificate = TestServer.CreateCertificate();
            var certificateFactory = new UnreliableCertificateFactory(certificate);

            await using var server = TestServer.Start(endpoint => endpoint.Certificate(certificateFactory));

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            // RFC 3207: "454 TLS not available due to temporary reason". With "220" the client would start a handshake that nobody answers.
            Assert.Equal("454 TLS not available due to temporary reason, 4 retry(ies) remaining.", await client.CommandAsync("STARTTLS"));
            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));

            // the application gets to know why
            Assert.IsType<InvalidOperationException>(Assert.Single(server.ResponseExceptions).InnerException);
            Assert.True(server.Faults.IsEmpty, server.DescribeFaults());

            // and the client can try again
            certificateFactory.IsAvailable = true;

            Assert.Equal("220 ready when you are", await client.CommandAsync("STARTTLS"));
            await client.UpgradeToTlsAsync();
            Assert.Contains("250", await client.CommandAsync("EHLO client"));
        }

        [Theory]
        [InlineData("plain text")]
        [InlineData("protocol that is not offered")]
        [InlineData("no handshake after STARTTLS")]
        public async Task ClientThatFailsTheHandshake_IsNotAnErrorOfTheServer(string how)
        {
            using var logs = new TestLoggerFactory();
            using var certificate = TestServer.CreateCertificate();

            await using var server = TestServer.Start(
                endpoint => endpoint.Certificate(certificate).IsSecure(how != "no handshake after STARTTLS").SupportedSslProtocols(SslProtocols.Tls13),
                services => services.Add(logs));

            using (var client = await server.ConnectAsync())
            {
                switch (how)
                {
                    case "plain text":
                        // a scanner, or a client that is configured for STARTTLS on the port for implicit TLS
                        await client.SendAsync("EHLO scanner.example.com\r\n");
                        break;

                    case "protocol that is not offered":
                        await Assert.ThrowsAnyAsync<Exception>(() => client.UpgradeToTlsAsync(new SslClientAuthenticationOptions { EnabledSslProtocols = SslProtocols.Tls12 }));
                        break;

                    default:
                        await client.ReadReplyAsync();
                        await client.CommandAsync("EHLO client");
                        Assert.StartsWith("220 ", await client.CommandAsync("STARTTLS"));
                        await client.SendAsync("this is not a handshake\r\n");
                        break;
                }

                await server.WaitForEndedSessionsAsync(1);
            }

            // the application is told, as before
            Assert.IsType<AuthenticationException>(Assert.Single(server.Faults));

            // but nobody has to act on it: the log of a server on the internet would consist of these
            Assert.DoesNotContain(logs.Entries, entry => entry.Level >= LogLevel.Warning);
            Assert.NotNull(logs.Find("HandshakeFailed"));
        }

        [Fact]
        public async Task CommandOfTheApplicationThatFailsLikeAHandshake_IsAnError()
        {
            using var logs = new TestLoggerFactory();

            var definition = new SmtpCommandDefinition("XFAIL", SmtpSessionStates.Any, _ => new FailingCommand());

            await using var server = TestServer.Start(services: services => services.Add(logs), options: options => options.Command(definition));

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.SendAsync("XFAIL\r\n");
            await server.WaitForEndedSessionsAsync(1);

            // it is the kind of exception that tells, not where it has been thrown
            Assert.IsType<AuthenticationException>(Assert.Single(server.Faults));
            Assert.Equal("SessionFaulted", Assert.Single(logs.Entries, entry => entry.Level >= LogLevel.Warning).EventId.Name);
        }
    }
}
