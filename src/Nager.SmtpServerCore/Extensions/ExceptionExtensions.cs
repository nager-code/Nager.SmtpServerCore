using System;
using System.Threading;

namespace Nager.SmtpServerCore
{
    internal static class ExceptionExtensions
    {
        /// <summary>
        /// Returns a value indicating whether the exception reports that the token has been cancelled. An OperationCanceledException alone
        /// does not say so: a service of the application that runs into its own timeout, e.g. an HttpClient, throws one as well.
        /// </summary>
        /// <param name="exception">The exception that has been thrown.</param>
        /// <param name="cancellationToken">The token of the operation.</param>
        /// <returns>true if the operation has been cancelled through the token, false if it failed.</returns>
        internal static bool IsCancellationOf(this Exception exception, CancellationToken cancellationToken)
        {
            return exception is OperationCanceledException && cancellationToken.IsCancellationRequested;
        }
    }
}
