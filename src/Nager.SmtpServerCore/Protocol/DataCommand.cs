using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.Diagnostics;
using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Storage;
using System;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.ExceptionServices;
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

        /// <summary>
        /// The name of the command, how its line is read and the states of a session that it is accepted in.
        /// </summary>
        internal static readonly SmtpCommandDefinition Definition = new SmtpCommandDefinition(Command, SmtpSessionStates.CanAcceptData, TryMake)
        {
            NextState = SmtpSessionStates.WaitingForMail,

            // the content of a message has been transferred even when the message is not accepted,
            // the transaction is over and the client starts the next one with MAIL
            TransitionsAlways = true,
        };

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
        public override async Task<bool> ExecuteAsync(SmtpCommandContext context, CancellationToken cancellationToken)
        {
            var session = context.SessionContext;

            if (session.IsAuthenticationMissing)
            {
                // MAIL refuses such a client, but a command of the application can start a transaction as well
                await session.ReplyAsync(SmtpResponse.AuthenticationRequired, cancellationToken).ConfigureAwait(false);
                return false;
            }

            if (session.Transaction.To.Count == 0)
            {
                await session.ReplyAsync(SmtpResponse.NoValidRecipientsGiven, cancellationToken).ConfigureAwait(false);
                return false;
            }

            await session.ReplyAsync(new SmtpResponse(SmtpReplyCode.StartMailInput, "end with <CRLF>.<CRLF>"), cancellationToken).ConfigureAwait(false);

            // what the store does, e.g. a call of a database, is a part of this activity
            var activity = SmtpServerTelemetry.MessageStarted(session);

            try
            {
                return await ReceiveAsync(session, activity, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                SmtpServerTelemetry.MessageActivityEnded(activity);
            }
        }

        /// <summary>
        /// Passes the message to the store while the client sends it and answers the client when it has sent all of it.
        /// </summary>
        /// <param name="session">The context of the session.</param>
        /// <param name="activity">The activity of the message.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>true if the message has been answered with the reply of the store.</returns>
        static async Task<bool> ReceiveAsync(SmtpSessionContext session, Activity? activity, CancellationToken cancellationToken)
        {
            // the client has as much time for the next part of its message as for a command
            var message = new MessageStream(
                session.Pipe.Input,
                session.ServerOptions.MaxMessageSizeOptions,
                session.ServerOptions.AllowBareNewlines == false,
                session.ServerOptions.CommandWaitTimeout,
                session.TimeProvider,
                cancellationToken);

            SmtpResponse? response = null;
            Exception? failure = null;

            try
            {
                // the client is waiting for a reply, a store that does not return one is handled like any other failure of the store
                response = await session.Services.MessageStore.SaveAsync(session, session.Transaction, message, cancellationToken).ConfigureAwait(false)
                    ?? throw new InvalidOperationException("The message store did not return a response.");
            }
            catch (Exception exception) when (exception.IsCancellationOf(cancellationToken) == false)
            {
                failure = exception;
            }
            finally
            {
                // the store has nothing more to read, whatever it kept: also not with a read that it left behind
                await message.CloseAsync().ConfigureAwait(false);
            }

            if (failure is SmtpResponseException { IsQuitRequested: true } && message.Fault == null && message.Rejection == null)
            {
                // the store ends the session, what is left of the message is not read
                session.Telemetry.MessageEnded(session, activity, message.Size, ((SmtpResponseException)failure).Response, null);

                ExceptionDispatchInfo.Throw(failure);
            }

            // The client is answered when it has sent the complete message, whatever the store read of it. What the server finds
            // in the message decides: the store did not see a message that is not accepted to its end.
            await message.DrainAsync(cancellationToken).ConfigureAwait(false);

            if (message.IsConnectionClosed)
            {
                // nobody is there to be answered
                SmtpServerTelemetry.MessageNotReceived(activity, message.Size, message.Fault!);

                return false;
            }

            var notAccepted = message.Fault ?? message.Rejection;

            if (notAccepted != null)
            {
                // the message is too large (the session ends), the connection failed, or a line does not end with CRLF
                SmtpServerTelemetry.MessageNotReceived(activity, message.Size, notAccepted);

                ExceptionDispatchInfo.Throw(notAccepted);
            }

            if (failure is SmtpResponseException rejected)
            {
                // the store rejected the message with a reply of its own
                session.Telemetry.MessageEnded(session, activity, message.Size, rejected.Response, null);

                ExceptionDispatchInfo.Throw(failure);
            }

            if (response == null)
            {
                session.Telemetry.MessageEnded(session, activity, message.Size, SmtpResponse.TransactionFailed, failure);

                // the client is only told that the transaction failed, the application has to be able to find out why
                session.RaiseResponseException(new SmtpResponseException(SmtpResponse.TransactionFailed, failure!));

                await session.ReplyAsync(SmtpResponse.TransactionFailed, cancellationToken).ConfigureAwait(false);
                return false;
            }

            session.Telemetry.MessageEnded(session, activity, message.Size, response, null);

            await session.ReplyAsync(response, cancellationToken).ConfigureAwait(false);

            if ((int)response.ReplyCode < 400)
            {
                // a client that delivers messages is not one that only tries what the server answers
                session.MessageAccepted();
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

            command = commandFactory.CreateData();
            errorResponse = null;

            return true;
        }
    }
}
