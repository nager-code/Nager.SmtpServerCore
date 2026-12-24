using Nager.SmtpServerCore.Mail;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Storage;
using Nager.SmtpServerCore.Tests.Helpers;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies that a mailbox filter can reject a sender or a recipient with a reply of its own, without throwing an exception.
    /// </summary>
    public sealed class MailboxFilterResultTests
    {
        sealed class Filter : IMailboxFilter
        {
            public Func<IMailbox, long, MailboxFilterResult?> Sender { get; init; } = (_, _) => MailboxFilterResult.Accepted;

            public Func<IMailbox, MailboxFilterResult?> Recipient { get; init; } = _ => MailboxFilterResult.Accepted;

            public Task<MailboxFilterResult> CanAcceptFromAsync(ISessionContext context, IMailbox from, long size, CancellationToken cancellationToken)
                => Task.FromResult(Sender(from, size)!);

            public Task<MailboxFilterResult> CanDeliverToAsync(ISessionContext context, IMailbox to, IMailbox from, CancellationToken cancellationToken)
                => Task.FromResult(Recipient(to)!);
        }

        sealed class YesOrNoFilter : MailboxFilter
        {
            // a filter that only says yes or no returns true or false as before
            public override async Task<MailboxFilterResult> CanAcceptFromAsync(ISessionContext context, IMailbox from, long size, CancellationToken cancellationToken)
            {
                await Task.Yield();

                return from.Host == "example.com";
            }
        }

        [Fact]
        public async Task Recipient_IsRejectedWithTheReplyOfTheFilter()
        {
            var greylisted = new SmtpResponse(SmtpReplyCode.Unavailable, "greylisted, try again in 5 minutes");
            var filter = new Filter
            {
                Recipient = to => to.User switch
                {
                    "new" => MailboxFilterResult.Reject(greylisted),
                    "full" => MailboxFilterResult.Reject(new SmtpResponse(SmtpReplyCode.SizeLimitExceeded, "mailbox full")),
                    "unknown" => MailboxFilterResult.Rejected,
                    _ => MailboxFilterResult.Accepted,
                },
            };

            await using var server = TestServer.Start(services: services => services.Add(filter));

            using var client = await server.ConnectAndReadGreetingAsync();
            Assert.StartsWith("250 ", await client.CommandAsync("HELO client"));
            Assert.StartsWith("250 ", await client.CommandAsync("MAIL FROM:<from@example.com>"));

            // the filter could only say no, which is 550, or throw an exception to send another reply
            Assert.Equal("450 greylisted, try again in 5 minutes", await client.CommandAsync("RCPT TO:<new@example.com>"));
            Assert.Equal("552 mailbox full", await client.CommandAsync("RCPT TO:<full@example.com>"));
            Assert.StartsWith("550 ", await client.CommandAsync("RCPT TO:<unknown@example.com>"));
            Assert.Equal("250 Ok", await client.CommandAsync("RCPT TO:<known@example.com>"));

            // a rejection is an answer and not an error of the client
            Assert.Empty(server.ResponseExceptions);
        }

        [Fact]
        public async Task Sender_IsRejectedWithTheReplyOfTheFilter()
        {
            var filter = new Filter
            {
                Sender = (from, _) => from.Host == "spam.example" ? MailboxFilterResult.Reject(new SmtpResponse(SmtpReplyCode.TransactionFailed, "sender is blocked")) : MailboxFilterResult.Accepted,
            };

            await using var server = TestServer.Start(services: services => services.Add(filter));

            using var client = await server.ConnectAndReadGreetingAsync();
            Assert.StartsWith("250 ", await client.CommandAsync("HELO client"));

            Assert.Equal("554 sender is blocked", await client.CommandAsync("MAIL FROM:<from@spam.example>"));
            Assert.Equal("250 Ok", await client.CommandAsync("MAIL FROM:<from@example.com>"));
            Assert.Empty(server.ResponseExceptions);
        }

        [Fact]
        public async Task Rejections_DoNotUseUpTheRetriesOfTheSession()
        {
            var filter = new Filter { Recipient = _ => MailboxFilterResult.Rejected };

            await using var server = TestServer.Start(services: services => services.Add(filter), options: options => options.MaxRetryCount(2));

            using var client = await server.ConnectAndReadGreetingAsync();
            Assert.StartsWith("250 ", await client.CommandAsync("HELO client"));
            Assert.StartsWith("250 ", await client.CommandAsync("MAIL FROM:<from@example.com>"));

            for (var i = 0; i < 5; i++)
            {
                Assert.StartsWith("550 ", await client.CommandAsync($"RCPT TO:<unknown{i}@example.com>"));
            }

            Assert.StartsWith("250 ", await client.CommandAsync("NOOP"));
        }

        [Fact]
        public async Task FilterThatSaysYesOrNo_ReturnsTrueOrFalse()
        {
            await using var server = TestServer.Start(services: services => services.Add(new YesOrNoFilter()));

            using var client = await server.ConnectAndReadGreetingAsync();
            Assert.StartsWith("250 ", await client.CommandAsync("HELO client"));

            Assert.StartsWith("550 ", await client.CommandAsync("MAIL FROM:<from@other.example>"));
            Assert.Equal("250 Ok", await client.CommandAsync("MAIL FROM:<from@example.com>"));
        }

        [Fact]
        public async Task FilterThatReturnsNoResult_HasFailed()
        {
            var filter = new Filter { Sender = (_, _) => null };

            await using var server = TestServer.Start(services: services => services.Add(filter));

            using var client = await server.ConnectAndReadGreetingAsync();
            Assert.StartsWith("250 ", await client.CommandAsync("HELO client"));

            // nothing has been decided, the sender must not pass
            Assert.StartsWith("451 ", await client.CommandAsync("MAIL FROM:<from@example.com>"));
            Assert.IsType<InvalidOperationException>(Assert.Single(server.ResponseExceptions).InnerException);
        }

        [Fact]
        public async Task Filter_GetsTheWholeSizeThatTheClientAnnounced()
        {
            var sizes = new List<long>();
            var filter = new Filter
            {
                Sender = (_, size) =>
                {
                    sizes.Add(size);

                    return MailboxFilterResult.Accepted;
                },
            };

            await using var server = TestServer.Start(services: services => services.Add(filter), options: options => options.MaxMessageSize(0));

            using var client = await server.ConnectAndReadGreetingAsync();
            Assert.StartsWith("250", await client.CommandAsync("EHLO client"));

            // the size was an int, a message of 5 GB was announced to the filter as 2 GB
            Assert.Equal("250 Ok", await client.CommandAsync("MAIL FROM:<from@example.com> SIZE=5000000000"));
            Assert.Equal(5_000_000_000, Assert.Single(sizes));
        }

        [Theory]
        [InlineData(SmtpReplyCode.Ok)]
        [InlineData(SmtpReplyCode.ServiceReady)]
        [InlineData(SmtpReplyCode.StartMailInput)]
        public void Reject_WithAReplyThatIsNotAFailure_Throws(SmtpReplyCode replyCode)
        {
            // the client would read the reply as "accepted" while the server did not accept the mailbox
            Assert.Throws<ArgumentException>(() => MailboxFilterResult.Reject(new SmtpResponse(replyCode, "ok")));
            Assert.Throws<ArgumentNullException>(() => MailboxFilterResult.Reject(null!));
        }

        [Fact]
        public void Results_SayWhetherTheMailboxIsAccepted()
        {
            Assert.True(MailboxFilterResult.Accepted.IsAccepted);
            Assert.Null(MailboxFilterResult.Accepted.Response);

            Assert.False(MailboxFilterResult.Rejected.IsAccepted);
            Assert.Equal(SmtpReplyCode.MailboxUnavailable, MailboxFilterResult.Rejected.Response!.ReplyCode);

            Assert.Same(MailboxFilterResult.Accepted, MailboxFilterResult.FromBoolean(true));
            Assert.Same(MailboxFilterResult.Rejected, MailboxFilterResult.FromBoolean(false));

            MailboxFilterResult converted = true;
            Assert.Same(MailboxFilterResult.Accepted, converted);
        }
    }
}
