using Nager.SmtpServerCore.Authentication;
using System;
using System.Collections.Generic;

namespace Nager.SmtpServerCore.Protocol
{
    /// <summary>
    /// The commands of a server: the commands of SMTP and the commands that the application has added.
    /// The parser and the state machine look a command up here, neither of them knows a command by itself.
    /// </summary>
    internal sealed class SmtpCommandRegistry
    {
        /// <summary>
        /// The commands of SMTP without a command of an application.
        /// </summary>
        internal static readonly SmtpCommandRegistry Default = new SmtpCommandRegistry([], [AuthenticationMechanism.Plain, AuthenticationMechanism.Login]);

        readonly SmtpCommandDefinition[] _definitions;
        readonly SmtpCommandDefinition[] _byFrequency;
        readonly Dictionary<string, SmtpCommandDefinition> _byName;

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="custom">The commands that the application has added.</param>
        /// <param name="mechanisms">The authentication mechanisms that the server offers.</param>
        /// <exception cref="ArgumentException">A command has the name of another command.</exception>
        internal SmtpCommandRegistry(IReadOnlyCollection<SmtpCommandDefinition> custom, IReadOnlyList<AuthenticationMechanism> mechanisms)
        {
            // AUTH reads the name of a mechanism, the server tells a client at once that it does not have the one it named
            var auth = AuthCommand.CreateDefinition(mechanisms);

            // the order in which the commands are named to a client that sent a command at the wrong time
            _definitions =
            [
                NoopCommand.Definition,
                RsetCommand.Definition,
                QuitCommand.Definition,
                StartTlsCommand.Definition,
                auth,
                HeloCommand.Definition,
                EhloCommand.Definition,
                MailCommand.Definition,
                RcptCommand.Definition,
                DataCommand.Definition,
                .. custom,
            ];

            // the order in which a line is compared with the names, the commands of a usual session come first
            _byFrequency =
            [
                EhloCommand.Definition,
                HeloCommand.Definition,
                MailCommand.Definition,
                RcptCommand.Definition,
                DataCommand.Definition,
                QuitCommand.Definition,
                RsetCommand.Definition,
                NoopCommand.Definition,
                StartTlsCommand.Definition,
                auth,
                .. custom,
            ];

            _byName = new Dictionary<string, SmtpCommandDefinition>(StringComparer.OrdinalIgnoreCase);

            foreach (var definition in _definitions)
            {
                ArgumentNullException.ThrowIfNull(definition);

                if (_byName.TryAdd(definition.Name, definition) == false)
                {
                    throw new ArgumentException($"The command {definition.Name} is defined twice. A command of the server is replaced with an {nameof(ISmtpCommandFactory)}.");
                }
            }
        }

        /// <summary>
        /// Gets the commands in the order in which they are named to a client.
        /// </summary>
        internal IReadOnlyList<SmtpCommandDefinition> Definitions => _definitions;

        /// <summary>
        /// Returns the command with the name, the case of the letters is not significant.
        /// </summary>
        /// <param name="name">The first word of a line.</param>
        /// <returns>The definition of the command, null if there is no command with the name.</returns>
        internal SmtpCommandDefinition? Find(ReadOnlySpan<byte> name)
        {
            foreach (var definition in _byFrequency)
            {
                if (definition.IsNamed(name))
                {
                    return definition;
                }
            }

            return null;
        }

        /// <summary>
        /// Returns the command with the name, the case of the letters is not significant.
        /// </summary>
        /// <param name="name">The name of a command.</param>
        /// <returns>The definition of the command, null if there is no command with the name.</returns>
        internal SmtpCommandDefinition? Find(string name)
        {
            return _byName.GetValueOrDefault(name);
        }
    }
}
