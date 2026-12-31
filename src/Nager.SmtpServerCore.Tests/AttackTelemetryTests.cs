using Microsoft.Extensions.Logging;
using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Net;
using Nager.SmtpServerCore.Storage;
using Nager.SmtpServerCore.Tests.Helpers;
using System;
using System.Linq;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Whoever runs the server has to see that somebody tries to take it from its clients or guesses passwords and addresses:
    /// in the metrics, and in the log in a form that a tool like fail2ban can act on. The log must not become a target itself.
    /// </summary>
    public sealed class AttackTelemetryTests
    {
        const string RefusedConnections = "smtp.server.refused_connections";
        const string ClientLocks = "smtp.server.client.locks";
        const string SessionsEndedForErrors = "smtp.server.session.too_many_errors";

        static string Plain(string password) => Convert.ToBase64String(Encoding.UTF8.GetBytes($"\0bob\0{password}"));

        sealed class RejectingAuthenticator : IUserAuthenticator
        {
            public Task<bool> AuthenticateAsync(ISessionContext context, string user, string password, CancellationToken cancellationToken) => Task.FromResult(false);
        }

        /// <summary>
        /// Rejects the logins when the test says so. Until then they wait, each in its session.
        /// </summary>
        sealed class GatedAuthenticator : IUserAuthenticator
        {
            readonly TaskCompletionSource _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            int _waiting;

            public int Waiting => Volatile.Read(ref _waiting);

            public void Open() => _gate.TrySetResult();

            public async Task<bool> AuthenticateAsync(ISessionContext context, string user, string password, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _waiting);

                await _gate.Task.WaitAsync(cancellationToken);

                return false;
            }
        }

        /// <summary>
        /// Reports the clients the way an endpoint for both protocols does: a client that connects over IPv4 has an address that is
        /// mapped to IPv6. The default endpoint is such an endpoint, but not every host that the tests run on has IPv6.
        /// </summary>
        sealed class DualModeListenerFactory : EndpointListenerFactory
        {
            public override IEndpointListener CreateListener(EndpointDefinition endpointDefinition) => new Listener(base.CreateListener(endpointDefinition));

            sealed class Listener : IEndpointListener
            {
                readonly IEndpointListener _listener;

                public Listener(IEndpointListener listener)
                {
                    _listener = listener;
                }

                public async Task<ISecurableDuplexPipe> GetPipeAsync(ISessionContext context, CancellationToken cancellationToken)
                {
                    var pipe = await _listener.GetPipeAsync(context, cancellationToken);
                    var client = (IPEndPoint)context.Properties[EndpointListener.RemoteEndPointKey];

                    context.Properties[EndpointListener.RemoteEndPointKey] = new IPEndPoint(client.Address.MapToIPv6(), client.Port);

                    return pipe;
                }

                public void Dispose() => _listener.Dispose();
            }
        }

        static async Task<string?> ConnectAndReadAsync(TestServer server, IPAddress? from = null)
        {
            using var client = await server.ConnectAsync(from: from);

            return await client.ReadReplyAsync();
        }

        [Fact]
        public async Task ConnectionsThatAreRefused_AreCountedWithTheReason()
        {
            using var meters = new TestMeterFactory();
            await using var server = TestServer.Start(
                services: services => services.Add(meters),
                options: options => options.TrustedNetworks().MaxConcurrentSessionsPerClient(1).MaxConnectionsPerClient(3, TimeSpan.FromMinutes(1)));

            using (await server.ConnectAndReadGreetingAsync())
            {
                for (var i = 0; i < 4; i++)
                {
                    Assert.StartsWith("421 ", await ConnectAndReadAsync(server));
                }
            }

            // one session at a time now, the third of them is the last connection that the client may open in this minute
            for (var ended = 1; ended < 3; ended++)
            {
                await server.WaitForEndedSessionsAsync(ended);
                await server.WaitForReleasedSessionsAsync();
                Assert.StartsWith("220 ", await ConnectAndReadAsync(server));
            }

            await server.WaitForEndedSessionsAsync(3);
            await server.WaitForReleasedSessionsAsync();

            Assert.StartsWith("421 ", await ConnectAndReadAsync(server));
            Assert.StartsWith("421 ", await ConnectAndReadAsync(server));

            var refused = meters.Of(RefusedConnections).ToList();

            Assert.Equal(6, refused.Count);
            Assert.All(refused, measurement => Assert.Equal(server.Port, measurement.Tags["server.port"]));
            Assert.Equal(4, refused.Count(measurement => (string?)measurement.Tags["smtp.refusal.reason"] == "concurrency"));
            Assert.Equal(2, refused.Count(measurement => (string?)measurement.Tags["smtp.refusal.reason"] == "rate"));

            // a connection that is refused is not a session
            Assert.Equal(3, meters.Of("smtp.server.session.duration").Count());
        }

        [Fact]
        public async Task ClientThatFloodsTheServer_DoesNotFloodItsLog()
        {
            var clock = new TestTimeProvider();
            var log = new TestLoggerFactory();
            using var meters = new TestMeterFactory();
            await using var server = TestServer.Start(
                services: services =>
                {
                    services.Add(clock);
                    services.Add(log);
                    services.Add(meters);
                },
                options: options => options.TrustedNetworks().MaxConcurrentSessionsPerClient(1));

            using var session = await server.ConnectAndReadGreetingAsync();
            using var other = await server.ConnectAndReadGreetingAsync(TestServer.OtherLocalAddress);

            for (var i = 0; i < 50; i++)
            {
                Assert.StartsWith("421 ", await ConnectAndReadAsync(server));
            }

            Assert.StartsWith("421 ", await ConnectAndReadAsync(server, TestServer.OtherLocalAddress));

            // one entry for each of the two clients, every refusal is in the metrics
            var entries = log.Entries.Where(entry => entry.EventId.Name == "ConnectionRefused").ToList();

            Assert.Equal(2, entries.Count);
            Assert.All(entries, entry => Assert.Equal(LogLevel.Warning, entry.Level));
            Assert.Equal(
                $"A connection from 127.0.0.1 to 127.0.0.1:{server.Port} has been refused: concurrency. The limit applies to 127.0.0.1, 0 more refusal(s) have not been logged since the last entry for it.",
                entries[0].Message);
            Assert.StartsWith("A connection from 127.0.0.2 to ", entries[1].Message);
            Assert.Equal(51, meters.Sum(RefusedConnections));

            // the next entry for the client says how many of its refusals the log did not get
            clock.Advance(ClientLimiter.ReportInterval);
            Assert.StartsWith("421 ", await ConnectAndReadAsync(server));

            entries = log.Entries.Where(entry => entry.EventId.Name == "ConnectionRefused").ToList();

            Assert.Equal(3, entries.Count);
            Assert.StartsWith("A connection from 127.0.0.1 to ", entries[2].Message);
            Assert.Contains(", 49 more refusal(s) have not been logged ", entries[2].Message);
        }

        [Fact]
        public async Task ClientThatIsLocked_IsReportedOnce_WithWhatAnOperatorCanBlock()
        {
            var log = new TestLoggerFactory();
            using var meters = new TestMeterFactory();
            await using var server = TestServer.Start(
                endpoint => endpoint.AllowUnsecureAuthentication(),
                services =>
                {
                    services.Add(new RejectingAuthenticator());
                    services.Add(log);
                    services.Add(meters);
                },
                options => options.TrustedNetworks().MaxAuthenticationFailuresPerClient(2, TimeSpan.FromMinutes(10)));

            using var first = await server.ConnectAndReadGreetingAsync();
            using var second = await server.ConnectAndReadGreetingAsync();
            await first.CommandAsync("EHLO client");
            await second.CommandAsync("EHLO client");

            await first.CommandAsync($"AUTH PLAIN {Plain("guess 1")}");
            Assert.StartsWith("535 ", await first.CommandAsync($"AUTH PLAIN {Plain("guess 2")}"));
            Assert.StartsWith("421 ", await first.ReadReplyAsync());

            // the other session of the client is ended as well, and its connections are refused
            Assert.StartsWith("421 ", await second.CommandAsync($"AUTH PLAIN {Plain("guess 3")}"));
            Assert.StartsWith("421 ", await ConnectAndReadAsync(server));
            Assert.StartsWith("421 ", await ConnectAndReadAsync(server));

            var locked = Assert.Single(log.Entries, entry => entry.EventId.Name == "ClientLocked");

            Assert.Equal(LogLevel.Warning, locked.Level);
            Assert.StartsWith("The client 127.0.0.1 is locked for 600 s, 2 logins from it have failed. The last one came from 127.0.0.1 in session ", locked.Message);
            Assert.Equal(1, meters.Sum(ClientLocks));

            // every failed login has its own entry with the address, as before
            Assert.Equal(2, log.Entries.Count(entry => entry.EventId.Name == "AuthenticationFailed"));

            var refused = meters.Of(RefusedConnections).ToList();

            Assert.Equal(2, refused.Count);
            Assert.All(refused, measurement => Assert.Equal("locked", measurement.Tags["smtp.refusal.reason"]));
            Assert.Contains(" has been refused: locked. ", Assert.Single(log.Entries, entry => entry.EventId.Name == "ConnectionRefused").Message);
        }

        [Fact]
        public async Task LoginsThatFailAtTheSameTime_LockTheAddressOnce()
        {
            var authenticator = new GatedAuthenticator();
            var log = new TestLoggerFactory();
            using var meters = new TestMeterFactory();
            await using var server = TestServer.Start(
                endpoint => endpoint.AllowUnsecureAuthentication(),
                services =>
                {
                    services.Add(authenticator);
                    services.Add(log);
                    services.Add(meters);
                },
                options => options.TrustedNetworks().MaxAuthenticationFailuresPerClient(1, TimeSpan.FromMinutes(10)));

            using var first = await server.ConnectAndReadGreetingAsync();
            using var second = await server.ConnectAndReadGreetingAsync();
            await first.CommandAsync("EHLO client");
            await second.CommandAsync("EHLO client");

            // both logins are with the authenticator before the address is locked for the first of them
            await first.SendAsync($"AUTH PLAIN {Plain("guess 1")}\r\n");
            await second.SendAsync($"AUTH PLAIN {Plain("guess 2")}\r\n");
            Assert.True(await TestServer.WaitUntilAsync(() => authenticator.Waiting == 2), "the logins did not reach the authenticator");
            authenticator.Open();

            // one of them is the login that the address is locked for, the other one is not answered any more
            var replies = new[] { await first.ReadReplyAsync(), await second.ReadReplyAsync() };

            Assert.Single(replies, reply => reply == "535 authentication failed, 0 attempt(s) remaining.");
            Assert.Single(replies, reply => reply == "421 too many failed authentication attempts");
            await server.WaitForEndedSessionsAsync(2);

            // the address is locked once, and that is what is reported
            Assert.Single(log.Entries, entry => entry.EventId.Name == "ClientLocked");
            Assert.Equal(1, meters.Sum(ClientLocks));
        }

        [Fact]
        public async Task IPv4ClientOfAnEndpointForBothProtocols_IsReportedWithItsIPv4Address()
        {
            var log = new TestLoggerFactory();
            await using var server = TestServer.Start(
                endpoint => endpoint.AllowUnsecureAuthentication(),
                services =>
                {
                    services.Add(new DualModeListenerFactory());
                    services.Add(new RejectingAuthenticator());
                    services.Add(log);
                },
                options => options
                    .TrustedNetworks()
                    .MaxErrorsPerSession(1)
                    .MaxConcurrentSessionsPerClient(1)
                    .MaxAuthenticationFailuresPerClient(1, TimeSpan.FromMinutes(10)));

            using (var client = await server.ConnectAndReadGreetingAsync())
            {
                Assert.StartsWith("421 ", await ConnectAndReadAsync(server));
                Assert.StartsWith("502 ", await client.CommandAsync("XUNKNOWN"));
                Assert.Equal("421 too many errors", await client.ReadReplyAsync());
            }

            await server.WaitForEndedSessionsAsync(1);
            await server.WaitForReleasedSessionsAsync();

            using (var client = await server.ConnectAndReadGreetingAsync())
            {
                await client.CommandAsync("EHLO client");
                Assert.StartsWith("535 ", await client.CommandAsync($"AUTH PLAIN {Plain("guess")}"));
            }

            // The server sees ::ffff:127.0.0.1. An operator blocks 127.0.0.1, and that is what the limits count as well.
            var refused = Assert.Single(log.Entries, entry => entry.EventId.Name == "ConnectionRefused");
            var errors = Assert.Single(log.Entries, entry => entry.EventId.Name == "TooManyErrors");
            var locked = Assert.Single(log.Entries, entry => entry.EventId.Name == "ClientLocked");

            Assert.StartsWith("A connection from 127.0.0.1 to ", refused.Message);
            Assert.Contains(" The limit applies to 127.0.0.1, ", refused.Message);
            Assert.Contains(" The client is 127.0.0.1, ", errors.Message);
            Assert.StartsWith("The client 127.0.0.1 is locked ", locked.Message);
            Assert.Contains(" The last one came from 127.0.0.1 in session ", locked.Message);
        }

        [Fact]
        public async Task ClientWhoseSessionsAreEndedAgainAndAgain_DoesNotFloodTheLog()
        {
            var clock = new TestTimeProvider();
            var log = new TestLoggerFactory();
            using var meters = new TestMeterFactory();
            await using var server = TestServer.Start(
                services: services =>
                {
                    services.Add(clock);
                    services.Add(log);
                    services.Add(meters);
                },
                options: options => options.TrustedNetworks().MaxErrorsPerSession(1));

            async Task HaveASessionEndedAsync(IPAddress? from = null)
            {
                using var client = await server.ConnectAndReadGreetingAsync(from);

                Assert.StartsWith("502 ", await client.CommandAsync("XUNKNOWN"));
                Assert.Equal("421 too many errors", await client.ReadReplyAsync());
            }

            // a client has all its errors again with every connection, and it may open sixty of them in a minute
            for (var i = 0; i < 5; i++)
            {
                await HaveASessionEndedAsync();
            }

            await HaveASessionEndedAsync(TestServer.OtherLocalAddress);

            var entries = log.Entries.Where(entry => entry.EventId.Name == "TooManyErrors").ToList();

            Assert.Equal(2, entries.Count);
            Assert.Contains(" The client is 127.0.0.1, 0 more session(s) ", entries[0].Message);
            Assert.Contains(" The client is 127.0.0.2, 0 more session(s) ", entries[1].Message);
            Assert.Equal(6, meters.Sum(SessionsEndedForErrors));

            clock.Advance(ClientLimiter.ReportInterval);
            await HaveASessionEndedAsync();

            entries = log.Entries.Where(entry => entry.EventId.Name == "TooManyErrors").ToList();

            Assert.Equal(3, entries.Count);
            Assert.Contains(" The client is 127.0.0.1, 4 more session(s) ", entries[2].Message);
        }

        [Fact]
        public async Task SessionThatIsEndedForItsErrors_IsReportedWithItsClient()
        {
            var log = new TestLoggerFactory();
            using var meters = new TestMeterFactory();
            await using var server = TestServer.Start(
                services: services =>
                {
                    services.Add(new DelegatingMailboxFilter((Mail.IMailbox from, Mail.IMailbox to) => false));
                    services.Add(log);
                    services.Add(meters);
                },
                options: options => options.MaxErrorsPerSession(3));

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");
            await client.CommandAsync("MAIL FROM:<from@example.com>");

            for (var i = 0; i < 3; i++)
            {
                await client.CommandAsync($"RCPT TO:<user{i}@example.com>");
            }

            Assert.Equal("421 too many errors", await client.ReadReplyAsync());
            await server.WaitForEndedSessionsAsync(1);

            var entry = Assert.Single(log.Entries, entry => entry.EventId.Name == "TooManyErrors");

            Assert.Equal(LogLevel.Warning, entry.Level);
            Assert.EndsWith(
                ": the session is ended, the server has refused 3 of its commands. The client is 127.0.0.1, 0 more session(s) of it that ended like this have not been logged since the last entry.",
                entry.Message);

            var counted = Assert.Single(meters.Of(SessionsEndedForErrors));

            Assert.Equal(1, counted.Value);
            Assert.Equal(server.Port, counted.Tags["server.port"]);

            // the reply that ended the session is counted like every other reply that refuses something
            Assert.Contains(meters.Of("smtp.server.command.errors"), measurement => Equals(measurement.Tags["smtp.response.status_code"], 421));
        }

        /// <summary>
        /// A client that is ended for its errors, refused for its sessions, locked for its logins and refused for the lock.
        /// </summary>
        static async Task AssertTheClientIsToldWhatItIsToldWithoutTelemetryAsync(Action<TestServices> telemetry)
        {
            await using var server = TestServer.Start(
                endpoint => endpoint.AllowUnsecureAuthentication(),
                services =>
                {
                    services.Add(new RejectingAuthenticator());
                    services.Add(new DelegatingMailboxFilter((Mail.IMailbox from, Mail.IMailbox to) => false));
                    telemetry(services);
                },
                options => options
                    .TrustedNetworks()
                    .MaxErrorsPerSession(4)
                    .MaxConcurrentSessionsPerClient(2)
                    .MaxAuthenticationFailuresPerClient(4, TimeSpan.FromMinutes(10)));

            // too many errors
            using (var client = await server.ConnectAndReadGreetingAsync())
            {
                await client.CommandAsync("EHLO client");
                await client.CommandAsync("MAIL FROM:<from@example.com>");

                for (var i = 0; i < 4; i++)
                {
                    Assert.Equal("550 mailbox unavailable", await client.CommandAsync($"RCPT TO:<user{i}@example.com>"));
                }

                Assert.Equal("421 too many errors", await client.ReadReplyAsync());
                Assert.Null(await client.ReadReplyAsync());
            }

            await server.WaitForEndedSessionsAsync(1);
            await server.WaitForReleasedSessionsAsync();

            // too many sessions
            using (await server.ConnectAndReadGreetingAsync())
            using (await server.ConnectAndReadGreetingAsync())
            {
                Assert.Equal("421 too many connections from your address", await ConnectAndReadAsync(server));
            }

            await server.WaitForEndedSessionsAsync(3);
            await server.WaitForReleasedSessionsAsync();

            // too many logins that failed
            using (var client = await server.ConnectAndReadGreetingAsync())
            {
                await client.CommandAsync("EHLO client");

                for (var i = 0; i < 2; i++)
                {
                    Assert.StartsWith("535 ", await client.CommandAsync($"AUTH PLAIN {Plain($"guess {i}")}"));
                }
            }

            await server.WaitForEndedSessionsAsync(4);
            await server.WaitForReleasedSessionsAsync();

            using (var client = await server.ConnectAndReadGreetingAsync())
            {
                await client.CommandAsync("EHLO client");

                Assert.StartsWith("535 ", await client.CommandAsync($"AUTH PLAIN {Plain("guess 2")}"));
                Assert.Equal("535 authentication failed, 0 attempt(s) remaining.", await client.CommandAsync($"AUTH PLAIN {Plain("guess 3")}"));
                Assert.Equal("421 too many failed authentication attempts", await client.ReadReplyAsync());
                Assert.Null(await client.ReadReplyAsync());
            }

            Assert.Equal("421 too many failed authentication attempts from your address", await ConnectAndReadAsync(server));

            // every session ended as one that completed, and the server holds nothing of them
            await server.WaitForEndedSessionsAsync(5);
            await server.WaitForReleasedSessionsAsync();
            Assert.True(server.Faults.IsEmpty, server.DescribeFaults());
        }

        [Theory]
        [InlineData("ConnectionRefused")]
        [InlineData("ClientLocked")]
        [InlineData("TooManyErrors")]
        [InlineData(null)]
        public async Task LogThatFails_ChangesNothingAboutWhatTheClientIsTold(string? failingEvent)
        {
            var log = new FailingLoggerFactory(failingEvent);

            await AssertTheClientIsToldWhatItIsToldWithoutTelemetryAsync(services => services.Add(log));

            // the log has been asked to take the entries
            Assert.Contains("ConnectionRefused", log.Events);
            Assert.Contains("ClientLocked", log.Events);
            Assert.Contains("TooManyErrors", log.Events);
        }

        [Fact]
        public async Task ListenerForMetricsThatFails_ChangesNothingAboutWhatTheClientIsTold()
        {
            using var meters = new FailingMeterFactory();

            await AssertTheClientIsToldWhatItIsToldWithoutTelemetryAsync(services => services.Add(meters));

            // among others: two connections that have been refused and the lock
            Assert.True(meters.Values >= 3, $"{meters.Values} values have been reported");
        }
    }
}
