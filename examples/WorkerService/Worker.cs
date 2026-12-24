using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Hosting;

namespace WorkerService
{
    /// <summary>
    /// Starts the SMTP server with the host and stops it with the host.
    /// </summary>
    public sealed class Worker : IHostedService
    {
        readonly Nager.SmtpServerCore.SmtpServer _smtpServer;

        public Worker(Nager.SmtpServerCore.SmtpServer smtpServer)
        {
            _smtpServer = smtpServer;
        }

        /// <summary>
        /// Returns when the server listens. The host does not start when a port is not available.
        /// </summary>
        public Task StartAsync(CancellationToken cancellationToken)
        {
            return _smtpServer.StartAsync(cancellationToken);
        }

        /// <summary>
        /// Stops listening and lets the active sessions finish, until the shutdown timeout of the host cancels the token.
        /// </summary>
        public Task StopAsync(CancellationToken cancellationToken)
        {
            return _smtpServer.StopAsync(cancellationToken);
        }
    }
}
