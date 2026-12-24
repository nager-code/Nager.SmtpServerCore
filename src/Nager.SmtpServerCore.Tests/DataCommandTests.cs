using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Mail;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Storage;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies how <see cref="DataCommand"/> and <see cref="SmtpSession"/> translate the outcome of
    /// <see cref="IMessageStore.SaveAsync"/> into the SMTP reply the client receives.
    /// </summary>
    public sealed partial class DataCommandTests
    {
        const string Message = "Subject: test\r\n\r\nHello World\r\n";
        const string EndOfData = ".\r\n";

        [Fact]
        public async Task AcceptedMessage_RepliesWith250()
        {
            var smtp = SmtpTestSession.Create(Message + EndOfData, MessageStore.Null);

            var successful = await smtp.ExecuteDataCommandAsync();

            Assert.True(successful);
            Assert.EndsWith("250 Ok\r\n", smtp.ServerOutput);
        }

        [Fact]
        public async Task RejectedMessage_PropagatesTheResponseExceptionToTheSession()
        {
            // DataCommand must not swallow the exception: SmtpSession writes the reply,
            // otherwise the client never gets an answer to its message content.
            var rejection = Reject(SmtpReplyCode.MailboxUnavailable, "rejected by policy");
            var smtp = SmtpTestSession.Create(Message + EndOfData, MessageStoreThatThrows(rejection));

            var exception = await Record.ExceptionAsync(smtp.ExecuteDataCommandAsync);

            Assert.Same(rejection, exception);
        }

        [Fact]
        public async Task UnexpectedStoreFailure_RepliesWith554()
        {
            var storeFailure = new InvalidOperationException("storage is down");
            var smtp = SmtpTestSession.Create(Message + EndOfData, MessageStoreThatThrows(storeFailure));

            var successful = await smtp.ExecuteDataCommandAsync();

            Assert.False(successful);
            Assert.Contains("\r\n554 ", smtp.ServerOutput);
        }

        [Fact]
        public async Task OversizedMessage_InStrictMode_ClosesTheSessionWithAReply()
        {
            var oversizedMessage = "Subject: test\r\n\r\n" + new string('A', 500) + "\r\n";
            var smtp = SmtpTestSession.Create(
                oversizedMessage + EndOfData,
                MessageStore.Null,
                options => options.MaxMessageSize(50, MaxMessageSizeHandling.Strict));

            var exception = await Record.ExceptionAsync(smtp.ExecuteDataCommandAsync);

            var responseException = Assert.IsType<SmtpResponseException>(exception);
            Assert.Same(SmtpResponse.MaxMessageSizeExceeded, responseException.Response);
            Assert.True(responseException.IsQuitRequested, "strict mode must close the session");
        }

        [Fact]
        public async Task RejectedMessage_EndToEnd_ClientReceives550BeforeTheSessionCloses()
        {
            var rejection = Reject(SmtpReplyCode.MailboxUnavailable, "rejected by policy");
            var dialogue = string.Concat(
                "EHLO client.example.com\r\n",
                "MAIL FROM:<sender@example.com>\r\n",
                "RCPT TO:<recipient@example.com>\r\n",
                "DATA\r\n",
                Message, EndOfData,
                "QUIT\r\n");
            var smtp = SmtpTestSession.Create(dialogue, MessageStoreThatThrows(rejection));

            await smtp.RunSessionAsync();

            var output = smtp.ServerOutput;
            var rejectedAt = output.IndexOf("550 rejected by policy", StringComparison.Ordinal);
            var closedAt = output.IndexOf("221 ", StringComparison.Ordinal);

            Assert.True(rejectedAt >= 0, $"550 reply of the message store is missing in the server output:\r\n{output}");
            Assert.True(closedAt > rejectedAt, "the 550 reply must be sent before the 221 for QUIT");
        }

        [Fact]
        public async Task UnexpectedStoreFailure_IsReportedToTheApplication()
        {
            var storeFailure = new InvalidOperationException("storage is down");
            var smtp = SmtpTestSession.Create(Message + EndOfData, MessageStoreThatThrows(storeFailure));
            var reported = new List<SmtpResponseException>();
            smtp.Context.ResponseException += (_, args) => reported.Add(args.Exception);

            await smtp.ExecuteDataCommandAsync();

            // the reply does not say why the message was not stored, without the event nobody would notice
            var exception = Assert.Single(reported);
            Assert.Same(storeFailure, exception.InnerException);
            Assert.Equal(SmtpReplyCode.TransactionFailed, exception.Response.ReplyCode);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task FailedMessage_EndsTheTransaction(bool rejectedByTheStore)
        {
            Exception failure = rejectedByTheStore
                ? Reject(SmtpReplyCode.MailboxUnavailable, "rejected by policy")
                : new InvalidOperationException("storage is down");
            var dialogue = string.Concat(
                "EHLO client.example.com\r\n",
                "MAIL FROM:<sender@example.com>\r\n",
                "RCPT TO:<recipient@example.com>\r\n",
                "DATA\r\n",
                Message, EndOfData,
                "MAIL FROM:<next@example.com>\r\n",
                "QUIT\r\n");
            var smtp = SmtpTestSession.Create(dialogue, MessageStoreThatThrows(failure));

            await smtp.RunSessionAsync();

            // greeting, EHLO (4 lines), MAIL, RCPT, DATA, message, MAIL, QUIT
            var replies = smtp.ServerOutput.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Where(line => line.StartsWith("250-") == false).ToArray();

            Assert.StartsWith("5", replies[5]);
            Assert.True(replies[6] == "250 Ok", $"the next message could not be started: {replies[6]}");
        }

        [Fact]
        public async Task EmptyMessage_IsTerminatedByASingleDot()
        {
            var messageStore = new CapturingMessageStore();
            var smtp = SmtpTestSession.Create(EndOfData + "NOOP\r\n", messageStore);

            var successful = await smtp.ExecuteDataCommandAsync();

            Assert.True(successful);
            Assert.Equal(string.Empty, Assert.Single(messageStore.Messages));
            Assert.EndsWith("250 Ok\r\n", smtp.ServerOutput);
        }

        [Fact]
        public async Task EmptyMessage_DoesNotConsumeTheCommandsThatFollow()
        {
            var messageStore = new CapturingMessageStore();
            var dialogue = string.Concat(
                "EHLO client.example.com\r\n",
                "MAIL FROM:<sender@example.com>\r\n",
                "RCPT TO:<recipient@example.com>\r\n",
                "DATA\r\n",
                EndOfData,
                "MAIL FROM:<sender@example.com>\r\n",
                "RCPT TO:<recipient@example.com>\r\n",
                "DATA\r\n",
                Message, EndOfData,
                "QUIT\r\n");
            var smtp = SmtpTestSession.Create(dialogue, messageStore);

            await smtp.RunSessionAsync();

            Assert.Equal(new[] { string.Empty, Message.TrimEnd('\r', '\n') }, messageStore.Messages);
            Assert.EndsWith("221 bye\r\n", smtp.ServerOutput);
        }

        [Fact]
        public async Task DotStuffing_IsRemovedFromEveryLineIncludingTheFirst()
        {
            var messageStore = new CapturingMessageStore();
            var smtp = SmtpTestSession.Create("..first\r\n..second\r\nthird\r\n" + EndOfData, messageStore);

            await smtp.ExecuteDataCommandAsync();

            Assert.Equal(".first\r\n.second\r\nthird", Assert.Single(messageStore.Messages));
        }

        [Fact]
        public async Task ConnectionClosedBeforeTheEndOfTheMessage_IsNotAStoreFailure()
        {
            var messageStore = new CapturingMessageStore();
            var smtp = SmtpTestSession.Create("Subject: test\r\n\r\nthe connection is closed in the middle of the mess", messageStore);
            var reported = new List<SmtpResponseException>();
            smtp.Context.ResponseException += (_, args) => reported.Add(args.Exception);

            var successful = await smtp.ExecuteDataCommandAsync();

            Assert.False(successful);
            Assert.Empty(messageStore.Messages);
            Assert.Empty(reported);
            Assert.DoesNotContain("554", smtp.ServerOutput);
        }

        [Fact]
        public async Task StoreThatReturnsNoResponse_RepliesWith554()
        {
            var smtp = SmtpTestSession.Create(Message + EndOfData, new NullResponseMessageStore());
            var reported = new List<SmtpResponseException>();
            smtp.Context.ResponseException += (_, args) => reported.Add(args.Exception);

            var successful = await smtp.ExecuteDataCommandAsync();

            // the client must get a reply, otherwise it waits until it runs into a timeout
            Assert.False(successful);
            Assert.Contains("\r\n554 ", smtp.ServerOutput);
            Assert.IsType<InvalidOperationException>(Assert.Single(reported).InnerException);
        }

        // ----- test infrastructure -----

        static SmtpResponseException Reject(SmtpReplyCode code, string message)
            => new SmtpResponseException(new SmtpResponse(code, message));

        static IMessageStore MessageStoreThatThrows(Exception exception)
            => new ThrowingMessageStore(exception);

        /// <summary>
        /// A single SMTP session with a scripted client: the client input is fixed up front,
        /// everything the server writes back can be read from <see cref="ServerOutput"/>.
        /// </summary>
        sealed class SmtpTestSession
        {
            readonly SmtpSessionContext _context;
            readonly MockClientStream _client;

            SmtpTestSession(SmtpSessionContext context, MockClientStream client)
            {
                _context = context;
                _client = client;
            }

            public static SmtpTestSession Create(
                string clientInput,
                IMessageStore messageStore,
                Action<SmtpServerOptionsBuilder>? configure = null)
            {
                var client = new MockClientStream(clientInput);

                var serviceProvider = new TestServices();
                serviceProvider.Add(messageStore);

                var options = new SmtpServerOptionsBuilder().ServerName("localhost");
                configure?.Invoke(options);

                var context = new SmtpSessionContext(serviceProvider, options.Build(), new EndpointDefinitionBuilder().Build())
                {
                    Pipe = new SecurableDuplexPipe(client, () => { })
                };

                // DataCommand expects an open transaction, as if MAIL FROM and RCPT TO were already accepted.
                context.Transaction.Reset();
                context.Transaction.From = new Mailbox("sender@example.com");
                context.Transaction.To.Add(new Mailbox("recipient@example.com"));

                return new SmtpTestSession(context, client);
            }

            public string ServerOutput => _client.ServerOutput;

            public ISessionContext Context => _context;

            public Task<bool> ExecuteDataCommandAsync()
                => new DataCommand().ExecuteAsync(_context.CommandContext, CancellationToken.None);

            public Task RunSessionAsync()
                => new SmtpSession(_context).RunAsync(CancellationToken.None);
        }
    }
}
