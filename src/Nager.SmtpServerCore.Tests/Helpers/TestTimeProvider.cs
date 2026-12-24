using Microsoft.Extensions.Time.Testing;
using System;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests.Helpers
{
    /// <summary>
    /// A clock that only moves when the test moves it. It counts the timers, so a test knows that the server has started to wait.
    /// </summary>
    internal sealed class TestTimeProvider : FakeTimeProvider
    {
        int _timers;

        /// <summary>The number of timers that have been created, every timeout of the server is one.</summary>
        public int Timers => Volatile.Read(ref _timers);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);

            Interlocked.Increment(ref _timers);

            return timer;
        }

        /// <summary>
        /// Waits until the server has started the given number of timeouts.
        /// </summary>
        public async Task WaitForTimersAsync(int count)
        {
            Assert.True(await TestServer.WaitUntilAsync(() => Timers >= count), $"{Timers} of {count} timeouts have been started");
        }
    }
}
