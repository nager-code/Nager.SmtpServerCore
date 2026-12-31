using Nager.SmtpServerCore.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Protocol
{
    /// <summary>
    /// What a command works with while it is executed: the session and the connection to the client.
    /// </summary>
    /// <remarks>
    /// Only a command gets the connection. A message store, a mailbox filter or a handler of an event gets the <see cref="ISessionContext"/>,
    /// they must not take part in the dialogue with the client.
    /// </remarks>
    public sealed class SmtpCommandContext
    {
        internal SmtpCommandContext(SmtpSessionContext sessionContext)
        {
            SessionContext = sessionContext;
        }

        /// <summary>
        /// Gets the session that the command is executed in.
        /// </summary>
        public ISessionContext Session => SessionContext;

        /// <summary>
        /// Gets the transaction of the session: the sender and the recipients that have been accepted since the last MAIL command.
        /// </summary>
        public IMessageTransaction Transaction => SessionContext.Transaction;

        /// <summary>
        /// Gets the connection to the client, for a command that reads more than its own line or replies with more than one line.
        /// </summary>
        public ISecurableDuplexPipe Pipe => SessionContext.Pipe;

        /// <summary>
        /// Writes a reply to the client. A negative reply (4xx or 5xx) counts for <see cref="SmtpServerOptions.MaxErrorsPerSession"/>,
        /// like the negative reply of a command of the server.
        /// </summary>
        /// <param name="response">The reply to write.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task which asynchronously performs the operation.</returns>
        public ValueTask<FlushResult> WriteReplyAsync(SmtpResponse response, CancellationToken cancellationToken)
        {
            return SessionContext.ReplyAsync(response, cancellationToken);
        }

        /// <summary>
        /// The session with everything that only the commands of the server use.
        /// </summary>
        internal SmtpSessionContext SessionContext { get; }
    }
}
