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
        int _armed;
        int _released;

        /// <summary>The number of timers that have been created, every timeout of the server is one.</summary>
        public int Timers => Volatile.Read(ref _timers);

        /// <summary>How often a timeout has been started: a timer has been created or set again. A timer that is reused does not count as a new one.</summary>
        public int Armed => Volatile.Read(ref _armed);

        /// <summary>The number of timers that have been released.</summary>
        public int Released => Volatile.Read(ref _released);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new Timer(this, base.CreateTimer(callback, state, dueTime, period));

            Interlocked.Increment(ref _timers);
            OnSet(dueTime);

            return timer;
        }

        /// <summary>
        /// Waits until the server has started the given number of timeouts.
        /// </summary>
        public async Task WaitForTimersAsync(int count)
        {
            Assert.True(await TestServer.WaitUntilAsync(() => Timers >= count), $"{Timers} of {count} timeouts have been started");
        }

        void OnSet(TimeSpan dueTime)
        {
            if (dueTime != Timeout.InfiniteTimeSpan)
            {
                Interlocked.Increment(ref _armed);
            }
        }

        sealed class Timer : ITimer
        {
            readonly TestTimeProvider _clock;
            readonly ITimer _timer;
            int _released;

            public Timer(TestTimeProvider clock, ITimer timer)
            {
                _clock = clock;
                _timer = timer;
            }

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                var changed = _timer.Change(dueTime, period);

                _clock.OnSet(dueTime);

                return changed;
            }

            public void Dispose()
            {
                _timer.Dispose();

                OnReleased();
            }

            public async ValueTask DisposeAsync()
            {
                await _timer.DisposeAsync();

                OnReleased();
            }

            void OnReleased()
            {
                if (Interlocked.Exchange(ref _released, 1) == 0)
                {
                    Interlocked.Increment(ref _clock._released);
                }
            }
        }
    }
}
