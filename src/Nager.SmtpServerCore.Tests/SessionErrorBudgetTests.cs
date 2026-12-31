using Nager.SmtpServerCore.Mail;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Storage;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using System;
using System.Buffers;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// A client that goes on although the server refuses what it sends is guessing, e.g. which addresses exist. MaxRetryCount only
    /// counts commands that fail one after the other, and a recipient that is refused was not one of them.
    /// </summary>
    public sealed class SessionErrorBudgetTests
    {
        const string TooManyErrors = "421 too many errors";

        /// <summary>
        /// Knows the mailboxes whose name starts with "known" and counts how often it is asked.
        /// </summary>
        sealed class Directory : MailboxFilter
        {
            int _lookups;

            public int Lookups => Volatile.Read(ref _lookups);

            public override Task<MailboxFilterResult> CanAcceptFromAsync(ISessionContext context, IMailbox from, long size, CancellationToken cancellationToken)
            {
                return Task.FromResult<MailboxFilterResult>(from.User.StartsWith("spammer", StringComparison.Ordinal) == false);
            }

            public override Task<MailboxFilterResult> CanDeliverToAsync(ISessionContext context, IMailbox to, IMailbox from, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _lookups);

                return Task.FromResult<MailboxFilterResult>(to.User.StartsWith("known", StringComparison.Ordinal));
            }
        }

        static async Task<(TestServer Server, TestClient Client, Directory Directory)> ConnectAsync(Action<SmtpServerOptionsBuilder>? options = null)
        {
            var directory = new Directory();
            var server = TestServer.Start(services: services => services.Add(directory), options: options);
            var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            return (server, client, directory);
        }

        [Fact]
        public async Task Recipients_CannotBeTriedWithoutEnd()
        {
            var (server, client, directory) = await ConnectAsync();
            await using var _ = server;
            using var __ = client;
            await client.CommandAsync("MAIL FROM:<from@example.com>");

            for (var i = 0; i < SmtpServerOptionsBuilder.DefaultMaxErrorsPerSession; i++)
            {
                Assert.Equal("550 mailbox unavailable", await client.CommandAsync($"RCPT TO:<user{i}@example.com>"));
            }

            // without the limit the client went on like this for as long as the session lasted, and learned which addresses exist
            Assert.Equal(TooManyErrors, await client.ReadReplyAsync());
            Assert.Null(await client.ReadReplyAsync());
            Assert.Equal(SmtpServerOptionsBuilder.DefaultMaxErrorsPerSession, directory.Lookups);

            // the session ended in an orderly way and the application has been told why
            await server.WaitForEndedSessionsAsync(1);
            Assert.True(server.Faults.IsEmpty, server.DescribeFaults());
            Assert.Contains(server.ResponseExceptions, exception => exception.Response.Message == "too many errors" && exception.IsQuitRequested);
        }

        [Fact]
        public async Task RecipientsThatTheClientSendsAtOnce_AreNotLookedUpBeyondTheLimit()
        {
            var (server, client, directory) = await ConnectAsync(options => options.MaxErrorsPerSession(5));
            await using var _ = server;
            using var __ = client;
            await client.CommandAsync("MAIL FROM:<from@example.com>");

            // a client that guesses does not wait for the replies (PIPELINING)
            var commands = new StringBuilder();
            for (var i = 0; i < 200; i++)
            {
                commands.Append($"RCPT TO:<user{i}@example.com>\r\n");
            }

            await client.SendAsync(commands.ToString());

            for (var i = 0; i < 5; i++)
            {
                Assert.Equal("550 mailbox unavailable", await client.ReadReplyAsync());
            }

            Assert.Equal(TooManyErrors, await client.ReadReplyAsync());
            Assert.Null(await client.ReadReplyAsync());
            Assert.Equal(5, directory.Lookups);
        }

        [Fact]
        public async Task SendersThatAreRefused_Count()
        {
            var (server, client, _) = await ConnectAsync(options => options.MaxErrorsPerSession(3));
            await using var __ = server;
            using var ___ = client;

            for (var i = 0; i < 3; i++)
            {
                Assert.Equal("550 mailbox unavailable", await client.CommandAsync($"MAIL FROM:<spammer{i}@example.com>"));
            }

            Assert.Equal(TooManyErrors, await client.ReadReplyAsync());
        }

        [Fact]
        public async Task RecipientsBeyondTheLimitOfAMessage_AreNotErrorsOfTheClient()
        {
            var store = new MockMessageStore();
            var directory = new Directory();
            await using var server = TestServer.Start(
                services: services =>
                {
                    services.Add(store);
                    services.Add(directory);
                },
                options: options => options.MaxRcptToCount(2).MaxErrorsPerSession(3));
            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");
            await client.CommandAsync("MAIL FROM:<from@example.com>");

            // A client cannot know how many recipients this server takes for one message. It is told to send the others in
            // another message (452), and it must still be able to send this one to those that have been accepted.
            var replies = new string?[10];
            for (var i = 0; i < replies.Length; i++)
            {
                replies[i] = await client.CommandAsync($"RCPT TO:<known{i}@example.com>");
            }

            Assert.Equal(2, replies.Count(reply => reply == "250 Ok"));
            Assert.Equal(8, replies.Count(reply => reply == "452 Too many recipients"));
            Assert.StartsWith("354 ", await client.CommandAsync("DATA"));
            Assert.Equal("250 Ok", await client.CommandAsync("Subject: test\r\n\r\nHello\r\n."));
            Assert.Equal(2, Assert.Single(store.Messages).Transaction.To.Count);
        }

        [Fact]
        public async Task MessageThatIsAccepted_GivesTheClientAllItsErrorsBack()
        {
            var (server, client, _) = await ConnectAsync(options => options.MaxErrorsPerSession(3));
            await using var __ = server;
            using var ___ = client;

            // a list with a few addresses that do not exist any more in every message: this client delivers, it does not guess
            for (var message = 0; message < 5; message++)
            {
                Assert.Equal("250 Ok", await client.CommandAsync("MAIL FROM:<from@example.com>"));
                Assert.Equal("550 mailbox unavailable", await client.CommandAsync("RCPT TO:<gone1@example.com>"));
                Assert.Equal("550 mailbox unavailable", await client.CommandAsync("RCPT TO:<gone2@example.com>"));
                Assert.Equal("250 Ok", await client.CommandAsync("RCPT TO:<known@example.com>"));
                Assert.StartsWith("354 ", await client.CommandAsync("DATA"));
                Assert.Equal("250 Ok", await client.CommandAsync("Subject: test\r\n\r\nHello\r\n."));
            }

            Assert.Equal("221 bye", await client.CommandAsync("QUIT"));
        }

        [Fact]
        public async Task CommandsThatFailBetweenCommandsThatSucceed_Count()
        {
            var (server, client, _) = await ConnectAsync(options => options.MaxErrorsPerSession(4));
            await using var __ = server;
            using var ___ = client;

            // MaxRetryCount starts again with every command that succeeds, it never ended a session like this one
            for (var i = 0; i < 3; i++)
            {
                Assert.StartsWith("502 ", await client.CommandAsync("XUNKNOWN"));
                Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));
            }

            Assert.StartsWith("502 ", await client.CommandAsync("XUNKNOWN"));
            Assert.Equal(TooManyErrors, await client.ReadReplyAsync());
            Assert.Null(await client.ReadReplyAsync());
        }

        [Fact]
        public async Task MessagesThatAreRejected_Count()
        {
            await using var server = TestServer.Start(services: services => services.Add(new RejectingStore()), options: options => options.MaxErrorsPerSession(2));
            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            for (var i = 0; i < 2; i++)
            {
                await client.CommandAsync("MAIL FROM:<from@example.com>");
                await client.CommandAsync("RCPT TO:<to@example.com>");
                Assert.StartsWith("354 ", await client.CommandAsync("DATA"));
                Assert.Equal("550 mailbox unavailable", await client.CommandAsync("Subject: test\r\n\r\nHello\r\n."));
            }

            Assert.Equal(TooManyErrors, await client.ReadReplyAsync());
        }

        [Fact]
        public async Task MessagesThatTheStoreFailsToSave_Count()
        {
            await using var server = TestServer.Start(services: services => services.Add(new ThrowingMessageStore(new InvalidOperationException("The database is not available."))), options: options => options.MaxErrorsPerSession(2));
            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            for (var i = 0; i < 2; i++)
            {
                await client.CommandAsync("MAIL FROM:<from@example.com>");
                await client.CommandAsync("RCPT TO:<to@example.com>");
                Assert.StartsWith("354 ", await client.CommandAsync("DATA"));
                Assert.StartsWith("554 ", await client.CommandAsync("Subject: test\r\n\r\nHello\r\n."));
            }

            // 554 tells the client that its message is rejected for good. When the store does not work, the session is ended (421)
            // before the client has handed over all the messages that it has: it keeps the others and tries again later.
            Assert.Equal(TooManyErrors, await client.ReadReplyAsync());
        }

        sealed class RejectingStore : MessageStore
        {
            public override Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer, CancellationToken cancellationToken)
            {
                return Task.FromResult(SmtpResponse.MailboxUnavailable);
            }
        }

        [Fact]
        public async Task NegativeReplyOfACommandOfTheApplication_Counts()
        {
            // VRFY that answers honestly is the classic way to find out which addresses exist
            var vrfy = new SmtpCommandDefinition("VRFY", SmtpSessionStates.Any, text => new VrfyCommand(text));
            await using var server = TestServer.Start(options: options => options.Command(vrfy).MaxErrorsPerSession(3));
            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            Assert.Equal("250 Ok", await client.CommandAsync("VRFY known"));

            for (var i = 0; i < 3; i++)
            {
                Assert.Equal("550 mailbox unavailable", await client.CommandAsync($"VRFY user{i}"));
            }

            Assert.Equal(TooManyErrors, await client.ReadReplyAsync());
        }

        sealed class VrfyCommand : SmtpCommand
        {
            readonly string _user;

            public VrfyCommand(string user) : base("VRFY")
            {
                _user = user;
            }

            public override async Task<bool> ExecuteAsync(SmtpCommandContext context, CancellationToken cancellationToken)
            {
                await context.WriteReplyAsync(_user == "known" ? SmtpResponse.Ok : SmtpResponse.MailboxUnavailable, cancellationToken);

                return true;
            }
        }

        [Fact]
        public async Task Limit_CanBeTurnedOff()
        {
            var (server, client, directory) = await ConnectAsync(options => options.MaxErrorsPerSession(0));
            await using var _ = server;
            using var __ = client;
            await client.CommandAsync("MAIL FROM:<from@example.com>");

            for (var i = 0; i < 100; i++)
            {
                Assert.Equal("550 mailbox unavailable", await client.CommandAsync($"RCPT TO:<user{i}@example.com>"));
            }

            Assert.Equal("250 Ok", await client.CommandAsync("RCPT TO:<known@example.com>"));
            Assert.Equal(101, directory.Lookups);
        }

        [Fact]
        public void Limit_IsActiveWithoutBeingSet_AndMustNotBeNegative()
        {
            Assert.Equal(20, new SmtpServerOptionsBuilder().Build().MaxErrorsPerSession);
            Assert.Equal(0, new SmtpServerOptionsBuilder().MaxErrorsPerSession(0).Build().MaxErrorsPerSession);
            Assert.Throws<ArgumentOutOfRangeException>(() => new SmtpServerOptionsBuilder().MaxErrorsPerSession(-1));
        }
    }
}
