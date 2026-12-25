using Microsoft.Extensions.DependencyInjection;
using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Storage;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies that every timeout of the server runs on the clock of the application. The tests let hours pass without waiting.
    /// </summary>
    public sealed class TimeProviderTests
    {
        static readonly TimeSpan Moment = TimeSpan.FromMilliseconds(200);

        static CancellationToken Cancellation => TestContext.Current.CancellationToken;

        /// <summary>
        /// The server must not send anything, the timeout has not elapsed on its clock.
        /// </summary>
        static async Task AssertNoReplyAsync(TestClient client)
        {
            await Assert.ThrowsAsync<TimeoutException>(() => client.ReadReplyAsync(Moment));
        }

        [Fact]
        public async Task SessionTimeout_ElapsesOnTheClockOfTheApplication()
        {
            var clock = new TestTimeProvider();
            var stopwatch = Stopwatch.StartNew();

            await using var server = TestServer.Start(
                endpoint => endpoint.SessionTimeout(TimeSpan.FromHours(1)),
                services => services.Add(clock),
                options => options.CommandWaitTimeout(Timeout.InfiniteTimeSpan));

            using var client = await server.ConnectAndReadGreetingAsync();
            Assert.StartsWith("250 ", await client.CommandAsync("HELO client"));

            clock.Advance(TimeSpan.FromMinutes(59));

            Assert.StartsWith("250 ", await client.CommandAsync("NOOP"));
            await AssertNoReplyAsync(client);

            clock.Advance(TimeSpan.FromMinutes(1));

            Assert.Equal("421 The session has been cancelled.", await client.ReadReplyAsync());
            Assert.Null(await client.ReadReplyAsync());
            Assert.True(stopwatch.Elapsed < TimeSpan.FromMinutes(1), "the test must not wait for the timeout");
        }

        [Fact]
        public async Task SessionTimeout_DoesNotElapseOnTheClockOfTheSystem()
        {
            var clock = new TestTimeProvider();

            // the timeout is far shorter than the test, but the clock of the application does not move
            await using var server = TestServer.Start(
                endpoint => endpoint.SessionTimeout(TimeSpan.FromMilliseconds(20)),
                services => services.Add(clock),
                options => options.CommandWaitTimeout(TimeSpan.FromMilliseconds(20)));

            using var client = await server.ConnectAndReadGreetingAsync();

            await Task.Delay(Moment, Cancellation);

            Assert.StartsWith("250 ", await client.CommandAsync("HELO client"));
            Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));
        }

        [Fact]
        public async Task CommandWaitTimeout_ElapsesOnTheClockOfTheApplication()
        {
            var clock = new TestTimeProvider();

            await using var server = TestServer.Start(
                endpoint => endpoint.SessionTimeout(Timeout.InfiniteTimeSpan),
                services => services.Add(clock),
                options => options.CommandWaitTimeout(TimeSpan.FromMinutes(5)));

            using var client = await server.ConnectAndReadGreetingAsync();

            // the session and the first command each have their timeout
            await clock.WaitForTimersAsync(2);
            clock.Advance(TimeSpan.FromMinutes(4));

            // every command has the whole time
            Assert.StartsWith("250 ", await client.CommandAsync("HELO client"));
            await clock.WaitForTimersAsync(3);
            clock.Advance(TimeSpan.FromMinutes(4));

            await AssertNoReplyAsync(client);

            clock.Advance(TimeSpan.FromMinutes(1));

            Assert.Equal("421 Timeout while waiting for input.", await client.ReadReplyAsync());
            Assert.Null(await client.ReadReplyAsync());
        }

        [Fact]
        public async Task TimeoutOfAnAuthenticationChallenge_ElapsesOnTheClockOfTheApplication()
        {
            var clock = new TestTimeProvider();

            await using var server = TestServer.Start(
                endpoint => endpoint.SessionTimeout(Timeout.InfiniteTimeSpan).AllowUnsecureAuthentication(),
                services =>
                {
                    services.Add(clock);
                    services.Add(new RecordingUserAuthenticator());
                },
                options => options.CommandWaitTimeout(TimeSpan.FromMinutes(5)));

            using var client = await server.ConnectAndReadGreetingAsync();
            Assert.StartsWith("250", await client.CommandAsync("EHLO client"));

            // the session, the first command and the command behind EHLO each have their timeout
            await clock.WaitForTimersAsync(3);
            Assert.StartsWith("334 ", await client.CommandAsync("AUTH LOGIN"));

            // the server waits for the user name
            await clock.WaitForTimersAsync(4);
            clock.Advance(TimeSpan.FromMinutes(4));

            await AssertNoReplyAsync(client);

            clock.Advance(TimeSpan.FromMinutes(1));

            Assert.Equal("421 Timeout while waiting for input.", await client.ReadReplyAsync());
        }

        [Fact]
        public async Task FailingAccept_IsRetriedOnTheClockOfTheApplication()
        {
            var clock = new TestTimeProvider();
            var listenerFactory = new FailingEndpointListenerFactory();

            using var server = new SmtpServer(
                new SmtpServerOptionsBuilder().ServerName("localhost").Port(0).Build(),
                new SmtpServerServices { MessageStore = MessageStore.Null, EndpointListenerFactory = listenerFactory, TimeProvider = clock });

            await server.StartAsync(Cancellation);

            // the first attempt fails, the next one waits for the clock
            await clock.WaitForTimersAsync(1);
            await Task.Delay(Moment, Cancellation);
            Assert.Equal(1, listenerFactory.AcceptCalls);

            // the delay doubles with every attempt that fails: 10, 20 and 40 milliseconds
            foreach (var (delay, attempts) in new[] { (10, 2), (20, 3), (40, 4) })
            {
                clock.Advance(TimeSpan.FromMilliseconds(delay - 1));
                await Task.Delay(Moment / 4, Cancellation);
                Assert.Equal(attempts - 1, listenerFactory.AcceptCalls);

                clock.Advance(TimeSpan.FromMilliseconds(1));
                await clock.WaitForTimersAsync(attempts);
                Assert.Equal(attempts, listenerFactory.AcceptCalls);
            }

            await server.StopAsync(Cancellation);
        }

        [Fact]
        public async Task Clock_IsTakenFromTheServiceProvider()
        {
            var clock = new TestTimeProvider();
            var options = new SmtpServerOptionsBuilder()
                .ServerName("localhost")
                .CommandWaitTimeout(Timeout.InfiniteTimeSpan)
                .Endpoint(endpoint => endpoint.Endpoint(TestServer.LoopbackEndpoint).SessionTimeout(TimeSpan.FromHours(1)))
                .Build();

            await using var server = TestServer.Start(options, services => services.AddSingleton(MessageStore.Null).AddSingleton<TimeProvider>(clock));

            using var client = await server.ConnectAndReadGreetingAsync();
            Assert.StartsWith("250 ", await client.CommandAsync("HELO client"));

            clock.Advance(TimeSpan.FromHours(1));

            Assert.Equal("421 The session has been cancelled.", await client.ReadReplyAsync());
        }

        [Fact]
        public async Task CommandThatArrivesAtTheMomentOfTheCommandTimeout_DoesNotEndTheSessionWithoutAWord()
        {
            var clock = new TestTimeProvider();
            var connection = new ScriptedConnection();

            connection.Add("EHLO client\r\n");

            // the client sends its command at the moment at which the server stops waiting for it: the data is there, the timer fires
            connection.Add("NOOP\r\n", () => clock.Advance(TimeSpan.FromMinutes(5)));
            connection.Add("NOOP\r\n");
            connection.Add("QUIT\r\n");

            var services = new TestServices();
            services.Add(clock);

            var options = new SmtpServerOptionsBuilder().ServerName("localhost").CommandWaitTimeout(TimeSpan.FromMinutes(5)).Build();

            var context = new SmtpSessionContext(services, options, new EndpointDefinitionBuilder().Build())
            {
                Pipe = new SecurableDuplexPipe(connection, () => { })
            };

            await new SmtpSession(context).RunAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            // The command was in time, so the session goes on. The timeout that came too late for it ended the wait for the command
            // that followed, and the session took that for the end of the connection: about 3 of 1000 sessions with a command
            // at that moment were closed without a reply.
            Assert.Equal(["220 localhost ESMTP ready", "250 Ok", "250 Ok", "221 bye"], connection.Replies.Where(reply => reply.StartsWith("250-", StringComparison.Ordinal) == false && reply.StartsWith("250 ", StringComparison.Ordinal) == false || reply == "250 Ok"));
        }
    }
}
