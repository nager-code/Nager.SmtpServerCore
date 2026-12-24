using System;
using System.Threading;

namespace Nager.SmtpServerCore
{
    /// <summary>
    /// Verifies the timeouts of the options, they are used to cancel a session.
    /// </summary>
    internal static class TimeoutValidator
    {
        internal const string Message = "The timeout must be greater than zero and at most 24 days, or Timeout.InfiniteTimeSpan to disable it.";

        /// <summary>
        /// Returns a value indicating whether the timeout can be used to cancel a session.
        /// </summary>
        /// <param name="value">The timeout to verify.</param>
        /// <returns>true if the timeout is greater than zero and not longer than a timer supports, or infinite.</returns>
        internal static bool IsValid(TimeSpan value)
        {
            return value == Timeout.InfiniteTimeSpan || (value > TimeSpan.Zero && value.TotalMilliseconds <= int.MaxValue);
        }
    }
}
