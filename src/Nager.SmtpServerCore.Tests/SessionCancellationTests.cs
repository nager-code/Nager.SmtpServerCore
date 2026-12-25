using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Storage;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies what the client and the application get to know when a session is cancelled,
    /// and that a service that runs into its own timeout is not taken for a cancelled session.
    /// </summary>
    public sealed class SessionCancellationTests
    {
        const string SessionCancelled = "421 The session has been cancelled.";

        static CancellationToken Cancellation => TestContext.Current.CancellationToken;

        sealed class Outcome
        {
            readonly ConcurrentQueue<string> _events = new ConcurrentQueue<string>();

            public Outcome(SmtpServer server)
            {
                server.SessionCompleted += (_, _) => _events.Enqueue("completed");
                server.SessionCancelled += (_, _) => _events.Enqueue("cancelled");
                server.SessionFaulted += (_, _) => _events.Enqueue("faulted");
            }

            public async Task<string> GetAsync()
            {
                Assert.True(await TestServer.WaitUntilAsync(() => _events.IsEmpty == false), "the end of the session has not been reported");

                return string.Join(", ", _events);
            }
        }

        [Fact]
        public async Task IdleSession_IsToldThatItHasBeenCancelled_WhenItsTimeoutElapses()
        {
            var clock = new TestTimeProvider();

            await using var server = TestServer.Start(
                endpoint => endpoint.SessionTimeout(TimeSpan.FromMinutes(2)),
                services => services.Add(clock),
                options => options.CommandWaitTimeout(Timeout.InfiniteTimeSpan));
            var outcome = new Outcome(server.Server);

            using var client = await server.ConnectAndReadGreetingAsync();
            Assert.StartsWith("250 ", await client.CommandAsync("HELO client"));

            clock.Advance(TimeSpan.FromMinutes(2));

            // the connection was closed without a word, the reply was written with the token that had just been cancelled
            Assert.Equal(SessionCancelled, await client.ReadReplyAsync());
            Assert.Null(await client.ReadReplyAsync());
            Assert.Equal("cancelled", await outcome.GetAsync());
        }

        [Fact]
        public async Task IdleSession_IsToldThatItHasBeenCancelled_WhenTheServerStops()
        {
            await using var server = TestServer.Start();
            var outcome = new Outcome(server.Server);

            using var client = await server.ConnectAndReadGreetingAsync();
            Assert.StartsWith("250 ", await client.CommandAsync("HELO client"));

            var stop = server.Server.StopAsync(new CancellationToken(true));

            Assert.Equal(SessionCancelled, await client.ReadReplyAsync());
            Assert.Null(await client.ReadReplyAsync());

            await stop;
            Assert.Equal("cancelled", await outcome.GetAsync());
        }

        [Fact]
        public async Task SessionThatIsCancelledDuringACommand_IsReportedAsCancelled()
        {
            var saving = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var messageStore = new DelegatingTestMessageStore(async cancellationToken =>
            {
                saving.SetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            });

            await using var server = TestServer.Start(services: services => services.Add((IMessageStore)messageStore));
            var outcome = new Outcome(server.Server);

            using var client = await server.ConnectAndReadGreetingAsync();
            var reply = client.SendMessageAsync();
            await saving.Task.WaitAsync(Cancellation);

            await server.Server.StopAsync(new CancellationToken(true));

            Assert.Equal(SessionCancelled, await reply);

            // the session was reported as completed, a session that was cancelled while it waited for a command as cancelled
            Assert.Equal("cancelled", await outcome.GetAsync());
        }

        [Fact]
        public async Task SessionThatIsCancelledBetweenTwoCommands_DoesNotExecuteTheNextOne()
        {
            var executing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

            await using var server = TestServer.Start();
            var outcome = new Outcome(server.Server);

            // the first command waits in a handler of the application while the server is stopped
            server.Server.SessionCreated += (_, args) => args.Context.CommandExecuting += (_, _) =>
            {
                executing.TrySetResult();
                release.Task.Wait(TimeSpan.FromSeconds(5));
            };

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.SendAsync("NOOP\r\nNOOP\r\n");
            await executing.Task.WaitAsync(Cancellation);

            var stop = server.Server.StopAsync(new CancellationToken(true));
            release.SetResult();

            var replies = new List<string>();
            while (await client.ReadReplyAsync() is { } reply)
            {
                replies.Add(reply);
            }

            await stop;

            Assert.Equal(SessionCancelled, replies[^1]);
            Assert.True(replies.Count <= 2, "the second command has been executed: " + string.Join(" | ", replies));
            Assert.Equal("cancelled", await outcome.GetAsync());
        }

        [Fact]
        public async Task SessionIsClosedWith421_AfterTooManyFailedAuthenticationAttempts()
        {
            var userAuthenticator = new DelegatingUserAuthenticator((user, password) => false);

            await using var server = TestServer.Start(
                endpoint => endpoint.AllowUnsecureAuthentication(),
                services => services.Add((IUserAuthenticator)userAuthenticator),
                options => options.MaxAuthenticationAttempts(2));

            using var client = await server.ConnectAndReadGreetingAsync();
            Assert.StartsWith("250", await client.CommandAsync("EHLO client"));

            var credentials = Convert.ToBase64String(Encoding.ASCII.GetBytes("\0user\0wrong"));

            Assert.StartsWith("535 ", await client.CommandAsync("AUTH PLAIN " + credentials));

            // the client already sends its next command, it must not read the end of the session as "2xx, accepted"
            await client.SendAsync("AUTH PLAIN " + credentials + "\r\nMAIL FROM:<from@example.com>\r\n");

            Assert.StartsWith("535 ", await client.ReadReplyAsync());
            Assert.Equal("421 too many failed authentication attempts", await client.ReadReplyAsync());
            Assert.Null(await client.ReadReplyAsync());
        }

        [Fact]
        public async Task TimeoutOfTheMessageStore_IsAFailureOfTheStore()
        {
            // e.g. an HttpClient that runs into its timeout throws a TaskCanceledException
            var timeout = new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing.");
            var messageStore = new DelegatingTestMessageStore(_ => throw timeout);

            await using var server = TestServer.Start(services: services => services.Add((IMessageStore)messageStore));

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.StartsWith("554 ", await client.SendMessageAsync());

            // the application was not told why the message has not been stored
            Assert.Same(timeout, Assert.Single(server.ResponseExceptions).InnerException);

            Assert.StartsWith("250 ", await client.CommandAsync("NOOP"));
            Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));
        }

        [Theory]
        [InlineData("MAIL FROM:<from@example.com>")]
        [InlineData("RCPT TO:<to@example.com>")]
        public async Task TimeoutOfTheMailboxFilter_IsAFailureOfTheFilter(string failingCommand)
        {
            var timeout = new TaskCanceledException("The directory did not answer in time.");
            var mailboxFilter = new ThrowingMailboxFilter(timeout, acceptSender: failingCommand.StartsWith("RCPT", StringComparison.Ordinal));

            await using var server = TestServer.Start(services: services => services.Add(mailboxFilter));
            var outcome = new Outcome(server.Server);

            using var client = await server.ConnectAndReadGreetingAsync();
            Assert.StartsWith("250 ", await client.CommandAsync("HELO client"));

            if (failingCommand.StartsWith("RCPT", StringComparison.Ordinal))
            {
                Assert.StartsWith("250 ", await client.CommandAsync("MAIL FROM:<from@example.com>"));
            }

            // the client was told "221 The session has been cancelled." and the session went on
            Assert.StartsWith("451 ", await client.CommandAsync(failingCommand));
            Assert.Same(timeout, Assert.Single(server.ResponseExceptions).InnerException);

            Assert.StartsWith("250 ", await client.CommandAsync("NOOP"));
            Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));
            Assert.Equal("completed", await outcome.GetAsync());
        }

        [Fact]
        public async Task TimeoutOfTheUserAuthenticator_IsAFailureOfTheAuthenticator()
        {
            var timeout = new TaskCanceledException("The directory did not answer in time.");
            var userAuthenticator = new DelegatingUserAuthenticator((user, password) => throw timeout);

            await using var server = TestServer.Start(
                endpoint => endpoint.AllowUnsecureAuthentication(),
                services => services.Add((IUserAuthenticator)userAuthenticator));

            using var client = await server.ConnectAndReadGreetingAsync();
            Assert.StartsWith("250", await client.CommandAsync("EHLO client"));

            var reply = await client.CommandAsync("AUTH PLAIN " + Convert.ToBase64String(Encoding.ASCII.GetBytes("\0user\0password")));

            Assert.StartsWith("454 ", reply);
            Assert.Same(timeout, Assert.Single(server.ResponseExceptions).InnerException);

            Assert.StartsWith("250 ", await client.CommandAsync("NOOP"));
            Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));
        }

        [Fact]
        public async Task SessionCancelledBetweenTwoCommands_IsReportedLikeOneThatWaitsForACommand()
        {
            await using var server = TestServer.Start();

            Task? stop = null;

            // the server is stopped after the command has been executed and before the session waits for the next one
            server.Server.SessionCreated += (_, args) => args.Context.CommandExecuted += (_, _) => stop ??= server.Server.StopAsync(new CancellationToken(true));

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));
            Assert.Equal(SessionCancelled, await client.ReadReplyAsync());
            Assert.Null(await client.ReadReplyAsync());

            await stop!.WaitAsync(Cancellation);

            // Whether the cancellation meets a session between two commands or a moment later, while it waits, is a matter of
            // microseconds. The application was only told about the farewell in the second case.
            Assert.Equal(SmtpReplyCode.ServiceUnavailable, Assert.Single(server.ResponseExceptions).Response.ReplyCode);
            Assert.True(server.Faults.IsEmpty, server.DescribeFaults());
        }

        /// <summary>
        /// Writes its reply and leaves the writer of the connection as it is after a flush whose token was cancelled
        /// at the moment at which the flush was done.
        /// </summary>
        sealed class ReplyWithALateCancellationCommand : SmtpCommand
        {
            public ReplyWithALateCancellationCommand() : base("XLATE")
            {
            }

            public override async Task<bool> ExecuteAsync(SmtpCommandContext context, CancellationToken cancellationToken)
            {
                await context.WriteReplyAsync(SmtpResponse.Ok, cancellationToken);

                context.Pipe.Output.CancelPendingFlush();

                return true;
            }
        }

        [Fact]
        public async Task SessionCancelledAtTheMomentItsReplyIsWritten_IsStillToldThatItHasBeenCancelled()
        {
            var definition = new SmtpCommandDefinition("XLATE", SmtpSessionStates.Any, _ => new ReplyWithALateCancellationCommand());

            await using var server = TestServer.Start(options: options => options.Command(definition));

            Task? stop = null;

            server.Server.SessionCreated += (_, args) => args.Context.CommandExecuted += (_, _) => stop ??= server.Server.StopAsync(new CancellationToken(true));

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.Equal("250 Ok", await client.CommandAsync("XLATE"));

            // About one of a thousand sessions whose timeout elapsed right after a reply was closed without a word:
            // the cancellation was too late for the reply and hit the farewell instead.
            Assert.Equal(SessionCancelled, await client.ReadReplyAsync());
            Assert.Null(await client.ReadReplyAsync());

            await stop!.WaitAsync(Cancellation);

            Assert.True(server.Faults.IsEmpty, server.DescribeFaults());
        }
    }
}
