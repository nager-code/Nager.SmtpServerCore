using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Mail;
using Nager.SmtpServerCore.Storage;
using System;
using System.Collections.Generic;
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
        internal override async Task<bool> ExecuteAsync(SmtpSessionContext context, CancellationToken cancellationToken)
        {
            if (context.EndpointDefinition.AuthenticationRequired && context.Authentication.IsAuthenticated == false)
            {
                await context.Pipe.Output.WriteReplyAsync(SmtpResponse.AuthenticationRequired, cancellationToken).ConfigureAwait(false);
                return false;
            }

            context.Transaction.Reset();
            context.Transaction.Parameters = Parameters;

            // check if a size has been defined
            if (TryGetMessageSize(out var size) == false)
            {
                await context.Pipe.Output.WriteReplyAsync(new SmtpResponse(SmtpReplyCode.SyntaxError, "invalid SIZE parameter"), cancellationToken).ConfigureAwait(false);
                return false;
            }

            // check against the server supplied maximum
            if (context.ServerOptions.MaxMessageSizeOptions.Length > 0 && size > context.ServerOptions.MaxMessageSizeOptions.Length)
            {
                await context.Pipe.Output.WriteReplyAsync(SmtpResponse.SizeLimitExceeded, cancellationToken).ConfigureAwait(false);
                return false;
            }

            bool accepted;

            try
            {
                using var container = context.ServiceProvider.GetService<IMailboxFilterFactory, IMailboxFilter>(context, MailboxFilter.Default);

                accepted = await container.Instance.CanAcceptFromAsync(context, Address, (int)Math.Min(size, int.MaxValue), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is OperationCanceledException == false && exception is SmtpResponseException == false)
            {
                // the mailbox filter failed, the client can try again later and the application is told why
                throw new SmtpResponseException(SmtpResponse.LocalError, exception);
            }

            if (accepted == false)
            {
                await context.Pipe.Output.WriteReplyAsync(SmtpResponse.MailboxUnavailable, cancellationToken).ConfigureAwait(false);
                return false;
            }

            context.Transaction.From = Address;
            await context.Pipe.Output.WriteReplyAsync(SmtpResponse.Ok, cancellationToken).ConfigureAwait(false);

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
    }
}
