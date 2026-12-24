using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Mail;
using Nager.SmtpServerCore.Storage;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Protocol
{
    /// <summary>
    /// Mail Command
    /// </summary>
    public sealed class MailCommand : SmtpCommand
    {
        /// <summary>
        /// Smtp Mail Command
        /// </summary>
        public const string Command = "MAIL";

        static readonly SmtpResponse MissingFrom = new SmtpResponse(SmtpReplyCode.SyntaxError, "missing the FROM:");
        static readonly SmtpResponse InvalidSender = new SmtpResponse(SmtpReplyCode.SyntaxError, "the address of the sender is not valid");
        static readonly SmtpResponse InvalidParameters = new SmtpResponse(SmtpReplyCode.SyntaxError, "invalid parameters");

        /// <summary>
        /// The name of the command, how its line is read and the states of a session that it is accepted in.
        /// </summary>
        internal static readonly SmtpCommandDefinition Definition = new SmtpCommandDefinition(Command, SmtpSessionStates.WaitingForMail, TryMake)
        {
            NextState = SmtpSessionStates.WithinTransaction,
        };

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="address">The address.</param>
        /// <param name="parameters">The list of extended (ESMTP) parameters.</param>
        public MailCommand(IMailbox address, IReadOnlyDictionary<string, string?> parameters) : base(Command)
        {
            Address = address;
            Parameters = parameters;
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

            if (session.EndpointDefinition.AuthenticationRequired && session.Authentication.IsAuthenticated == false)
            {
                await session.Pipe.Output.WriteReplyAsync(SmtpResponse.AuthenticationRequired, cancellationToken).ConfigureAwait(false);
                return false;
            }

            session.Transaction.Reset();
            session.Transaction.Parameters = Parameters;

            // check if a size has been defined
            if (TryGetMessageSize(out var size) == false)
            {
                await session.Pipe.Output.WriteReplyAsync(new SmtpResponse(SmtpReplyCode.SyntaxError, "invalid SIZE parameter"), cancellationToken).ConfigureAwait(false);
                return false;
            }

            // check against the server supplied maximum
            if (session.ServerOptions.MaxMessageSizeOptions.Length > 0 && size > session.ServerOptions.MaxMessageSizeOptions.Length)
            {
                await session.Pipe.Output.WriteReplyAsync(SmtpResponse.SizeLimitExceeded, cancellationToken).ConfigureAwait(false);
                return false;
            }

            MailboxFilterResult result;

            try
            {
                result = await session.Services.MailboxFilter.CanAcceptFromAsync(session, Address, size, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The mailbox filter did not return a result.");
            }
            catch (Exception exception) when (exception.IsCancellationOf(cancellationToken) == false && exception is SmtpResponseException == false)
            {
                // the mailbox filter failed, the client can try again later and the application is told why
                throw new SmtpResponseException(SmtpResponse.LocalError, exception);
            }

            if (result.Response != null)
            {
                await session.Pipe.Output.WriteReplyAsync(result.Response, cancellationToken).ConfigureAwait(false);
                return false;
            }

            session.Transaction.From = Address;
            await session.Pipe.Output.WriteReplyAsync(SmtpResponse.Ok, cancellationToken).ConfigureAwait(false);

            return true;
        }

        /// <summary>
        /// Gets the estimated message size supplied from the ESMTP command extension.
        /// </summary>
        /// <param name="size">The estimated message size that was supplied by the client, 0 if the client did not supply one.</param>
        /// <returns>false if the client supplied a size that is not a number, true otherwise.</returns>
        bool TryGetMessageSize(out long size)
        {
            size = 0;

            if (Parameters.TryGetValue("SIZE", out var value) == false)
            {
                return true;
            }

            if (string.IsNullOrEmpty(value) || value.All(ch => ch >= '0' && ch <= '9') == false)
            {
                return false;
            }

            // a number that is too large to be parsed is larger than every limit
            if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out size) == false)
            {
                size = long.MaxValue;
            }

            return true;
        }

        /// <summary>
        /// Gets the address that the mail is from.
        /// </summary>
        public IMailbox Address { get; }

        /// <summary>
        /// The list of extended mail parameters.
        /// </summary>
        public IReadOnlyDictionary<string, string?> Parameters { get; }

        /// <summary>
        /// Reads the command from its line: "MAIL FROM:" Reverse-path [SP Mail-parameters]
        /// </summary>
        static bool TryMake(ReadOnlySpan<byte> line, int position, ISmtpCommandFactory commandFactory, [NotNullWhen(true)] out SmtpCommand? command, [NotNullWhen(false)] out SmtpResponse? errorResponse)
        {
            command = null;

            SmtpSyntax.SkipWhiteSpace(line, ref position);

            if (SmtpSyntax.TryReadWord(line, ref position, "FROM"u8) == false || position >= line.Length || line[position] != ':')
            {
                errorResponse = MissingFrom;

                return false;
            }

            position++;

            // according to the spec, whitespace isnt allowed here but most servers send it
            SmtpSyntax.SkipWhiteSpace(line, ref position);

            if (SmtpAddressSyntax.TryReadReversePath(line, ref position, out var mailbox) == false)
            {
                errorResponse = InvalidSender;

                return false;
            }

            // the optional (ESMTP) parameters
            if (SmtpParameterSyntax.TryReadParameters(line, ref position, out var parameters) == false)
            {
                errorResponse = InvalidParameters;

                return false;
            }

            command = commandFactory.CreateMail(mailbox, parameters);
            errorResponse = null;

            return true;
        }
    }
}
