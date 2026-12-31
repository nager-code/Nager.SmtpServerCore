using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.Tests.Helpers;
using System;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies that options with which the server cannot work are rejected when they are set,
    /// and not by a server that accepts connections without ever serving a client.
    /// </summary>
    public sealed class OptionsValidationTests
    {
        public static TheoryData<TimeSpan> InvalidTimeouts => new()
        {
            TimeSpan.Zero,
            TimeSpan.FromSeconds(-1),
            TimeSpan.MaxValue
        };

        [Theory]
        [InlineData(0)]
        [InlineData(-1)]
        public void Limit_MustBeGreaterThanZero(int value)
        {
            var builder = new SmtpServerOptionsBuilder();

            // 0 sessions: every client waits forever, 0 retries: the session ends after the greeting, 0 recipients: every recipient is rejected
            Assert.Throws<ArgumentOutOfRangeException>(() => builder.MaxConcurrentSessions(value));
            Assert.Throws<ArgumentOutOfRangeException>(() => builder.MaxRetryCount(value));
            Assert.Throws<ArgumentOutOfRangeException>(() => builder.MaxRcptToCount(value));
            Assert.Throws<ArgumentOutOfRangeException>(() => builder.MaxAuthenticationAttempts(value));
        }

        [Fact]
        public void LimitsPerClient_AreActiveWithoutBeingSet()
        {
            var options = new SmtpServerOptionsBuilder().Build();

            // a server that nobody has configured must not be taken from its clients by one address
            Assert.Equal(10, options.MaxConcurrentSessionsPerClient);
            Assert.Equal(60, options.MaxConnectionsPerClient);
            Assert.Equal(TimeSpan.FromMinutes(1), options.ConnectionsPerClientPeriod);
            Assert.Equal(10, options.MaxAuthenticationFailuresPerClient);
            Assert.Equal(TimeSpan.FromMinutes(10), options.AuthenticationFailuresPerClientPeriod);

            // the host itself is trusted, with both of its address families
            Assert.Equal(SmtpServerOptionsBuilder.DefaultTrustedNetworks, options.TrustedNetworks);
            Assert.Contains(options.TrustedNetworks, network => network.Contains(IPAddress.Loopback));
            Assert.Contains(options.TrustedNetworks, network => network.Contains(IPAddress.IPv6Loopback));
            Assert.DoesNotContain(options.TrustedNetworks, network => network.Contains(IPAddress.Parse("10.0.0.1")));
        }

        [Fact]
        public void LimitsPerClient_CanBeSetAndTurnedOff()
        {
            var options = new SmtpServerOptionsBuilder()
                .MaxConcurrentSessionsPerClient(3)
                .MaxConnectionsPerClient(7, TimeSpan.FromSeconds(30))
                .MaxAuthenticationFailuresPerClient(0, TimeSpan.Zero)
                .Build();

            Assert.Equal(3, options.MaxConcurrentSessionsPerClient);
            Assert.Equal(7, options.MaxConnectionsPerClient);
            Assert.Equal(TimeSpan.FromSeconds(30), options.ConnectionsPerClientPeriod);
            Assert.Equal(0, options.MaxAuthenticationFailuresPerClient);
            Assert.Equal(0, new SmtpServerOptionsBuilder().MaxConcurrentSessionsPerClient(0).Build().MaxConcurrentSessionsPerClient);
        }

        [Fact]
        public void LimitPerClient_MustNotBeNegative_AndNeedsAPeriod()
        {
            var builder = new SmtpServerOptionsBuilder();

            Assert.Throws<ArgumentOutOfRangeException>(() => builder.MaxConcurrentSessionsPerClient(-1));
            Assert.Throws<ArgumentOutOfRangeException>(() => builder.MaxConnectionsPerClient(-1, TimeSpan.FromMinutes(1)));
            Assert.Throws<ArgumentOutOfRangeException>(() => builder.MaxAuthenticationFailuresPerClient(-1, TimeSpan.FromMinutes(1)));

            // a period that is over at once would never count more than one
            Assert.Throws<ArgumentOutOfRangeException>(() => builder.MaxConnectionsPerClient(5, TimeSpan.Zero));
            Assert.Throws<ArgumentOutOfRangeException>(() => builder.MaxConnectionsPerClient(5, TimeSpan.FromSeconds(-1)));
            Assert.Throws<ArgumentOutOfRangeException>(() => builder.MaxAuthenticationFailuresPerClient(5, TimeSpan.Zero));
        }

        [Fact]
        public void TrustedNetworks_ReplaceTheDefault_AndCannotBeChangedAfterwards()
        {
            var networks = new[] { IPNetwork.Parse("10.0.0.0/8") };
            var options = new SmtpServerOptionsBuilder().TrustedNetworks(networks).Build();

            networks[0] = IPNetwork.Parse("0.0.0.0/0");

            Assert.Equal(IPNetwork.Parse("10.0.0.0/8"), Assert.Single(options.TrustedNetworks));
            Assert.Empty(new SmtpServerOptionsBuilder().TrustedNetworks().Build().TrustedNetworks);
            Assert.Throws<ArgumentNullException>(() => new SmtpServerOptionsBuilder().TrustedNetworks(null!));

            // the list of the defaults is not one that an application can change either
            Assert.Throws<NotSupportedException>(() => ((System.Collections.Generic.IList<IPNetwork>)SmtpServerOptionsBuilder.DefaultTrustedNetworks).Add(default));
        }

        [Theory]
        [MemberData(nameof(InvalidTimeouts))]
        public void Timeout_MustBeGreaterThanZero(TimeSpan value)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new SmtpServerOptionsBuilder().CommandWaitTimeout(value));
            Assert.Throws<ArgumentOutOfRangeException>(() => new EndpointDefinitionBuilder().SessionTimeout(value));
        }

        [Fact]
        public void Timeout_CanBeDisabled()
        {
            var options = new SmtpServerOptionsBuilder().CommandWaitTimeout(Timeout.InfiniteTimeSpan).Build();
            var endpoint = new EndpointDefinitionBuilder().SessionTimeout(Timeout.InfiniteTimeSpan).Build();

            Assert.Equal(Timeout.InfiniteTimeSpan, options.CommandWaitTimeout);
            Assert.Equal(Timeout.InfiniteTimeSpan, endpoint.SessionTimeout);
        }

        [Fact]
        public void SmallestValues_AreAccepted()
        {
            var options = new SmtpServerOptionsBuilder()
                .MaxConcurrentSessions(1)
                .MaxRetryCount(1)
                .MaxRcptToCount(1)
                .MaxAuthenticationAttempts(1)
                .CommandWaitTimeout(TimeSpan.FromMilliseconds(1))
                .Build();

            Assert.Equal(1, options.MaxConcurrentSessions);
            Assert.Equal(1, options.MaxRetryCount);
            Assert.Equal(1, options.MaxRcptToCount);
            Assert.Equal(1, options.MaxAuthenticationAttempts);
        }

        [Fact]
        public async Task Server_DoesNotStart_WithoutAnEndpoint()
        {
            var options = new SmtpServerOptionsBuilder().ServerName("localhost").Build();
            using var server = new SmtpServer(options, new TestServices());

            // the server completed at once and without an error, it did not listen on any port
            await Assert.ThrowsAsync<InvalidOperationException>(() => server.RunAsync(TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task Server_DoesNotStart_WithAnEndpointWithoutAnAddress()
        {
            // neither Port nor Endpoint has been called for this endpoint, starting the server failed with a NullReferenceException
            var options = new SmtpServerOptionsBuilder().ServerName("localhost").Endpoint(endpoint => endpoint.AuthenticationRequired(false)).Build();
            using var server = new SmtpServer(options, new TestServices());

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => server.RunAsync(TestContext.Current.CancellationToken));

            Assert.Contains("no address", exception.Message);
        }

        [Fact]
        public void Server_CannotBeCreated_WithoutOptionsOrServices()
        {
            var options = new SmtpServerOptionsBuilder().Build();

            Assert.Throws<ArgumentNullException>(() => new SmtpServer(null!, new TestServices()));
            Assert.Throws<ArgumentNullException>(() => new SmtpServer(options, (SmtpServerServices)null!));
        }
    }
}
