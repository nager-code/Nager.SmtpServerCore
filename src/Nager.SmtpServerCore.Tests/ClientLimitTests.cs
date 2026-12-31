using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.Tests.Helpers;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// One address must not be able to take the server from everybody else, and it must not be able to guess passwords by connecting
    /// again and again. The tests connect from 127.0.0.1 and from 127.0.0.2, which are two clients for a server that does not trust the host itself.
    /// </summary>
    public sealed class ClientLimitTests
    {
        const string TooManyConnections = "421 too many connections from your address";
        const string Locked = "421 too many failed authentication attempts from your address";

        static string Plain(string password) => Convert.ToBase64String(Encoding.UTF8.GetBytes($"\0bob\0{password}"));

        /// <summary>
        /// Knows one password and counts how often it is asked.
        /// </summary>
        sealed class Authenticator : IUserAuthenticator
        {
            int _calls;

            public int Calls => Volatile.Read(ref _calls);

            public Task<bool> AuthenticateAsync(ISessionContext context, string user, string password, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _calls);

                return Task.FromResult(password == "right");
            }
        }

        /// <summary>
        /// Knows one password. A login waits here until the test lets it go on.
        /// </summary>
        sealed class HoldingAuthenticator : IUserAuthenticator
        {
            readonly ConcurrentDictionary<string, TaskCompletionSource> _held = new ConcurrentDictionary<string, TaskCompletionSource>();

            public bool IsHolding(string password) => _held.ContainsKey(password);

            public void Release(string password) => _held[password].TrySetResult();

            public async Task<bool> AuthenticateAsync(ISessionContext context, string user, string password, CancellationToken cancellationToken)
            {
                var held = _held.GetOrAdd(password, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

                await held.Task.WaitAsync(cancellationToken);

                return password == "right";
            }
        }

        static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

        static TestServer StartForLogins(IUserAuthenticator authenticator, Action<SmtpServerOptionsBuilder> options, TestTimeProvider? clock = null)
        {
            return TestServer.Start(
                endpoint => endpoint.AllowUnsecureAuthentication(),
                services =>
                {
                    services.Add(authenticator);

                    if (clock != null)
                    {
                        services.Add(clock);
                    }
                },
                // it is the logins that these tests count, not the sessions that the server has not released yet
                builder => options(builder.TrustedNetworks().MaxConcurrentSessionsPerClient(0)));
        }

        static async Task<TestClient> ConnectForLoginAsync(TestServer server)
        {
            var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            return client;
        }

        [Fact]
        public async Task OneAddress_CannotTakeEverySessionOfTheServer()
        {
            // the defaults, for a server that does not trust the host itself: 100 sessions, 10 of them for one address
            await using var server = TestServer.Start(options: options => options.TrustedNetworks());
            var clients = new List<TestClient>();
            var replies = new List<string?>();

            try
            {
                for (var i = 0; i < 100; i++)
                {
                    var client = await server.ConnectAsync();
                    clients.Add(client);
                    replies.Add(await client.ReadReplyAsync());
                }

                Assert.Equal(SmtpServerOptionsBuilder.DefaultMaxConcurrentSessionsPerClient, replies.Count(reply => reply == "220 localhost ESMTP ready"));
                Assert.Equal(90, replies.Count(reply => reply == TooManyConnections));

                // without the limit the hundred connections took every session, and this client waited for a greeting that did not come
                using var other = await server.ConnectAsync(from: TestServer.OtherLocalAddress);
                Assert.Equal("220 localhost ESMTP ready", await other.ReadReplyAsync());
                Assert.StartsWith("250", await other.CommandAsync("EHLO client"));
            }
            finally
            {
                clients.ForEach(client => client.Dispose());
            }
        }

        [Fact]
        public async Task ClientThatIsRefused_IsToldToComeBackLater_AndItsConnectionIsClosed()
        {
            await using var server = TestServer.Start(options: options => options.TrustedNetworks().MaxConcurrentSessionsPerClient(2));
            var created = 0;
            server.Server.SessionCreated += (_, _) => Interlocked.Increment(ref created);

            using var first = await server.ConnectAndReadGreetingAsync();
            using var second = await server.ConnectAndReadGreetingAsync();
            using var third = await server.ConnectAsync();

            Assert.Equal(TooManyConnections, await third.ReadReplyAsync());
            Assert.Null(await third.ReadReplyAsync());

            // it never was a session: the application is not told about it, and the sessions of the client go on
            Assert.StartsWith("250", await first.CommandAsync("EHLO client"));
            Assert.Equal("221 bye", await second.CommandAsync("QUIT"));
            await server.WaitForEndedSessionsAsync(1);
            Assert.Equal(2, Volatile.Read(ref created));
            Assert.True(server.Faults.IsEmpty, server.DescribeFaults());
        }

        [Fact]
        public async Task SessionThatHasEnded_MakesRoomForTheNextOneOfItsClient()
        {
            await using var server = TestServer.Start(options: options => options.TrustedNetworks().MaxConcurrentSessionsPerClient(1));

            for (var i = 0; i < 5; i++)
            {
                using var client = await server.ConnectAndReadGreetingAsync();

                using (var refused = await server.ConnectAsync())
                {
                    Assert.Equal(TooManyConnections, await refused.ReadReplyAsync());
                }

                Assert.Equal("221 bye", await client.CommandAsync("QUIT"));
                await server.WaitForEndedSessionsAsync(i + 1);
                await server.WaitForReleasedSessionsAsync();
            }
        }

        [Fact]
        public async Task SessionThatEndsWithoutAWord_MakesRoomAsWell()
        {
            await using var server = TestServer.Start(options: options => options.TrustedNetworks().MaxConcurrentSessionsPerClient(1));

            for (var i = 0; i < 5; i++)
            {
                // the client just goes away, the way a client does that is not interested in the protocol
                using (var gone = await server.ConnectAsync())
                {
                    Assert.Equal("220 localhost ESMTP ready", await gone.ReadReplyAsync());
                }

                await server.WaitForEndedSessionsAsync(i + 1);
                await server.WaitForReleasedSessionsAsync();
            }

            using var client = await server.ConnectAsync();
            Assert.Equal("220 localhost ESMTP ready", await client.ReadReplyAsync());
        }

        [Fact]
        public async Task ClientThatConnectsTooOften_IsRefusedUntilThePeriodIsOver()
        {
            var clock = new TestTimeProvider();
            await using var server = TestServer.Start(
                services: services => services.Add(clock),
                options: options => options.TrustedNetworks().MaxConnectionsPerClient(3, TimeSpan.FromMinutes(1)));

            async Task<string?> ConnectAsync(System.Net.IPAddress? from = null)
            {
                using var client = await server.ConnectAsync(from: from);

                return await client.ReadReplyAsync();
            }

            for (var i = 0; i < 3; i++)
            {
                Assert.Equal("220 localhost ESMTP ready", await ConnectAsync());
            }

            // none of its sessions is open any more, it is the connections that are counted
            await server.WaitForEndedSessionsAsync(3);
            Assert.Equal(TooManyConnections, await ConnectAsync());
            Assert.Equal("220 localhost ESMTP ready", await ConnectAsync(TestServer.OtherLocalAddress));

            clock.Advance(TimeSpan.FromSeconds(59));
            Assert.Equal(TooManyConnections, await ConnectAsync());

            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal("220 localhost ESMTP ready", await ConnectAsync());
        }

        [Fact]
        public async Task SecureEndpoint_ClosesTheConnectionOfAClientThatIsRefused_WithoutAHandshake()
        {
            using var certificate = TestServer.CreateCertificate();
            await using var server = TestServer.Start(
                endpoint => endpoint.IsSecure(true).Certificate(certificate),
                options: options => options.TrustedNetworks().MaxConcurrentSessionsPerClient(1));

            using var first = await server.ConnectAsync();
            await first.UpgradeToTlsAsync();
            Assert.Equal("220 localhost ESMTP ready", await first.ReadReplyAsync());

            // The handshake is the most expensive part of a session. A client that is refused does not get the server to do it,
            // and what the server would tell it in plain text it could not read.
            using var refused = await server.ConnectAsync();
            Assert.Null(await refused.ReadReplyAsync());

            Assert.StartsWith("250", await first.CommandAsync("EHLO client"));
        }

        [Fact]
        public async Task HostItself_IsNotLimitedByDefault()
        {
            await using var server = TestServer.Start(options: options => options
                .MaxConcurrentSessionsPerClient(1)
                .MaxConnectionsPerClient(1, TimeSpan.FromMinutes(1)));
            var clients = new List<TestClient>();

            try
            {
                for (var i = 0; i < 5; i++)
                {
                    clients.Add(await server.ConnectAsync());
                    Assert.Equal("220 localhost ESMTP ready", await clients[i].ReadReplyAsync());
                }
            }
            finally
            {
                clients.ForEach(client => client.Dispose());
            }
        }

        [Fact]
        public async Task Passwords_CannotBeGuessedByConnectingAgainAndAgain()
        {
            var authenticator = new Authenticator();
            await using var server = StartForLogins(authenticator, options => options.MaxAuthenticationFailuresPerClient(5, TimeSpan.FromMinutes(10)));

            // a session has three attempts, a client that guesses takes them and connects again
            using (var client = await ConnectForLoginAsync(server))
            {
                Assert.Equal("535 authentication failed, 2 attempt(s) remaining.", await client.CommandAsync($"AUTH PLAIN {Plain("guess 1")}"));
                Assert.Equal("535 authentication failed, 1 attempt(s) remaining.", await client.CommandAsync($"AUTH PLAIN {Plain("guess 2")}"));
                Assert.Equal("535 authentication failed, 0 attempt(s) remaining.", await client.CommandAsync($"AUTH PLAIN {Plain("guess 3")}"));
                Assert.Equal("421 too many failed authentication attempts", await client.ReadReplyAsync());
            }

            using (var client = await ConnectForLoginAsync(server))
            {
                Assert.Equal("535 authentication failed, 2 attempt(s) remaining.", await client.CommandAsync($"AUTH PLAIN {Plain("guess 4")}"));

                // the fifth failure of the address: the attempts that the session has left are worth nothing
                Assert.Equal("535 authentication failed, 0 attempt(s) remaining.", await client.CommandAsync($"AUTH PLAIN {Plain("guess 5")}"));
                Assert.Equal("421 too many failed authentication attempts", await client.ReadReplyAsync());
                Assert.Null(await client.ReadReplyAsync());
            }

            for (var i = 0; i < 20; i++)
            {
                using var client = await server.ConnectAsync();

                Assert.Equal(Locked, await client.ReadReplyAsync());
                Assert.Null(await client.ReadReplyAsync());
            }

            // without the limit every one of those connections had three more guesses
            Assert.Equal(5, authenticator.Calls);
        }

        [Fact]
        public async Task LockedAddress_DoesNotGetAnAnswerInTheSessionsThatItHasOpen()
        {
            var authenticator = new Authenticator();
            await using var server = StartForLogins(authenticator, options => options.MaxAuthenticationFailuresPerClient(2, TimeSpan.FromMinutes(10)));

            // the client opened its sessions before it started to guess
            using var guessing = await ConnectForLoginAsync(server);
            using var waiting = await ConnectForLoginAsync(server);

            await guessing.CommandAsync($"AUTH PLAIN {Plain("guess 1")}");
            Assert.Equal("535 authentication failed, 0 attempt(s) remaining.", await guessing.CommandAsync($"AUTH PLAIN {Plain("guess 2")}"));

            // The password is the right one. Looking at it would tell the client so, and a client that keeps sessions open
            // could go on guessing in them while its address is locked.
            Assert.Equal("421 too many failed authentication attempts", await waiting.CommandAsync($"AUTH PLAIN {Plain("right")}"));
            Assert.Null(await waiting.ReadReplyAsync());
            Assert.Equal(2, authenticator.Calls);
        }

        [Fact]
        public async Task LockedAddress_IsNotAskedForItsCredentials()
        {
            var authenticator = new Authenticator();
            await using var server = StartForLogins(authenticator, options => options.MaxAuthenticationFailuresPerClient(1, TimeSpan.FromMinutes(10)));

            using var guessing = await ConnectForLoginAsync(server);
            using var waiting = await ConnectForLoginAsync(server);

            Assert.Equal("535 authentication failed, 0 attempt(s) remaining.", await guessing.CommandAsync($"AUTH PLAIN {Plain("guess")}"));

            // not 334: the server does not start an exchange that it will not finish
            Assert.Equal("421 too many failed authentication attempts", await waiting.CommandAsync("AUTH LOGIN"));
            Assert.Null(await waiting.ReadReplyAsync());
        }

        [Fact]
        public async Task LoginThatWasStartedBeforeTheLock_IsNotCheckedAfterIt()
        {
            var authenticator = new Authenticator();
            await using var server = StartForLogins(authenticator, options => options.MaxAuthenticationFailuresPerClient(2, TimeSpan.FromMinutes(10)));

            // The client starts a login and stops where the server waits for the password. Whether its address is locked has
            // been looked at for this login by then.
            using var parked = await ConnectForLoginAsync(server);
            Assert.StartsWith("334 ", await parked.CommandAsync("AUTH LOGIN"));
            Assert.StartsWith("334 ", await parked.CommandAsync(Base64("bob")));

            using (var guessing = await ConnectForLoginAsync(server))
            {
                await guessing.CommandAsync($"AUTH PLAIN {Plain("guess 1")}");
                Assert.Equal("535 authentication failed, 0 attempt(s) remaining.", await guessing.CommandAsync($"AUTH PLAIN {Plain("guess 2")}"));
            }

            // Every session that is parked like this was one more guess with an answer, on top of those that the lock allows,
            // and a right one authenticated a client whose address is locked.
            Assert.Equal("421 too many failed authentication attempts", await parked.CommandAsync(Base64("right")));
            Assert.Null(await parked.ReadReplyAsync());
            Assert.Equal(2, authenticator.Calls);
        }

        [Fact]
        public async Task LoginThatIsBeingCheckedWhenItsAddressIsLocked_IsNotAnswered()
        {
            var authenticator = new HoldingAuthenticator();
            await using var server = StartForLogins(authenticator, options => options.MaxAuthenticationFailuresPerClient(1, TimeSpan.FromMinutes(10)));

            // a client that guesses in all its sessions at the same time: every guess is with the authenticator before one has failed
            using var right = await ConnectForLoginAsync(server);
            using var wrong = await ConnectForLoginAsync(server);
            await right.SendAsync($"AUTH PLAIN {Plain("right")}\r\n");
            await wrong.SendAsync($"AUTH PLAIN {Plain("guess")}\r\n");
            Assert.True(await TestServer.WaitUntilAsync(() => authenticator.IsHolding("right") && authenticator.IsHolding("guess")), "the logins did not reach the authenticator");

            authenticator.Release("guess");
            Assert.Equal("535 authentication failed, 0 attempt(s) remaining.", await wrong.ReadReplyAsync());
            Assert.Equal("421 too many failed authentication attempts", await wrong.ReadReplyAsync());

            // the address is locked now: the answer would tell the client that this guess was the right one
            authenticator.Release("right");
            Assert.Equal("421 too many failed authentication attempts", await right.ReadReplyAsync());
            Assert.Null(await right.ReadReplyAsync());
        }

        [Fact]
        public async Task LoginsThatFailAtTheSameTime_AreAnsweredUpToTheOneThatLocksTheAddress()
        {
            var authenticator = new HoldingAuthenticator();
            await using var server = StartForLogins(authenticator, options => options.MaxAuthenticationFailuresPerClient(1, TimeSpan.FromMinutes(10)));

            using var first = await ConnectForLoginAsync(server);
            using var second = await ConnectForLoginAsync(server);
            await first.SendAsync($"AUTH PLAIN {Plain("guess 1")}\r\n");
            await second.SendAsync($"AUTH PLAIN {Plain("guess 2")}\r\n");
            Assert.True(await TestServer.WaitUntilAsync(() => authenticator.IsHolding("guess 1") && authenticator.IsHolding("guess 2")), "the logins did not reach the authenticator");

            authenticator.Release("guess 1");
            authenticator.Release("guess 2");

            // one login may fail before the address is locked, and one is told that it failed
            var replies = new[] { await first.ReadReplyAsync(), await second.ReadReplyAsync() };

            Assert.Single(replies, reply => reply == "535 authentication failed, 0 attempt(s) remaining.");
            Assert.Single(replies, reply => reply == "421 too many failed authentication attempts");
        }

        [Fact]
        public async Task LockedAddress_IsServedAgainWhenThePeriodIsOver()
        {
            var clock = new TestTimeProvider();
            var authenticator = new Authenticator();
            await using var server = StartForLogins(authenticator, options => options.MaxAuthenticationFailuresPerClient(1, TimeSpan.FromMinutes(10)), clock);

            using (var client = await ConnectForLoginAsync(server))
            {
                Assert.Equal("535 authentication failed, 0 attempt(s) remaining.", await client.CommandAsync($"AUTH PLAIN {Plain("guess")}"));
            }

            clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));

            using (var client = await server.ConnectAsync())
            {
                Assert.Equal(Locked, await client.ReadReplyAsync());
            }

            clock.Advance(TimeSpan.FromSeconds(1));

            using (var client = await ConnectForLoginAsync(server))
            {
                Assert.StartsWith("235 ", await client.CommandAsync($"AUTH PLAIN {Plain("right")}"));
            }
        }

        [Fact]
        public async Task LoginThatSucceeds_DoesNotGiveTheClientItsFailedAttemptsBack()
        {
            var authenticator = new Authenticator();
            await using var server = StartForLogins(authenticator, options => options
                .MaxAuthenticationAttempts(10)
                .MaxAuthenticationFailuresPerClient(4, TimeSpan.FromMinutes(10)));

            // Whoever has one account of their own would otherwise log in with it after every few guesses for the accounts of the others.
            for (var round = 0; round < 3; round++)
            {
                using var client = await ConnectForLoginAsync(server);

                Assert.StartsWith("535 ", await client.CommandAsync($"AUTH PLAIN {Plain($"guess {round}")}"));
                Assert.StartsWith("235 ", await client.CommandAsync($"AUTH PLAIN {Plain("right")}"));
            }

            using (var client = await ConnectForLoginAsync(server))
            {
                Assert.Equal("535 authentication failed, 0 attempt(s) remaining.", await client.CommandAsync($"AUTH PLAIN {Plain("guess 3")}"));
                Assert.Equal("421 too many failed authentication attempts", await client.ReadReplyAsync());
            }

            using var locked = await server.ConnectAsync();
            Assert.Equal(Locked, await locked.ReadReplyAsync());
        }

        [Fact]
        public async Task AddressThatGuesses_DoesNotLockAnotherAddress()
        {
            var authenticator = new Authenticator();
            await using var server = StartForLogins(authenticator, options => options.MaxAuthenticationFailuresPerClient(1, TimeSpan.FromMinutes(10)));

            using (var client = await ConnectForLoginAsync(server))
            {
                await client.CommandAsync($"AUTH PLAIN {Plain("guess")}");
            }

            using var other = await server.ConnectAndReadGreetingAsync(TestServer.OtherLocalAddress);
            await other.CommandAsync("EHLO client");

            Assert.StartsWith("235 ", await other.CommandAsync($"AUTH PLAIN {Plain("right")}"));
        }

        [Fact]
        public async Task AuthenticationDataThatIsNotValid_IsNotAFailedLogin()
        {
            var authenticator = new Authenticator();
            await using var server = StartForLogins(authenticator, options => options.MaxAuthenticationFailuresPerClient(2, TimeSpan.FromMinutes(10)));
            using var client = await ConnectForLoginAsync(server);

            // nobody has been asked for a password: this is a client that does not know the protocol, not one that guesses
            for (var i = 0; i < 4; i++)
            {
                Assert.StartsWith("501 ", await client.CommandAsync("AUTH PLAIN !!!"));
                await client.CommandAsync("NOOP");
            }

            Assert.StartsWith("235 ", await client.CommandAsync($"AUTH PLAIN {Plain("right")}"));
            Assert.Equal(1, authenticator.Calls);
        }
    }
}
