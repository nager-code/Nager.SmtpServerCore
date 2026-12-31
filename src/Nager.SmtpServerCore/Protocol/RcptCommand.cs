using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Mail;
using Nager.SmtpServerCore.Storage;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Protocol
{
    /// <summary>
    /// Rcpt Command
    /// </summary>
    public sealed class RcptCommand : SmtpCommand
    {
        /// <summary>
        /// Smtp Rcpt Command
        /// </summary>
        public const string Command = "RCPT";

        static readonly SmtpResponse MissingTo = new SmtpResponse(SmtpReplyCode.SyntaxError, "missing the TO:");
        static readonly SmtpResponse InvalidParameters = new SmtpResponse(SmtpReplyCode.SyntaxError, "invalid parameters");

        /// <summary>
        /// The name of the command, how its line is read and the states of a session that it is accepted in.
        /// </summary>
        internal static readonly SmtpCommandDefinition Definition = new SmtpCommandDefinition(Command, SmtpSessionStates.WithinTransaction | SmtpSessionStates.CanAcceptData, TryMake)
        {
            NextState = SmtpSessionStates.CanAcceptData,
        };

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="address">The address.</param>
        public RcptCommand(IMailbox address) : base(Command)
        {
            Address = address;
        }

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

            if (session.IsAuthenticationMissing)
            {
                // MAIL refuses such a client, but a command of the application can start a transaction as well
                await session.ReplyAsync(SmtpResponse.AuthenticationRequired, cancellationToken).ConfigureAwait(false);
                return false;
            }

            if (session.Transaction.To.Count >= session.ServerOptions.MaxRcptToCount)
            {
                // It is not counted as an error of the client, which cannot know the limit of this server. A client that sends all the
                // recipients of a message at once would be cut off before it could send the message to those that have been accepted.
                await session.Pipe.Output.WriteReplyAsync(new SmtpResponse(SmtpReplyCode.InsufficientStorage, "Too many recipients"), cancellationToken).ConfigureAwait(false);
                return false;
            }

            MailboxFilterResult result;

            try
            {
                // a recipient is only accepted after the sender, the state machine does not let RCPT pass before MAIL
                result = await session.Services.MailboxFilter.CanDeliverToAsync(session, Address, session.Transaction.From!, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The mailbox filter did not return a result.");
            }
            catch (Exception exception) when (exception.IsCancellationOf(cancellationToken) == false && exception is SmtpResponseException == false)
            {
                // the mailbox filter failed, the client can try again later and the application is told why
                throw new SmtpResponseException(SmtpResponse.LocalError, exception);
            }

            if (result.Response != null)
            {
                await session.ReplyAsync(result.Response, cancellationToken).ConfigureAwait(false);
                return false;
            }

            session.Transaction.To.Add(Address);
            await session.ReplyAsync(SmtpResponse.Ok, cancellationToken).ConfigureAwait(false);

            return true;
        }

        /// <summary>
        /// Gets the address that the mail is to.
        /// </summary>
        public IMailbox Address { get; }

        /// <summary>
        /// Reads the command from its line: "RCPT TO:" ( "&lt;Postmaster&gt;" / Forward-path ) [SP Rcpt-parameters]
        /// </summary>
        static bool TryMake(ReadOnlySpan<byte> line, int position, ISmtpCommandFactory commandFactory, [NotNullWhen(true)] out SmtpCommand? command, [NotNullWhen(false)] out SmtpResponse? errorResponse)
        {
            command = null;

            SmtpSyntax.SkipWhiteSpace(line, ref position);

            if (SmtpSyntax.TryReadWord(line, ref position, "TO"u8) == false || position >= line.Length || line[position] != ':')
            {
                errorResponse = MissingTo;

                return false;
            }

            position++;

            // according to the spec, whitespace isnt allowed here anyway
            SmtpSyntax.SkipWhiteSpace(line, ref position);

            if (SmtpAddressSyntax.TryReadPath(line, ref position, out var mailbox) == false && SmtpAddressSyntax.TryReadPostmasterPath(line, ref position, out mailbox) == false)
            {
                errorResponse = SmtpResponse.SyntaxError;

                return false;
            }

            // no extension with a parameter for RCPT is supported, the parameters are ignored but they have to be well formed
            if (SmtpParameterSyntax.TryReadParameters(line, ref position, out _) == false)
            {
                errorResponse = InvalidParameters;

                return false;
            }

            command = commandFactory.CreateRcpt(mailbox);
            errorResponse = null;

            return true;
        }
    }
}
