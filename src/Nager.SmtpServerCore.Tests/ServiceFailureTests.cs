using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.Storage;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using System;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies what happens when a service of the application throws an unexpected exception:
    /// the client gets a reply that tells it to try again later, the session continues
    /// and the application is told about the exception.
    /// </summary>
    public sealed class ServiceFailureTests
    {
        static readonly Exception Failure = new TimeoutException("the database is not available");

        static void AssertReported(TestServer server, int replyCode)
        {
            var exception = Assert.Single(server.ResponseExceptions);

            Assert.Same(Failure, exception.InnerException);
            Assert.Equal(replyCode, (int)exception.Response.ReplyCode);
            Assert.True(server.Faults.IsEmpty, server.DescribeFaults());
        }

        [Fact]
        public async Task FailingUserAuthenticator_IsATemporaryFailure()
        {
            await using var server = TestServer.Start(
                endpoint => endpoint.AllowUnsecureAuthentication(),
                services => services.Add((IUserAuthenticator)new ThrowingUserAuthenticator(Failure)),
                options => options.MaxAuthenticationAttempts(1));
            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");
            var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes("\0user\0password"));

            var reply = await client.CommandAsync($"AUTH PLAIN {credentials}");

            // the connection was closed without a reply
            Assert.True(reply != null, $"the connection was closed without a reply, {server.DescribeFaults()}");
            Assert.StartsWith("454 ", reply);

            // it does not count as a failed attempt of the client, the session continues
            Assert.StartsWith("454 ", await client.CommandAsync($"AUTH PLAIN {credentials}"));
            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));
            Assert.Equal(2, server.ResponseExceptions.Count);
            Assert.All(server.ResponseExceptions, exception => Assert.Same(Failure, exception.InnerException));
        }

        [Fact]
        public async Task FailingMailboxFilter_ForTheSender_IsATemporaryFailure()
        {
            await using var server = TestServer.Start(services: services => services.Add((IMailboxFilter)new ThrowingMailboxFilter(Failure)));
            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            var reply = await client.CommandAsync("MAIL FROM:<from@example.com>");

            Assert.True(reply != null, $"the connection was closed without a reply, {server.DescribeFaults()}");
            Assert.StartsWith("451 ", reply);
            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));
            AssertReported(server, 451);
        }

        [Fact]
        public async Task FailingMailboxFilter_ForTheRecipient_IsATemporaryFailure()
        {
            await using var server = TestServer.Start(services: services => services.Add((IMailboxFilter)new ThrowingMailboxFilter(Failure, acceptSender: true)));
            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");
            Assert.Equal("250 Ok", await client.CommandAsync("MAIL FROM:<from@example.com>"));

            var reply = await client.CommandAsync("RCPT TO:<to@example.com>");

            Assert.True(reply != null, $"the connection was closed without a reply, {server.DescribeFaults()}");
            Assert.StartsWith("451 ", reply);
            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));
            AssertReported(server, 451);
        }
    }
}
