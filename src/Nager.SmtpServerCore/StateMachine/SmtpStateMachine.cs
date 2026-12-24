using Nager.SmtpServerCore.Protocol;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Nager.SmtpServerCore.StateMachine
{
    /// <summary>
    /// Follows the state of a session: which commands the client may send next. The machine knows no command itself,
    /// each command says in its <see cref="SmtpCommandDefinition"/> in which states it is accepted and which state follows.
    /// </summary>
    internal sealed class SmtpStateMachine
    {
        readonly SmtpSessionContext _context;
        readonly SmtpCommandRegistry _commands;
        SmtpSessionStates _state = SmtpSessionStates.Initialized;
        SmtpCommandDefinition? _accepted;

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="context">The SMTP server session context.</param>
        internal SmtpStateMachine(SmtpSessionContext context)
        {
            _context = context;
            _commands = context.ServerOptions.CommandRegistry;
        }

        /// <summary>
        /// Gets the state of the session.
        /// </summary>
        internal SmtpSessionStates State => _state;

        /// <summary>
        /// Try to accept the command given the current state.
        /// </summary>
        /// <param name="command">The command to accept.</param>
        /// <param name="errorResponse">The error response to display if the command was not accepted.</param>
        /// <returns>true if the command could be accepted, false if not.</returns>
        public bool TryAccept(SmtpCommand command, [NotNullWhen(false)] out SmtpResponse? errorResponse)
        {
            var definition = _commands.Find(command.Name);

            if (definition == null || definition.IsAccepted(_state, _context) == false)
            {
                errorResponse = new SmtpResponse(SmtpReplyCode.SyntaxError, $"expected {string.Join("/", GetAcceptedCommands())}");

                return false;
            }

            _accepted = definition;
            errorResponse = null;

            return true;
        }

        /// <summary>
        /// Moves the session to the state that follows the command that has been accepted.
        /// </summary>
        /// <param name="succeeded">true if the command has been executed successfully, false if not.</param>
        public void Complete(bool succeeded)
        {
            var accepted = _accepted ?? throw new InvalidOperationException("No command has been accepted.");

            if (succeeded || accepted.TransitionsAlways)
            {
                _state = accepted.GetNextState(_state);
            }
        }

        List<string> GetAcceptedCommands()
        {
            var names = new List<string>();

            foreach (var definition in _commands.Definitions)
            {
                if (definition.IsAccepted(_state, _context))
                {
                    names.Add(definition.Name);
                }
            }

            return names;
        }
    }
}
