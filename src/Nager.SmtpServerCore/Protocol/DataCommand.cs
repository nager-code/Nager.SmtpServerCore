using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.Diagnostics;
using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Storage;
using System;
using System.Buffers;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Protocol
{
    /// <summary>
    /// Data Command
    /// </summary>
    public sealed class DataCommand : SmtpCommand
    {
        /// <summary>
        /// Smtp Data Command
        /// </summary>
        public const string Command = "DATA";

        static readonly SmtpResponse BareNewlineNotAllowed = new SmtpResponse(SmtpReplyCode.TransactionFailed, "a line of the message must end with CRLF, a bare CR or LF is not allowed");

        /// <summary>
        /// Constructor.
        /// </summary>
        public DataCommand() : base(Command) { }

        /// <summary>
        /// Execute the command.
        /// </summary>
        /// <param name="context">The execution context to operate on.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>Returns true if the command executed successfully such that the transition to the next state should occur, false 
        /// if the current state is to be maintained.</returns>
        internal override async Task<bool> ExecuteAsync(SmtpSessionContext context, CancellationToken cancellationToken)
        {
            if (context.Transaction.To.Count == 0)
            {
                await context.Pipe.Output.WriteReplyAsync(SmtpResponse.NoValidRecipientsGiven, cancellationToken).ConfigureAwait(false);
                return false;
            }

            await context.Pipe.Output.WriteReplyAsync(new SmtpResponse(SmtpReplyCode.StartMailInput, "end with <CRLF>.<CRLF>"), cancellationToken).ConfigureAwait(false);

            try
            {
                var messageStore = context.Services.MessageStore;

                SmtpResponse? response = null;
                var received = false;

                await context.Pipe.Input.ReadDotBlockAsync(
                    async buffer =>
                    {
                        if (context.ServerOptions.AllowBareNewlines == false && buffer.ContainsBareNewline())
                        {
                            throw new SmtpResponseException(BareNewlineNotAllowed);
                        }

                        received = true;

                        response = await SaveAsync(context, messageStore, buffer, cancellationToken).ConfigureAwait(false);
                    },
                    context.ServerOptions.MaxMessageSizeOptions,
                    cancellationToken).ConfigureAwait(false);

                if (received == false)
                {
                    // the connection has been closed before the end of the message
                    return false;
                }

                // a message that has been received has been answered by the store
                await context.Pipe.Output.WriteReplyAsync(response!, cancellationToken).ConfigureAwait(false);
            }
            catch (SmtpResponseException)
            {
                throw;
            }
            catch (Exception exception) when (exception.IsCancellationOf(cancellationToken) == false)
            {
                // the client is only told that the transaction failed, the application has to be able to find out why
                context.RaiseResponseException(new SmtpResponseException(SmtpResponse.TransactionFailed, exception));

                await context.Pipe.Output.WriteReplyAsync(SmtpResponse.TransactionFailed, cancellationToken).ConfigureAwait(false);
                return false;
            }

            return true;
        }

        /// <summary>
        /// Passes the message to the message store and reports how that ended.
        /// </summary>
        /// <param name="context">The execution context to operate on.</param>
        /// <param name="messageStore">The message store of the application.</param>
        /// <param name="buffer">The content of the message.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The reply of the message store.</returns>
        static async Task<SmtpResponse> SaveAsync(SmtpSessionContext context, IMessageStore messageStore, ReadOnlySequence<byte> buffer, CancellationToken cancellationToken)
        {
            var size = buffer.Length;

            // what the store does, e.g. a call of a database, is a part of this activity
            using var activity = SmtpServerTelemetry.MessageStarted(context, size);

            try
            {
                // the client is waiting for a reply, a store that does not return one is handled like any other failure of the store
                var response = await messageStore.SaveAsync(context, context.Transaction, buffer, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The message store did not return a response.");

                context.Telemetry.MessageEnded(context, activity, size, response, null);

                return response;
            }
            catch (SmtpResponseException exception)
            {
                // the store rejected the message with a reply of its own
                context.Telemetry.MessageEnded(context, activity, size, exception.Response, null);

                throw;
            }
            catch (Exception exception) when (exception.IsCancellationOf(cancellationToken) == false)
            {
                context.Telemetry.MessageEnded(context, activity, size, SmtpResponse.TransactionFailed, exception);

                throw;
            }
        }
    }
}
