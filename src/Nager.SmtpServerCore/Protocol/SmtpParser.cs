using Nager.SmtpServerCore.Authentication;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Nager.SmtpServerCore.Protocol
{
    /// <summary>
    /// Reads a command from its line. The parser checks what is the same for every command and finds the command by its name,
    /// the parameters are read by the command itself (<see cref="SmtpCommandDefinition"/>).
    /// </summary>
    public sealed class SmtpParser
    {
        static readonly SmtpResponse UnrecognizedCommand = new SmtpResponse(SmtpReplyCode.CommandNotImplemented, "Unrecognized command");
        static readonly SmtpResponse ControlCharacterNotAllowed = new SmtpResponse(SmtpReplyCode.SyntaxError, "a command must not contain control characters");

        readonly ISmtpCommandFactory _smtpCommandFactory;
        readonly SmtpCommandRegistry _commands;

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="smtpCommandFactory">The SMTP command factory.</param>
        public SmtpParser(ISmtpCommandFactory smtpCommandFactory)
            : this(smtpCommandFactory, SmtpCommandRegistry.Default)
        {
        }

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="smtpCommandFactory">The SMTP command factory.</param>
        /// <param name="commands">The commands that the application adds to the commands of SMTP.</param>
        /// <exception cref="ArgumentException">A command has the name of another command.</exception>
        public SmtpParser(ISmtpCommandFactory smtpCommandFactory, IEnumerable<SmtpCommandDefinition> commands)
            : this(smtpCommandFactory, new SmtpCommandRegistry([.. commands ?? throw new ArgumentNullException(nameof(commands))], [AuthenticationMechanism.Plain, AuthenticationMechanism.Login]))
        {
        }

        internal SmtpParser(ISmtpCommandFactory smtpCommandFactory, SmtpCommandRegistry commands)
        {
            ArgumentNullException.ThrowIfNull(smtpCommandFactory);

            _smtpCommandFactory = smtpCommandFactory;
            _commands = commands;
        }

        /// <summary>
        /// Make a command from the buffer.
        /// </summary>
        /// <param name="buffer">The buffer to read the command from.</param>
        /// <param name="command">The command that is defined within the token enumerator.</param>
        /// <param name="errorResponse">The error that indicates why the command could not be made.</param>
        /// <returns>Returns true if a command could be made, false if not.</returns>
        public bool TryMake(ref ReadOnlySequence<byte> buffer, [NotNullWhen(true)] out SmtpCommand? command, [NotNullWhen(false)] out SmtpResponse? errorResponse)
        {
            if (buffer.IsSingleSegment)
            {
                return TryMake(buffer.FirstSpan, out command, out errorResponse);
            }

            // the rules read one block of memory, a line that has been received in several blocks is copied
            var length = checked((int)buffer.Length);
            var line = ArrayPool<byte>.Shared.Rent(length);

            try
            {
                buffer.CopyTo(line);

                return TryMake(line.AsSpan(0, length), out command, out errorResponse);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(line);
            }
        }

        bool TryMake(ReadOnlySpan<byte> line, [NotNullWhen(true)] out SmtpCommand? command, [NotNullWhen(false)] out SmtpResponse? errorResponse)
        {
            // a line ends with CRLF only, a single CR or LF must not smuggle a second command into the line
            if (ContainsControlCharacter(line))
            {
                command = null;
                errorResponse = ControlCharacterNotAllowed;

                return false;
            }

            // the name of the command ends at the first whitespace
            var position = 0;
            var definition = _commands.Find(SmtpSyntax.ReadToWhiteSpace(line, ref position));

            if (definition == null)
            {
                command = null;
                errorResponse = UnrecognizedCommand;

                return false;
            }

            return definition.TryMake(line, position, _smtpCommandFactory, out command, out errorResponse);
        }

        static bool ContainsControlCharacter(ReadOnlySpan<byte> line)
        {
            foreach (var value in line)
            {
                // the tab is tolerated as whitespace
                if ((value < 32 && value != 9) || value == 127)
                {
                    return true;
                }
            }

            return false;
        }
    }
}
