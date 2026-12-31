using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.StateMachine;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore
{
    internal sealed class SmtpSession
    {
        const string BufferKey = "SmtpSession:Buffer";
        static readonly TimeSpan FarewellTimeout = TimeSpan.FromSeconds(1);

        // A session that the server ends on its own is closed with 421. 221 is the reply to QUIT: a client that has just sent
        // a command, or the end of a message, would take it for the positive reply to that and consider the message as delivered.
        static readonly SmtpResponse SessionCancelled = new SmtpResponse(SmtpReplyCode.ServiceUnavailable, "The session has been cancelled.");
        static readonly SmtpResponse TooManyErrors = new SmtpResponse(SmtpReplyCode.ServiceUnavailable, "too many errors");
        internal static readonly SmtpResponse InputTimeout = new SmtpResponse(SmtpReplyCode.ServiceUnavailable, "Timeout while waiting for input.");

        readonly SmtpStateMachine _stateMachine;
        readonly SmtpSessionContext _context;
        SmtpParser? _parser;

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="context">The session context.</param>
        internal SmtpSession(SmtpSessionContext context)
        {
            _context = context;
            _stateMachine = new SmtpStateMachine(_context);
        }

        /// <summary>
        /// Handles the SMTP session.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task which performs the operation.</returns>
        internal async Task RunAsync(CancellationToken cancellationToken)
        {
            // a session that is cancelled is reported as cancelled, at whatever point
            cancellationToken.ThrowIfCancellationRequested();

            await OutputGreetingAsync(cancellationToken).ConfigureAwait(false);

            await ExecuteAsync(_context, cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Execute the command handler against the specified session context.
        /// </summary>
        /// <param name="context">The session context to execute the command handler against.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task which asynchronously performs the execution.</returns>
        async Task ExecuteAsync(SmtpSessionContext context, CancellationToken cancellationToken)
        {
            var retries = _context.ServerOptions.MaxRetryCount;

            while (retries-- > 0 && context.IsQuitRequested == false)
            {
                SmtpResponseException? rejection = null;

                try
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        // The session has been cancelled between two commands. It ends like a session that is cancelled a moment
                        // later, while it waits for the next command: the application is told about the farewell in both cases.
                        throw new SmtpResponseException(SessionCancelled, true);
                    }

                    var command = await ReadCommandAsync(context, cancellationToken).ConfigureAwait(false);

                    if (command == null)
                    {
                        return;
                    }

                    if (_stateMachine.TryAccept(command, out var errorResponse) == false)
                    {
                        throw new SmtpResponseException(errorResponse);
                    }

                    var succeeded = false;

                    try
                    {
                        succeeded = await ExecuteAsync(command, context, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        // a command can change the state although it failed, its definition says so
                        _stateMachine.Complete(succeeded);
                    }

                    retries = _context.ServerOptions.MaxRetryCount;
                }
                catch (SmtpResponseException responseException)
                {
                    // The reply is written below. An exception that is thrown in here passes by the handler for the cancellation
                    // of the session, and a session that is cancelled while its reply is written would be closed without a word.
                    rejection = responseException;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    // The session has been cancelled while it executed a command. A client that has said goodbye itself gets the
                    // reply to that, which is waiting to be sent: one farewell is enough.
                    if (context.IsQuitRequested)
                    {
                        await FlushFarewellAsync(context).ConfigureAwait(false);
                    }
                    else
                    {
                        await WriteFarewellAsync(context, SessionCancelled).ConfigureAwait(false);
                    }

                    // the session is reported as cancelled, whether the client has been told or not
                    throw;
                }

                if (rejection != null)
                {
                    await ReplyAsync(context, rejection, retries, cancellationToken).ConfigureAwait(false);
                }

                if (context.HasTooManyErrors && context.IsQuitRequested == false)
                {
                    // a client that is not counted, e.g. one of a trusted network, cannot fill the log with this either: it is trusted
                    var unreported = 0;
                    var report = context.Client?.ReportTooManyErrors(out unreported) ?? true;

                    context.Telemetry.TooManyErrors(context, report, unreported);

                    // The client goes on although the server refuses what it sends. Not 221: a client that already sent its next
                    // command would take that for the positive reply to it.
                    await ReplyAsync(context, new SmtpResponseException(TooManyErrors, true), retries, cancellationToken).ConfigureAwait(false);
                }
            }
        }

        /// <summary>
        /// Tells the client that its command has not been executed, or that its session ends.
        /// </summary>
        /// <param name="context">The session context.</param>
        /// <param name="exception">The exception with the reply.</param>
        /// <param name="retries">The number of commands that the client may still get wrong.</param>
        /// <param name="cancellationToken">The cancellation token of the session.</param>
        /// <returns>A task that completes when the client has been told.</returns>
        static async Task ReplyAsync(SmtpSessionContext context, SmtpResponseException exception, int retries, CancellationToken cancellationToken)
        {
            context.RaiseResponseException(exception);

            var response = exception.IsQuitRequested ? exception.Response : CreateErrorResponse(exception.Response, retries);

            try
            {
                await context.ReplyAsync(response, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                // The session has been cancelled, while it waited for the client or just now, and nothing can be written with its
                // token any more. The reply is waiting to be sent. It is the farewell when the session ends with it, otherwise
                // the client is told that the session does not go on.
                if (exception.IsQuitRequested)
                {
                    await FlushFarewellAsync(context).ConfigureAwait(false);
                }
                else
                {
                    await WriteFarewellAsync(context, SessionCancelled).ConfigureAwait(false);
                }

                throw;
            }

            if (exception.IsQuitRequested)
            {
                // a session that has been cancelled is reported as cancelled, also when its connection took the reply without looking at the token
                cancellationToken.ThrowIfCancellationRequested();

                context.IsQuitRequested = true;
            }
        }

        /// <summary>
        /// Tells the client that its session ends, although the token of the session has been cancelled.
        /// </summary>
        /// <param name="context">The session context.</param>
        /// <param name="response">The last reply of the session.</param>
        /// <returns>A task that completes when the reply has been written or the client did not read it in time.</returns>
        internal static Task WriteFarewellAsync(SmtpSessionContext context, SmtpResponse response)
        {
            try
            {
                context.Pipe.Output.WriteReply(response);
            }
            catch (Exception)
            {
                // nothing can be written to the connection any more, the session ends as it would have ended with the farewell
                return Task.CompletedTask;
            }

            return FlushFarewellAsync(context);
        }

        /// <summary>
        /// Sends what is waiting to be sent, although the token of the session has been cancelled.
        /// </summary>
        /// <param name="context">The session context.</param>
        /// <returns>A task that completes when the client has what the server wrote, or did not read it in time.</returns>
        static async Task FlushFarewellAsync(SmtpSessionContext context)
        {
            // the client gets a moment to receive the farewell, a client that does not read what the server sends must not keep the session alive
            using var farewellTimeout = new CancellationTokenSource(FarewellTimeout, context.TimeProvider);

            try
            {
                await context.Pipe.Output.FlushReplyAsync(farewellTimeout.Token).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // The client does not read, or it is gone: the farewell is a courtesy. How the session ended has been decided
                // before, a session that has been cancelled is not turned into one that failed.
            }
        }

        async ValueTask<SmtpCommand?> ReadCommandAsync(SmtpSessionContext context, CancellationToken cancellationToken)
        {
            var timeout = new CancellationTokenSource(context.ServerOptions.CommandWaitTimeout, context.TimeProvider);

            var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);

            try
            {
                // the services of the session are not created before the session runs
                var parser = _parser ??= new SmtpParser(context.Services.CommandFactory, context.ServerOptions.CommandRegistry);

                SmtpCommand? command = null;

                await context.Pipe.Input.ReadLineAsync(
                    buffer =>
                    {
                        if (parser.TryMake(ref buffer, out command, out var errorResponse) == false)
                        {
                            var properties = new Dictionary<string, object>()
                            {
                                { BufferKey, buffer.ToArray() }
                            };

                            throw new SmtpResponseException(errorResponse, false, properties);
                        }

                        return Task.CompletedTask;
                    },
                    context.ServerOptions.MaxLineLength,
                    cancellationTokenSource.Token).ConfigureAwait(false);

                return command;
            }
            catch (OperationCanceledException)
            {
                if (timeout.IsCancellationRequested)
                {
                    throw new SmtpResponseException(InputTimeout, true);
                }

                throw new SmtpResponseException(SessionCancelled, true);
            }
            finally
            {
                timeout.Dispose();
                cancellationTokenSource.Dispose();
            }
        }

        /// <summary>
        /// Create an error response.
        /// </summary>
        /// <param name="response">The original response to wrap with the error message information.</param>
        /// <param name="retries">The number of retries remaining before the session is terminated.</param>
        /// <returns>The response that wraps the original response with the additional error information.</returns>
        static SmtpResponse CreateErrorResponse(SmtpResponse response, int retries)
        {
            return new SmtpResponse(response.ReplyCode, $"{response.Message}, {retries} retry(ies) remaining.");
        }

        /// <summary>
        /// Execute the command.
        /// </summary>
        /// <param name="command">The command to execute.</param>
        /// <param name="context">The execution context to operate on.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task which asynchronously performs the execution.</returns>
        static async Task<bool> ExecuteAsync(SmtpCommand command, SmtpSessionContext context, CancellationToken cancellationToken)
        {
            context.RaiseCommandExecuting(command);

            var result = await command.ExecuteAsync(context.CommandContext, cancellationToken).ConfigureAwait(false);

            context.RaiseCommandExecuted(command);

            return result;
        }

        /// <summary>
        /// Output the greeting.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task which performs the operation.</returns>
        ValueTask<FlushResult> OutputGreetingAsync(CancellationToken cancellationToken)
        {
            if (_context.ServerOptions.CustomSmtpGreeting is null)
            {
                // the version of the library is not part of the greeting, it tells an attacker which known weaknesses to try
                _context.Pipe.Output.WriteLine($"220 {_context.ServerOptions.ServerName} ESMTP ready");
            }
            else
            {
                _context.Pipe.Output.WriteLine(_context.ServerOptions.CustomSmtpGreeting(_context));
            }

            return _context.Pipe.Output.FlushReplyAsync(cancellationToken);
        }
    }
}
