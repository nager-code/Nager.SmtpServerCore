using Nager.SmtpServerCore.Authentication;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Tests.Mocks
{
    /// <summary>
    /// Accepts every login and remembers the credentials it has been called with.
    /// </summary>
    internal sealed class RecordingUserAuthenticator : IUserAuthenticator
    {
        public List<(string User, string Password)> Logins { get; } = new();

        public Task<bool> AuthenticateAsync(ISessionContext context, string user, string password, CancellationToken cancellationToken)
        {
            Logins.Add((user, password));

            return Task.FromResult(true);
        }
    }
}
