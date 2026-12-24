using Nager.SmtpServerCore.IO;
using System;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Protocol
{
    /// <summary>
    /// Quit Command
    /// </summary>
    public sealed class QuitCommand : SmtpCommand
    {
        /// <summary>
        /// Smtp Quit Command
        /// </summary>
        public const string Command = "QUIT";

        /// <summary>
        /// The name of the command, how its line is read and the states of a session that it is accepted in.
        /// </summary>
        internal static readonly SmtpCommandDefinition Definition = new SmtpCommandDefinition(Command, SmtpSessionStates.Any, TryMake);

        /// <summary>
        /// Constructor.
        /// </summary>
        public QuitCommand() : base(Command) { }

        /// <summary>
        /// Execute the command.
        /// </summary>
        /// <param name="context">The execution context to operate on.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>Returns true if the command executed successfully such that the transition to the next state should occur, false 
        /// if the current state is to be maintained.</returns>
        public override async Task<bool> ExecuteAsync(SmtpCommandContext context, CancellationToken cancellationToken)
        {
            var session = context.SessionContext;

            session.IsQuitRequested = true;

            try
            {
                await session.Pipe.Output.WriteReplyAsync(SmtpResponse.ServiceClosingTransmissionChannel, cancellationToken).ConfigureAwait(false);
            }
            catch (IOException ioException)
            {
                if (ioException.GetBaseException() is SocketException socketException)
                {
                    // Some mail servers will send the QUIT command and then disconnect before
                    // waiting for the 221 response from the server. This doesnt follow the spec but
                    // we can gracefully handle this situation as in theory everything should be fine
                    if (socketException.SocketErrorCode == SocketError.ConnectionReset)
                    {
                        return true;
                    }
                }

                throw;
            }

            return true;
        }

        /// <summary>
        /// Reads the command from its line, the command has no parameters.
        /// </summary>
        static bool TryMake(ReadOnlySpan<byte> line, int position, ISmtpCommandFactory commandFactory, [NotNullWhen(true)] out SmtpCommand? command, [NotNullWhen(false)] out SmtpResponse? errorResponse)
        {
            if (SmtpSyntax.IsEnd(line, position) == false)
            {
                command = null;
                errorResponse = SmtpResponse.SyntaxError;

                return false;
            }

            command = commandFactory.CreateQuit();
            errorResponse = null;

            return true;
        }
    }
}
