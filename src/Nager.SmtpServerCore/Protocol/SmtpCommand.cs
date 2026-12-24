using System;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Protocol
{
    /// <summary>
    /// Smtp Command
    /// </summary>
    public abstract class SmtpCommand
    {
        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="name">The name of the command.</param>
        protected SmtpCommand(string name)
        {
            ArgumentNullException.ThrowIfNull(name);

            Name = name;
        }

        /// <summary>
        /// Execute the command.
        /// </summary>
        /// <param name="context">The session and the connection to operate on.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>Returns true if the command executed successfully such that the transition to the next state should occur, false 
        /// if the current state is to be maintained.</returns>
        /// <remarks>
        /// A command replies to the client itself, with <see cref="SmtpCommandContext.WriteReplyAsync"/>. A command that throws an
        /// <see cref="SmtpResponseException"/> is answered with the reply of the exception and counts as an error of the client.
        /// </remarks>
        public abstract Task<bool> ExecuteAsync(SmtpCommandContext context, CancellationToken cancellationToken);

        /// <summary>
        /// The name of the command.
        /// </summary>
        public string Name { get; }
    }
}
