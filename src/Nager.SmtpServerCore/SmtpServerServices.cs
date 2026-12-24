using Microsoft.Extensions.Logging;
using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.Net;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Storage;
using System;
using System.Diagnostics.Metrics;

namespace Nager.SmtpServerCore
{
    /// <summary>
    /// The services of the application that the server works with. A server without a dependency injection container is created
    /// with them: <c>new SmtpServer(options, new SmtpServerServices { MessageStore = store })</c>.
    /// </summary>
    public sealed class SmtpServerServices
    {
        /// <summary>
        /// Gets the store that receives the messages. There is no default, a server does not accept messages that nobody stores.
        /// </summary>
        public required IMessageStore MessageStore { get; init; }

        /// <summary>
        /// Gets the filter that decides which senders and recipients are accepted, by default all of them.
        /// </summary>
        public IMailboxFilter MailboxFilter { get; init; } = Storage.MailboxFilter.Default;

        /// <summary>
        /// Gets the authenticator that verifies the credentials of a user. Without it the server does not offer authentication.
        /// </summary>
        public IUserAuthenticator? UserAuthenticator { get; init; }

        /// <summary>
        /// Gets the factory that creates the commands.
        /// </summary>
        public ISmtpCommandFactory CommandFactory { get; init; } = new SmtpCommandFactory();

        /// <summary>
        /// Gets the factory that creates the listeners for the endpoints.
        /// </summary>
        public IEndpointListenerFactory EndpointListenerFactory { get; init; } = new EndpointListenerFactory();

        /// <summary>
        /// Gets the clock of the timeouts, by default the clock of the system. A test passes its own to let a timeout elapse without waiting.
        /// </summary>
        public TimeProvider TimeProvider { get; init; } = TimeProvider.System;

        /// <summary>
        /// Gets the factory of the logger of the server. Without it the server does not log.
        /// </summary>
        public ILoggerFactory? LoggerFactory { get; init; }

        /// <summary>
        /// Gets the factory of the meter that the server reports its metrics to. Without it the server reports to a meter of its own
        /// with the name <see cref="Diagnostics.SmtpServerDiagnostics.MeterName"/>.
        /// </summary>
        public IMeterFactory? MeterFactory { get; init; }
    }
}
