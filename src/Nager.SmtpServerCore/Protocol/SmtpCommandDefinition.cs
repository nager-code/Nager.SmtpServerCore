using System;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Nager.SmtpServerCore.Protocol
{
    /// <summary>
    /// Reads the parameters of a command and creates the command.
    /// </summary>
    /// <param name="parameters">What follows the name of the command on its line, without the whitespace around it. It contains no control characters.</param>
    /// <param name="command">The command that has been created.</param>
    /// <param name="errorResponse">The reply for the client if the parameters are not valid, <c>501 syntax error</c> if it is left null.</param>
    /// <returns>true if the command has been created, false if the parameters are not valid.</returns>
    public delegate bool SmtpCommandParser(ReadOnlySpan<byte> parameters, [NotNullWhen(true)] out SmtpCommand? command, out SmtpResponse? errorResponse);

    /// <summary>
    /// Everything the server has to know about a command to accept it: its name, how its parameters are read
    /// and in which states of a session it is allowed.
    /// </summary>
    /// <remarks>
    /// The commands of the server are defined the same way, each next to its command. A command of the application is added with
    /// <see cref="SmtpServerOptionsBuilder.Command(SmtpCommandDefinition)"/>.
    /// </remarks>
    public sealed class SmtpCommandDefinition
    {
        /// <summary>
        /// Reads a command of the server from its line, the position is behind the name of the command.
        /// </summary>
        internal delegate bool LineParser(
            ReadOnlySpan<byte> line,
            int position,
            ISmtpCommandFactory commandFactory,
            [NotNullWhen(true)] out SmtpCommand? command,
            [NotNullWhen(false)] out SmtpResponse? errorResponse);

        readonly LineParser _parser;
        readonly byte[] _name;
        readonly SmtpSessionStates? _nextState;
        readonly string? _ehloKeyword;

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="name">The name of the command, e.g. VRFY. The case of the letters is not significant.</param>
        /// <param name="states">The states of a session that the command is accepted in.</param>
        /// <param name="parser">Reads the parameters of the command and creates it.</param>
        public SmtpCommandDefinition(string name, SmtpSessionStates states, SmtpCommandParser parser)
            : this(name, states, Adapt(name, parser))
        {
        }

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="name">The name of the command, e.g. VRFY. The case of the letters is not significant.</param>
        /// <param name="states">The states of a session that the command is accepted in.</param>
        /// <param name="factory">Creates the command from the text that follows its name, without the whitespace around it.
        /// The client gets <c>501 syntax error</c> if it returns null.</param>
        public SmtpCommandDefinition(string name, SmtpSessionStates states, Func<string, SmtpCommand?> factory)
            : this(name, states, Adapt(name, factory))
        {
        }

        internal SmtpCommandDefinition(string name, SmtpSessionStates states, LineParser parser)
        {
            ArgumentNullException.ThrowIfNull(name);

            if (IsName(name) == false)
            {
                throw new ArgumentException($"'{name}' is not the name of a command. A name starts with a letter and consists of letters, digits and hyphens.", nameof(name));
            }

            if (states == SmtpSessionStates.None || (states & ~SmtpSessionStates.Any) != 0)
            {
                throw new ArgumentOutOfRangeException(nameof(states), states, "A command is accepted in at least one state of a session.");
            }

            Name = name;
            States = states;
            _name = Encoding.ASCII.GetBytes(name);
            _parser = parser;
        }

        /// <summary>
        /// Gets the name of the command.
        /// </summary>
        public string Name { get; }

        /// <summary>
        /// Gets the states of a session that the command is accepted in.
        /// </summary>
        public SmtpSessionStates States { get; }

        /// <summary>
        /// Gets the state of the session after the command has been executed successfully, null if the state stays the same.
        /// </summary>
        /// <exception cref="ArgumentOutOfRangeException">The value is not a single state.</exception>
        public SmtpSessionStates? NextState
        {
            get => _nextState;
            init
            {
                if (value is not (null or SmtpSessionStates.Initialized or SmtpSessionStates.WaitingForMail or SmtpSessionStates.WithinTransaction or SmtpSessionStates.CanAcceptData))
                {
                    throw new ArgumentOutOfRangeException(nameof(value), value, "A session is in one state.");
                }

                _nextState = value;
            }
        }

        /// <summary>
        /// Gets a condition for the command in addition to the state, e.g. that the connection is encrypted or that the client is authenticated.
        /// A command that is not accepted is answered like a command in the wrong state. null if there is none.
        /// </summary>
        public Func<ISessionContext, bool>? CanExecute { get; init; }

        /// <summary>
        /// Gets the line that announces the command in the reply to EHLO, e.g. <c>CHUNKING</c> for the command BDAT. null if the command
        /// is not an extension that is announced.
        /// </summary>
        /// <exception cref="ArgumentException">The value is empty or contains a character that cannot be part of a reply.</exception>
        public string? EhloKeyword
        {
            get => _ehloKeyword;
            init
            {
                if (value != null && IsEhloKeyword(value) == false)
                {
                    throw new ArgumentException($"'{value}' cannot be announced in the reply to EHLO, a keyword consists of visible ASCII characters and spaces.", nameof(value));
                }

                _ehloKeyword = value;
            }
        }

        /// <summary>
        /// The state after the command, for a command whose next state depends on the state that it has been accepted in.
        /// </summary>
        internal Func<SmtpSessionStates, SmtpSessionStates>? Transition { get; init; }

        /// <summary>
        /// The session changes its state whether the command has been successful or not.
        /// </summary>
        internal bool TransitionsAlways { get; init; }

        /// <summary>
        /// Returns a value indicating whether the text is the name of the command, the case of the letters is not significant.
        /// </summary>
        /// <param name="name">The first word of a line.</param>
        /// <returns>true if the text is the name of the command, false if not.</returns>
        internal bool IsNamed(ReadOnlySpan<byte> name)
        {
            // a digit or a hyphen of the name could only be taken for a control character, and a line with one never gets here
            return SmtpSyntax.IsWord(name, _name);
        }

        /// <summary>
        /// Reads the command from its line.
        /// </summary>
        /// <param name="line">The line of the command.</param>
        /// <param name="position">The position behind the name of the command.</param>
        /// <param name="commandFactory">The factory that creates the commands of the server.</param>
        /// <param name="command">The command that has been created.</param>
        /// <param name="errorResponse">The reply for the client if the command is not valid.</param>
        /// <returns>true if the command has been created, false if not.</returns>
        internal bool TryMake(
            ReadOnlySpan<byte> line,
            int position,
            ISmtpCommandFactory commandFactory,
            [NotNullWhen(true)] out SmtpCommand? command,
            [NotNullWhen(false)] out SmtpResponse? errorResponse)
        {
            return _parser(line, position, commandFactory, out command, out errorResponse);
        }

        /// <summary>
        /// Returns a value indicating whether the command is accepted in the state of the session.
        /// </summary>
        /// <param name="state">The state of the session.</param>
        /// <param name="context">The session.</param>
        /// <returns>true if the command can be executed, false if not.</returns>
        internal bool IsAccepted(SmtpSessionStates state, ISessionContext context)
        {
            return (States & state) != 0 && (CanExecute == null || CanExecute(context));
        }

        /// <summary>
        /// Returns the state of the session after the command.
        /// </summary>
        /// <param name="state">The state that the command has been accepted in.</param>
        /// <returns>The next state.</returns>
        internal SmtpSessionStates GetNextState(SmtpSessionStates state)
        {
            return Transition?.Invoke(state) ?? _nextState ?? state;
        }

        static LineParser Adapt(string name, SmtpCommandParser parser)
        {
            ArgumentNullException.ThrowIfNull(parser);

            return (ReadOnlySpan<byte> line, int position, ISmtpCommandFactory commandFactory, [NotNullWhen(true)] out SmtpCommand? command, [NotNullWhen(false)] out SmtpResponse? errorResponse) =>
            {
                if (parser(SmtpSyntax.Trim(line.Slice(position)), out command, out errorResponse) && command != null)
                {
                    EnsureName(name, command);
                    errorResponse = null;

                    return true;
                }

                command = null;
                errorResponse ??= SmtpResponse.SyntaxError;

                return false;
            };
        }

        static LineParser Adapt(string name, Func<string, SmtpCommand?> factory)
        {
            ArgumentNullException.ThrowIfNull(factory);

            return (ReadOnlySpan<byte> line, int position, ISmtpCommandFactory commandFactory, [NotNullWhen(true)] out SmtpCommand? command, [NotNullWhen(false)] out SmtpResponse? errorResponse) =>
            {
                command = factory(Encoding.UTF8.GetString(SmtpSyntax.Trim(line.Slice(position))));

                if (command == null)
                {
                    errorResponse = SmtpResponse.SyntaxError;

                    return false;
                }

                EnsureName(name, command);
                errorResponse = null;

                return true;
            };
        }

        /// <summary>
        /// The state machine finds the definition of a command by the name of the command. A command with another name would be
        /// rejected in every state, with a reply that tells the client to send the command that it has just sent.
        /// </summary>
        static void EnsureName(string name, SmtpCommand command)
        {
            if (string.Equals(command.Name, name, StringComparison.OrdinalIgnoreCase) == false)
            {
                throw new InvalidOperationException($"The definition of the command {name} created a command with the name {command.Name}.");
            }
        }

        static bool IsName(string name)
        {
            if (name.Length is 0 or > 64 || char.IsAsciiLetter(name[0]) == false)
            {
                return false;
            }

            foreach (var character in name)
            {
                if (char.IsAsciiLetterOrDigit(character) == false && character != '-')
                {
                    return false;
                }
            }

            return true;
        }

        static bool IsEhloKeyword(string keyword)
        {
            if (keyword.Length == 0 || keyword[0] == ' ')
            {
                return false;
            }

            foreach (var character in keyword)
            {
                // a line break would start a line of the reply that the server has not written
                if (character is < ' ' or > '~')
                {
                    return false;
                }
            }

            return true;
        }
    }
}
