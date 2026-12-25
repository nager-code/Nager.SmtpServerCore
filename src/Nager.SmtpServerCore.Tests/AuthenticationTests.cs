using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using Nager.SmtpServerCore.Tracing;
using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies the AUTH command from the view of a client: which credentials reach the user authenticator
    /// and that every command gets exactly one reply.
    /// </summary>
    public sealed class AuthenticationTests
    {
        static string Base64(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));

        static string Plain(string user, string password, string actAs = "") => Base64($"{actAs}\0{user}\0{password}");

        static async Task<(TestServer Server, TestClient Client)> ConnectAsync(IUserAuthenticator authenticator, Action<SmtpServerOptionsBuilder>? options = null)
        {
            var server = TestServer.Start(
                endpoint => endpoint.AllowUnsecureAuthentication(),
                services => services.Add(authenticator),
                options);
            var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            return (server, client);
        }

        [Fact]
        public async Task Plain_PassesTheCompletePasswordToTheAuthenticator()
        {
            var authenticator = new RecordingUserAuthenticator();
            var (server, client) = await ConnectAsync(authenticator);
            await using var _ = server;
            using var __ = client;

            var reply = await client.CommandAsync($"AUTH PLAIN {Plain("bob", "first line\nsecond line")}");

            // only the first line of the password reached the authenticator, so a part of the password was enough to log in
            Assert.StartsWith("235 ", reply);
            Assert.Equal(("bob", "first line\nsecond line"), Assert.Single(authenticator.Logins));
        }

        [Theory]
        [InlineData("", "235 ")]
        [InlineData("bob", "235 ")]
        [InlineData("admin", "501 ")]
        public async Task Plain_IsOnlyAcceptedWhenTheUserActsForThemselves(string actAs, string expectedReply)
        {
            var authenticator = new RecordingUserAuthenticator();
            var (server, client) = await ConnectAsync(authenticator);
            await using var _ = server;
            using var __ = client;

            var reply = await client.CommandAsync($"AUTH PLAIN {Plain("bob", "secret", actAs)}");

            Assert.StartsWith(expectedReply, reply);
            Assert.Equal(expectedReply == "235 " ? 1 : 0, authenticator.Logins.Count);
        }

        [Theory]
        [InlineData("foo")]
        [InlineData("\0bob")]
        [InlineData("\0bob\0secret\0more")]
        public async Task Plain_WithMalformedCredentials_GetsExactlyOneReply(string credentials)
        {
            var authenticator = new RecordingUserAuthenticator();
            var (server, client) = await ConnectAsync(authenticator);
            await using var _ = server;
            using var __ = client;

            var reply = await client.CommandAsync($"AUTH PLAIN {Base64(credentials)}");
            var replyToTheNextCommand = await client.CommandAsync("NOOP");

            Assert.StartsWith("501 ", reply);
            Assert.Equal("250 Ok", replyToTheNextCommand);
            Assert.Empty(authenticator.Logins);
        }

        [Theory]
        [InlineData("this is not base64")]
        [InlineData("*")]
        public async Task Login_WithAnInvalidOrCancelledResponse_IsRejected(string response)
        {
            var authenticator = new RecordingUserAuthenticator();
            var (server, client) = await ConnectAsync(authenticator);
            await using var _ = server;
            using var __ = client;
            Assert.StartsWith("334 ", await client.CommandAsync("AUTH LOGIN"));

            var reply = await client.CommandAsync(response);
            var replyToTheNextCommand = await client.CommandAsync("NOOP");

            Assert.StartsWith("501 ", reply);
            Assert.Equal("250 Ok", replyToTheNextCommand);
            Assert.Empty(authenticator.Logins);
        }

        [Fact]
        public async Task Login_PassesUserAndPasswordToTheAuthenticator()
        {
            var authenticator = new RecordingUserAuthenticator();
            var (server, client) = await ConnectAsync(authenticator);
            await using var _ = server;
            using var __ = client;

            Assert.Equal("334 VXNlcm5hbWU6", await client.CommandAsync("AUTH LOGIN"));
            Assert.Equal("334 UGFzc3dvcmQ6", await client.CommandAsync(Base64("bob")));
            Assert.StartsWith("235 ", await client.CommandAsync(Base64("secret")));

            Assert.Equal(("bob", "secret"), Assert.Single(authenticator.Logins));
        }

        [Fact]
        public async Task Login_ThatIsNotContinued_EndsAfterTheCommandWaitTimeout()
        {
            var (server, client) = await ConnectAsync(new RecordingUserAuthenticator(), options => options.CommandWaitTimeout(TimeSpan.FromSeconds(1)));
            await using var _ = server;
            using var __ = client;
            Assert.StartsWith("334 ", await client.CommandAsync("AUTH LOGIN"));

            // the client never sends its user name, the session timeout of 2 minutes was the only limit
            var reply = await client.ReadReplyAsync(TimeSpan.FromSeconds(10));

            Assert.Equal("421 Timeout while waiting for input.", reply);
            Assert.Null(await client.ReadReplyAsync(TimeSpan.FromSeconds(10)));
        }

        [Fact]
        public async Task AfterAMessage_ASecureSessionCanStillAuthenticate()
        {
            using var certificate = TestServer.CreateCertificate();
            await using var server = TestServer.Start(
                endpoint => endpoint.IsSecure(true).Certificate(certificate),
                services => services.Add((IUserAuthenticator)new RecordingUserAuthenticator()));
            using var client = await server.ConnectAsync();
            await client.UpgradeToTlsAsync();
            await client.ReadReplyAsync();
            Assert.Equal("250 Ok", await client.SendMessageAsync());

            // the session was treated like an unsecure one after its first message
            var reply = await client.CommandAsync($"AUTH PLAIN {Plain("bob", "secret")}");

            Assert.StartsWith("235 ", reply);
        }

        [Fact]
        public void Tracing_DoesNotWriteTheCredentials()
        {
            var output = new StringWriter();
            var credentials = Plain("bob", "secret");

            new TracingSmtpCommandVisitor(output).Visit(new AuthCommand(AuthenticationMechanism.Plain, credentials));

            Assert.StartsWith("AUTH", output.ToString());
            Assert.DoesNotContain(credentials, output.ToString());
        }
    }
}
