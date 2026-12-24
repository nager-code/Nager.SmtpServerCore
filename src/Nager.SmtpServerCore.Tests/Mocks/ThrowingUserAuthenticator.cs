using Nager.SmtpServerCore.Authentication;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Tests.Mocks
{
    /// <summary>
    /// A user authenticator that cannot check the credentials, e.g. because the user directory is not available.
    /// </summary>
    internal sealed class ThrowingUserAuthenticator : IUserAuthenticator
    {
        readonly Exception _exception;

        public ThrowingUserAuthenticator(Exception exception)
        {
            _exception = exception;
        }

        public Task<bool> AuthenticateAsync(ISessionContext context, string user, string password, CancellationToken cancellationToken)
            => throw _exception;
    }
}
