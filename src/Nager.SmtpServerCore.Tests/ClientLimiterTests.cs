using Nager.SmtpServerCore.Net;
using Nager.SmtpServerCore.Tests.Helpers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// The server has to remember its clients beyond their sessions: every limit of a session starts from zero for a client that connects again.
    /// </summary>
    public sealed class ClientLimiterTests
    {
        static readonly IPAddress Client = IPAddress.Parse("203.0.113.7");
        static readonly IPAddress OtherClient = IPAddress.Parse("203.0.113.8");

        readonly TestTimeProvider _clock = new TestTimeProvider();

        /// <summary>
        /// A limiter that applies its limits to every address, also to the host itself.
        /// </summary>
        ClientLimiter Create(Action<SmtpServerOptionsBuilder> configure, int maxTrackedClients = ClientLimiter.DefaultMaxTrackedClients)
        {
            var builder = new SmtpServerOptionsBuilder()
                .MaxConcurrentSessionsPerClient(0)
                .MaxConnectionsPerClient(0, TimeSpan.Zero)
                .MaxAuthenticationFailuresPerClient(0, TimeSpan.Zero)
                .TrustedNetworks();

            configure(builder);

            return new ClientLimiter(builder.Build(), _clock, maxTrackedClients);
        }

        static ClientAdmission Admit(ClientLimiter limiter, IPAddress address)
        {
            Assert.Equal(ClientRefusal.None, limiter.TryAdmit(address, out var admission, out _));

            return Assert.IsType<ClientAdmission>(admission);
        }

        [Fact]
        public void Client_HasAsManySessionsAsOneClientMayHave_AndNotOneMore()
        {
            var limiter = Create(options => options.MaxConcurrentSessionsPerClient(2));

            Admit(limiter, Client);
            Admit(limiter, Client);

            Assert.Equal(ClientRefusal.TooManySessions, limiter.TryAdmit(Client, out var admission, out _));
            Assert.Null(admission);
        }

        [Fact]
        public void Client_DoesNotTakeThePlaceOfAnotherClient()
        {
            var limiter = Create(options => options.MaxConcurrentSessionsPerClient(1));

            Admit(limiter, Client);

            // without a limit per client the first address could keep every other one out
            Admit(limiter, OtherClient);
        }

        [Fact]
        public void SessionThatHasEnded_MakesRoomForTheNextOne()
        {
            var limiter = Create(options => options.MaxConcurrentSessionsPerClient(1));
            var first = Admit(limiter, Client);

            first.Release();

            Admit(limiter, Client);
        }

        [Fact]
        public void SessionThatIsReleasedTwice_GivesOnePlaceBack()
        {
            var limiter = Create(options => options.MaxConcurrentSessionsPerClient(2));
            var first = Admit(limiter, Client);
            Admit(limiter, Client);

            first.Release();
            first.Release();

            Admit(limiter, Client);
            Assert.Equal(ClientRefusal.TooManySessions, limiter.TryAdmit(Client, out _, out _));
        }

        [Fact]
        public void Client_OpensAsManyConnectionsAsOneClientMayOpenInThePeriod_AndNotOneMore()
        {
            var limiter = Create(options => options.MaxConnectionsPerClient(3, TimeSpan.FromMinutes(1)));

            for (var i = 0; i < 3; i++)
            {
                // the sessions end at once, it is the connections that are counted
                Admit(limiter, Client).Release();
                _clock.Advance(TimeSpan.FromSeconds(10));
            }

            Assert.Equal(ClientRefusal.TooManyConnections, limiter.TryAdmit(Client, out _, out _));
            Admit(limiter, OtherClient);
        }

        [Fact]
        public void Client_MayConnectAgain_WhenThePeriodIsOver()
        {
            var limiter = Create(options => options.MaxConnectionsPerClient(2, TimeSpan.FromMinutes(1)));
            Admit(limiter, Client).Release();
            Admit(limiter, Client).Release();

            _clock.Advance(TimeSpan.FromSeconds(59));
            Assert.Equal(ClientRefusal.TooManyConnections, limiter.TryAdmit(Client, out _, out _));

            _clock.Advance(TimeSpan.FromSeconds(1));
            Admit(limiter, Client).Release();
            Admit(limiter, Client).Release();
            Assert.Equal(ClientRefusal.TooManyConnections, limiter.TryAdmit(Client, out _, out _));
        }

        [Fact]
        public void ConnectionThatIsRefused_DoesNotMakeTheClientWaitLonger()
        {
            var limiter = Create(options => options.MaxConnectionsPerClient(1, TimeSpan.FromMinutes(1)));
            Admit(limiter, Client).Release();

            for (var i = 0; i < 100; i++)
            {
                _clock.Advance(TimeSpan.FromMilliseconds(500));
                Assert.Equal(ClientRefusal.TooManyConnections, limiter.TryAdmit(Client, out _, out _));
            }

            // the period started with the connection that was counted, a client that tries again in between does not move it
            _clock.Advance(TimeSpan.FromSeconds(10));
            Admit(limiter, Client);
        }

        [Fact]
        public void LoginsThatFail_LockTheAddress()
        {
            var limiter = Create(options => options.MaxAuthenticationFailuresPerClient(3, TimeSpan.FromMinutes(10)));
            var session = Admit(limiter, Client);

            Assert.False(session.AuthenticationFailed(out var lockedNow));
            Assert.False(lockedNow);
            Assert.False(session.AuthenticationFailed(out _));
            Assert.False(session.IsLocked);

            Assert.True(session.AuthenticationFailed(out lockedNow));
            Assert.True(lockedNow);
            Assert.True(session.IsLocked);

            // the address is locked once, a session that fails afterwards is not the one that it has been locked for
            Assert.True(session.AuthenticationFailed(out lockedNow));
            Assert.False(lockedNow);
        }

        [Fact]
        public void LockedAddress_IsRefusedWhenItConnects_AndAnotherAddressIsNot()
        {
            var limiter = Create(options => options.MaxAuthenticationFailuresPerClient(1, TimeSpan.FromMinutes(10)));
            var session = Admit(limiter, Client);
            session.AuthenticationFailed(out _);
            session.Release();

            Assert.Equal(ClientRefusal.Locked, limiter.TryAdmit(Client, out var admission, out _));
            Assert.Null(admission);
            Admit(limiter, OtherClient);
        }

        [Fact]
        public void Lock_LastsAPeriodFromTheFailureThatCausedIt()
        {
            var limiter = Create(options => options.MaxAuthenticationFailuresPerClient(2, TimeSpan.FromMinutes(10)));
            var session = Admit(limiter, Client);
            session.AuthenticationFailed(out _);

            // the second failure comes at the very end of the period of the first one
            _clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
            Assert.True(session.AuthenticationFailed(out _));

            _clock.Advance(TimeSpan.FromMinutes(10) - TimeSpan.FromSeconds(1));
            Assert.True(session.IsLocked);
            Assert.Equal(ClientRefusal.Locked, limiter.TryAdmit(Client, out _, out _));

            _clock.Advance(TimeSpan.FromSeconds(1));
            Assert.False(session.IsLocked);
            Admit(limiter, Client);
        }

        [Fact]
        public void AddressThatHasBeenLocked_HasAllItsAttemptsAgainAfterwards()
        {
            var limiter = Create(options => options.MaxAuthenticationFailuresPerClient(2, TimeSpan.FromMinutes(10)));
            var session = Admit(limiter, Client);
            session.AuthenticationFailed(out _);
            session.AuthenticationFailed(out _);

            _clock.Advance(TimeSpan.FromMinutes(10));

            Assert.False(session.AuthenticationFailed(out _));
            Assert.True(session.AuthenticationFailed(out var lockedNow));
            Assert.True(lockedNow);
        }

        [Fact]
        public void LoginsThatFailNowAndThen_DoNotLockTheAddress()
        {
            var limiter = Create(options => options.MaxAuthenticationFailuresPerClient(3, TimeSpan.FromMinutes(10)));
            var session = Admit(limiter, Client);

            // a user who mistypes a password twice every ten minutes is not an attacker
            for (var i = 0; i < 20; i++)
            {
                Assert.False(session.AuthenticationFailed(out _));
                Assert.False(session.AuthenticationFailed(out _));

                _clock.Advance(TimeSpan.FromMinutes(10));
            }

            Assert.False(session.IsLocked);
        }

        [Fact]
        public void FailedLogins_AreCountedAcrossTheSessionsOfAnAddress()
        {
            var limiter = Create(options => options.MaxAuthenticationFailuresPerClient(4, TimeSpan.FromMinutes(10)));

            // every session fails once and ends, the way a client guesses that knows the limit of a session
            for (var i = 0; i < 3; i++)
            {
                var session = Admit(limiter, Client);
                Assert.False(session.AuthenticationFailed(out _));
                session.Release();
            }

            var last = Admit(limiter, Client);
            Assert.True(last.AuthenticationFailed(out _));
        }

        [Fact]
        public void ClientsOfOneIPv6Network_AreOneClient()
        {
            var limiter = Create(options => options.MaxConcurrentSessionsPerClient(2));

            // whoever has one address of a /64 network has all of them
            Admit(limiter, IPAddress.Parse("2001:db8:1:2::1"));
            Admit(limiter, IPAddress.Parse("2001:db8:1:2:ffff:ffff:ffff:ffff"));

            Assert.Equal(ClientRefusal.TooManySessions, limiter.TryAdmit(IPAddress.Parse("2001:db8:1:2:aaaa::7"), out _, out _));
            Admit(limiter, IPAddress.Parse("2001:db8:1:3::1"));
            Assert.Equal(2, limiter.TrackedClients);
        }

        [Fact]
        public void IPv4ClientsOfAnEndpointThatListensOnIPv6_AreTheirIPv4Addresses()
        {
            var limiter = Create(options => options.MaxConcurrentSessionsPerClient(1));

            // An endpoint that listens on both reports ::ffff:203.0.113.7. The first 64 bits of those addresses are all the same:
            // taken as IPv6 addresses, every client with IPv4 would share the limits of all the others.
            Admit(limiter, Client.MapToIPv6());
            Admit(limiter, OtherClient.MapToIPv6());

            Assert.Equal(ClientRefusal.TooManySessions, limiter.TryAdmit(Client, out _, out _));
            Assert.Equal(ClientRefusal.TooManySessions, limiter.TryAdmit(OtherClient.MapToIPv6(), out _, out _));
        }

        [Theory]
        [InlineData("127.0.0.1")]
        [InlineData("127.8.9.10")]
        [InlineData("::1")]
        [InlineData("::ffff:127.0.0.1")]
        public void HostItself_IsNotLimitedByDefault(string address)
        {
            var options = new SmtpServerOptionsBuilder()
                .MaxConcurrentSessionsPerClient(1)
                .MaxConnectionsPerClient(1, TimeSpan.FromMinutes(1))
                .MaxAuthenticationFailuresPerClient(1, TimeSpan.FromMinutes(1))
                .Build();
            var limiter = new ClientLimiter(options, _clock);

            for (var i = 0; i < 5; i++)
            {
                Assert.Equal(ClientRefusal.None, limiter.TryAdmit(IPAddress.Parse(address), out var admission, out _));

                // nothing is counted for it, so there is nothing to release
                Assert.Null(admission);
            }

            Assert.Equal(0, limiter.TrackedClients);
        }

        [Fact]
        public void TrustedNetwork_IsNotLimited_AndReplacesTheDefault()
        {
            var limiter = Create(options => options
                .MaxConcurrentSessionsPerClient(1)
                .TrustedNetworks(IPNetwork.Parse("203.0.113.0/29"), IPNetwork.Parse("2001:db8:5::/48")));

            for (var i = 0; i < 3; i++)
            {
                Assert.Equal(ClientRefusal.None, limiter.TryAdmit(Client, out _, out _));
                Assert.Equal(ClientRefusal.None, limiter.TryAdmit(Client.MapToIPv6(), out _, out _));
                Assert.Equal(ClientRefusal.None, limiter.TryAdmit(IPAddress.Parse("2001:db8:5:77::1"), out _, out _));
            }

            // 203.0.113.8 is the first address behind the trusted network, and the host itself is not trusted any more
            Admit(limiter, OtherClient);
            Assert.Equal(ClientRefusal.TooManySessions, limiter.TryAdmit(OtherClient, out _, out _));
            Admit(limiter, IPAddress.Loopback);
            Assert.Equal(ClientRefusal.TooManySessions, limiter.TryAdmit(IPAddress.Loopback, out _, out _));
        }

        [Fact]
        public void ClientWithoutAnAddress_IsNotLimited()
        {
            var limiter = Create(options => options.MaxConcurrentSessionsPerClient(1));

            // a listener of the application does not have to report the address of its clients
            for (var i = 0; i < 3; i++)
            {
                Assert.Equal(ClientRefusal.None, limiter.TryAdmit(null, out var admission, out _));
                Assert.Null(admission);
            }
        }

        [Fact]
        public void LimitOfZero_IsNoLimit()
        {
            var limiter = Create(_ => { });

            for (var i = 0; i < 1000; i++)
            {
                Assert.Equal(ClientRefusal.None, limiter.TryAdmit(Client, out var admission, out _));
                Assert.Null(admission);
            }

            Assert.Equal(0, limiter.TrackedClients);
        }

        [Fact]
        public void LimitThatIsNotSet_DoesNotApply()
        {
            var limiter = Create(options => options.MaxConcurrentSessionsPerClient(1000));
            var sessions = Enumerable.Range(0, 500).Select(_ => Admit(limiter, Client)).ToList();

            // neither the connections nor the failed logins are limited
            foreach (var session in sessions)
            {
                Assert.False(session.AuthenticationFailed(out _));
            }

            Assert.False(sessions[0].IsLocked);
        }

        [Fact]
        public void Client_IsForgotten_WhenNothingIsKnownAboutItAnyMore()
        {
            var limiter = Create(options => options.MaxConcurrentSessionsPerClient(5));
            var first = Admit(limiter, Client);
            var second = Admit(limiter, Client);

            first.Release();
            Assert.Equal(1, limiter.TrackedClients);

            second.Release();
            Assert.Equal(0, limiter.TrackedClients);
        }

        [Fact]
        public void ClientsWhosePeriodsAreOver_AreForgotten_WhenTheirNumberGrows()
        {
            var limiter = Create(options => options
                .MaxConnectionsPerClient(10, TimeSpan.FromMinutes(1))
                .MaxAuthenticationFailuresPerClient(1, TimeSpan.FromMinutes(10)));

            // their sessions have ended, but their connections are still counted and some of them are locked
            for (var i = 0; i < 1000; i++)
            {
                var session = Admit(limiter, new IPAddress(new byte[] { 198, 51, (byte)(i / 256), (byte)(i % 256) }));

                if (i % 2 == 0)
                {
                    session.AuthenticationFailed(out _);
                }

                session.Release();
            }

            Assert.Equal(1000, limiter.TrackedClients);

            _clock.Advance(TimeSpan.FromMinutes(1));

            for (var i = 0; i < 100; i++)
            {
                Admit(limiter, new IPAddress(new byte[] { 192, 0, 2, (byte)i })).Release();
            }

            // the addresses that are still locked are remembered, the others have been forgotten
            Assert.InRange(limiter.TrackedClients, 500, 700);

            _clock.Advance(TimeSpan.FromMinutes(10));

            for (var i = 0; i < 1100; i++)
            {
                Admit(limiter, new IPAddress(new byte[] { 192, 0, (byte)(3 + i / 256), (byte)(i % 256) })).Release();
            }

            // only the clients that have just connected are left, nobody is locked any more
            Assert.Equal(1100, limiter.TrackedClients);
            Assert.False(limiter.IsLocked(new ClientKey(0xC6330000, false)));
        }

        [Fact]
        public void MoreAddressesThanCanBeRemembered_AreServedWithoutBeingCounted()
        {
            var limiter = Create(options => options.MaxConcurrentSessionsPerClient(1), maxTrackedClients: 50);
            var sessions = new List<ClientAdmission>();

            for (var i = 0; i < 50; i++)
            {
                sessions.Add(Admit(limiter, new IPAddress(new byte[] { 198, 51, 100, (byte)i })));
            }

            // Somebody with that many addresses must not be able to keep everybody else out: the client is served, and the memory
            // that the limiter uses does not grow with the number of addresses that connect.
            for (var i = 0; i < 1000; i++)
            {
                Assert.Equal(ClientRefusal.None, limiter.TryAdmit(new IPAddress(new byte[] { 192, 0, (byte)(i / 256), (byte)(i % 256) }), out var admission, out _));
                Assert.Null(admission);

                _clock.Advance(TimeSpan.FromSeconds(1));
            }

            Assert.Equal(50, limiter.TrackedClients);

            // the addresses that are remembered keep their limits, and an address is remembered again as soon as there is room
            Assert.Equal(ClientRefusal.TooManySessions, limiter.TryAdmit(new IPAddress(new byte[] { 198, 51, 100, 0 }), out _, out _));

            sessions[1].Release();
            _clock.Advance(TimeSpan.FromSeconds(1));

            Admit(limiter, Client);
            Assert.Equal(ClientRefusal.TooManySessions, limiter.TryAdmit(Client, out _, out _));
        }

        [Fact]
        public async Task SessionsThatStartAndEndAtTheSameTime_NeverExceedTheLimit()
        {
            const int limit = 4;

            var limiter = Create(options => options.MaxConcurrentSessionsPerClient(limit));
            var addresses = new[] { Client, OtherClient, IPAddress.Parse("2001:db8::1") };
            var sessions = new int[addresses.Length];
            var highest = 0;
            var admitted = 0;

            await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(() =>
            {
                for (var i = 0; i < 20_000; i++)
                {
                    var index = (worker + i) % addresses.Length;

                    if (limiter.TryAdmit(addresses[index], out var admission, out _) != ClientRefusal.None)
                    {
                        continue;
                    }

                    var current = Interlocked.Increment(ref sessions[index]);
                    InterlockedMax(ref highest, current);
                    Interlocked.Increment(ref admitted);

                    Interlocked.Decrement(ref sessions[index]);
                    admission!.Release();
                }
            }, TestContext.Current.CancellationToken)));

            Assert.InRange(highest, 1, limit);
            Assert.True(admitted > 0);

            // every session has ended: every address has all its places again
            var last = new List<ClientAdmission>();

            foreach (var address in addresses)
            {
                for (var i = 0; i < limit; i++)
                {
                    last.Add(Admit(limiter, address));
                }

                Assert.Equal(ClientRefusal.TooManySessions, limiter.TryAdmit(address, out _, out _));
            }

            // and nothing is left to remember, once the time is over in which the log gets no other entry for a client that has been refused
            _clock.Advance(ClientLimiter.ReportInterval);
            last.ForEach(admission => admission.Release());

            Assert.Equal(0, limiter.TrackedClients);
        }

        static void InterlockedMax(ref int location, int value)
        {
            int current;

            while (value > (current = Volatile.Read(ref location)))
            {
                if (Interlocked.CompareExchange(ref location, value, current) == current)
                {
                    return;
                }
            }
        }

        [Fact]
        public void RefusalsOfAClient_AreReportedOnceInTheInterval_WithTheNumberOfThoseThatHaveNotBeen()
        {
            var limiter = Create(options => options.MaxConcurrentSessionsPerClient(1));
            Admit(limiter, Client);

            Assert.Equal(ClientRefusal.TooManySessions, limiter.TryAdmit(Client, out _, out var first));
            Assert.True(first.Report);
            Assert.Equal(0, first.Unreported);
            Assert.Equal("203.0.113.7", first.Client.ToString());

            // somebody who floods the server must not fill its log as well
            for (var i = 0; i < 1000; i++)
            {
                _clock.Advance(TimeSpan.FromMilliseconds(50));
                Assert.Equal(ClientRefusal.TooManySessions, limiter.TryAdmit(Client, out _, out var next));
                Assert.False(next.Report);
            }

            _clock.Advance(ClientLimiter.ReportInterval - TimeSpan.FromSeconds(50) - TimeSpan.FromTicks(1));
            Assert.Equal(ClientRefusal.TooManySessions, limiter.TryAdmit(Client, out _, out var last));
            Assert.False(last.Report);

            _clock.Advance(TimeSpan.FromTicks(1));
            Assert.Equal(ClientRefusal.TooManySessions, limiter.TryAdmit(Client, out _, out var second));
            Assert.True(second.Report);
            Assert.Equal(1001, second.Unreported);

            // the interval starts again with the entry
            Assert.Equal(ClientRefusal.TooManySessions, limiter.TryAdmit(Client, out _, out var third));
            Assert.False(third.Report);

            _clock.Advance(ClientLimiter.ReportInterval);
            Assert.Equal(ClientRefusal.TooManySessions, limiter.TryAdmit(Client, out _, out var fourth));
            Assert.True(fourth.Report);
            Assert.Equal(1, fourth.Unreported);
        }

        [Fact]
        public void RefusalOfAClient_IsReported_WhateverHasBeenReportedAboutAnotherClient()
        {
            var limiter = Create(options => options.MaxConcurrentSessionsPerClient(1));
            Admit(limiter, Client);
            Admit(limiter, OtherClient);

            Assert.Equal(ClientRefusal.TooManySessions, limiter.TryAdmit(Client, out _, out var first));
            Assert.Equal(ClientRefusal.TooManySessions, limiter.TryAdmit(OtherClient, out _, out var other));

            Assert.True(first.Report);
            Assert.True(other.Report);
            Assert.Equal("203.0.113.8", other.Client.ToString());
        }

        [Fact]
        public void Refusal_IsReportedForEveryReason()
        {
            var limiter = Create(options => options
                .MaxConnectionsPerClient(1, TimeSpan.FromMinutes(1))
                .MaxAuthenticationFailuresPerClient(1, TimeSpan.FromMinutes(10)));

            var admission = Admit(limiter, Client);
            Assert.Equal(ClientRefusal.TooManyConnections, limiter.TryAdmit(Client, out _, out var connections));
            Assert.True(connections.Report);

            Assert.True(admission.AuthenticationFailed(out var lockedNow));
            Assert.True(lockedNow);

            // one entry for a client in the interval, whatever it is refused for
            Assert.Equal(ClientRefusal.Locked, limiter.TryAdmit(Client, out _, out var locked));
            Assert.False(locked.Report);

            _clock.Advance(ClientLimiter.ReportInterval);
            Assert.Equal(ClientRefusal.Locked, limiter.TryAdmit(Client, out _, out locked));
            Assert.True(locked.Report);
            Assert.Equal(1, locked.Unreported);
        }

        [Fact]
        public void ClientThatIsServed_HasNothingToReport()
        {
            var limiter = Create(options => options.MaxConcurrentSessionsPerClient(1));

            Assert.Equal(ClientRefusal.None, limiter.TryAdmit(Client, out _, out var refused));
            Assert.False(refused.Report);
        }

        [Fact]
        public void ClientThatHasBeenRefused_IsRememberedUntilItsRefusalsMayBeReportedAgain()
        {
            var limiter = Create(options => options.MaxConcurrentSessionsPerClient(1));

            // Sessions are all that is counted here, the client would be forgotten with its last one. It must not get an entry
            // in the log for every time it takes its sessions and is refused once.
            for (var i = 0; i < 10; i++)
            {
                var admission = Admit(limiter, Client);
                Assert.Equal(ClientRefusal.TooManySessions, limiter.TryAdmit(Client, out _, out var refused));
                Assert.Equal(i == 0, refused.Report);
                admission.Release();
            }

            Assert.Equal(1, limiter.TrackedClients);

            _clock.Advance(ClientLimiter.ReportInterval);
            Admit(limiter, Client).Release();

            Assert.Equal(0, limiter.TrackedClients);
        }

        [Fact]
        public void SessionsOfAClientThatAreEndedForTheirErrors_AreReportedOnceInTheInterval()
        {
            var limiter = Create(options => options.MaxConcurrentSessionsPerClient(5));
            var admission = Admit(limiter, Client);
            var other = Admit(limiter, OtherClient);

            Assert.True(admission.ReportTooManyErrors(out var unreported));
            Assert.Equal(0, unreported);

            for (var i = 0; i < 7; i++)
            {
                Assert.False(admission.ReportTooManyErrors(out _));
            }

            // another client has its own entry
            Assert.True(other.ReportTooManyErrors(out _));

            _clock.Advance(ClientLimiter.ReportInterval - TimeSpan.FromTicks(1));
            Assert.False(admission.ReportTooManyErrors(out _));

            _clock.Advance(TimeSpan.FromTicks(1));
            Assert.True(admission.ReportTooManyErrors(out unreported));
            Assert.Equal(8, unreported);
        }

        [Fact]
        public void EntryForARefusal_DoesNotKeepTheEntryForAnEndedSessionOutOfTheLog()
        {
            var limiter = Create(options => options.MaxConcurrentSessionsPerClient(1));
            var admission = Admit(limiter, Client);

            Assert.Equal(ClientRefusal.TooManySessions, limiter.TryAdmit(Client, out _, out var refused));
            Assert.True(refused.Report);

            // they are two things that an operator wants to know about, each of them once in the interval
            Assert.True(admission.ReportTooManyErrors(out _));
            Assert.False(admission.ReportTooManyErrors(out _));

            Assert.Equal(ClientRefusal.TooManySessions, limiter.TryAdmit(Client, out _, out refused));
            Assert.False(refused.Report);
        }

        [Fact]
        public void ClientWhoseSessionHasBeenEndedForItsErrors_IsRememberedUntilThatMayBeReportedAgain()
        {
            var limiter = Create(options => options.MaxConcurrentSessionsPerClient(5));

            // the client would be forgotten with its session, and the next one that is ended would be the first again
            for (var i = 0; i < 10; i++)
            {
                var admission = Admit(limiter, Client);

                Assert.Equal(i == 0, admission.ReportTooManyErrors(out _));
                admission.Release();
            }

            Assert.Equal(1, limiter.TrackedClients);

            _clock.Advance(ClientLimiter.ReportInterval);
            Admit(limiter, Client).Release();

            Assert.Equal(0, limiter.TrackedClients);
        }

        [Theory]
        [InlineData("203.0.113.7", "203.0.113.7")]
        [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
        [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64")]
        [InlineData("fe80::1", "fe80::/64")]
        public void Client_IsNamedByWhatItIsToldApartBy(string address, string expected)
        {
            Assert.True(ClientKey.TryCreate(ClientKey.Normalize(IPAddress.Parse(address)), out var key));

            // this is what a log entry names, an operator can block it as it is
            Assert.Equal(expected, key.ToString());
        }
    }
}
