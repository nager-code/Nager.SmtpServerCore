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
            if (cancellationToken.IsCancellationRequested)
            {
                return;
            }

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

            while (retries-- > 0 && context.IsQuitRequested == false && cancellationToken.IsCancellationRequested == false)
            {
                try
                {
                    var command = await ReadCommandAsync(context, cancellationToken).ConfigureAwait(false);

                    if (command == null)
                    {
                        return;
                    }

                    if (_stateMachine.TryAccept(command, out var errorResponse) == false)
                    {
                        throw new SmtpResponseException(errorResponse);
                    }

                    var transition = false;

                    try
                    {
                        transition = await ExecuteAsync(command, context, cancellationToken).ConfigureAwait(false);
                    }
                    finally
                    {
                        // the content of a message has been transferred even when the message is not accepted,
                        // the transaction is over and the client starts the next one with MAIL
                        if (transition || command is DataCommand)
                        {
                            _stateMachine.Transition(context);
                        }
                    }

                    retries = _context.ServerOptions.MaxRetryCount;
                }
                catch (SmtpResponseException responseException) when (responseException.IsQuitRequested)
                {
                    context.RaiseResponseException(responseException);

                    await context.Pipe.Output.WriteReplyAsync(responseException.Response, cancellationToken).ConfigureAwait(false);

                    context.IsQuitRequested = true;
                }
                catch (SmtpResponseException responseException)
                {
                    context.RaiseResponseException(responseException);

                    var response = CreateErrorResponse(responseException.Response, retries);

                    await context.Pipe.Output.WriteReplyAsync(response, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // the client gets a moment to receive the farewell, a client that does not read what the server sends must not keep the session alive
                    using var farewellTimeout = new CancellationTokenSource(FarewellTimeout, context.TimeProvider);

                    try
                    {
                        await context.Pipe.Output.WriteReplyAsync(new SmtpResponse(SmtpReplyCode.ServiceClosingTransmissionChannel, "The session has been cancelled."), farewellTimeout.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                    }
                }
            }
        }

        async ValueTask<SmtpCommand?> ReadCommandAsync(SmtpSessionContext context, CancellationToken cancellationToken)
        {
            var timeout = new CancellationTokenSource(context.ServerOptions.CommandWaitTimeout, context.TimeProvider);

            var cancellationTokenSource = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);

            try
            {
                // the services of the session are not created before the session runs
                var parser = _parser ??= new SmtpParser(context.Services.CommandFactory);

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
                    context.ServerOptions.MaxMessageSizeOptions,
                    context.ServerOptions.MaxLineLength,
                    cancellationTokenSource.Token).ConfigureAwait(false);

                return command;
            }
            catch (OperationCanceledException)
            {
                if (timeout.IsCancellationRequested)
                {
                    throw new SmtpResponseException(new SmtpResponse(SmtpReplyCode.ServiceClosingTransmissionChannel, "Timeout while waiting for input."), true);
                }

                throw new SmtpResponseException(new SmtpResponse(SmtpReplyCode.ServiceClosingTransmissionChannel, "The session has been cancelled."), true);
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

            var result = await command.ExecuteAsync(context, cancellationToken).ConfigureAwait(false);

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

            return _context.Pipe.Output.FlushAsync(cancellationToken);
        }
    }
}
