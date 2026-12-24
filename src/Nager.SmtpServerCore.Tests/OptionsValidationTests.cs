using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.Tests.Helpers;
using System;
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

            // StartAsync completed at once and without an error, the server did not listen on any port
            await Assert.ThrowsAsync<InvalidOperationException>(() => server.StartAsync(TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task Server_DoesNotStart_WithAnEndpointWithoutAnAddress()
        {
            // neither Port nor Endpoint has been called for this endpoint, starting the server failed with a NullReferenceException
            var options = new SmtpServerOptionsBuilder().ServerName("localhost").Endpoint(endpoint => endpoint.AuthenticationRequired(false)).Build();
            using var server = new SmtpServer(options, new TestServices());

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => server.StartAsync(TestContext.Current.CancellationToken));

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
