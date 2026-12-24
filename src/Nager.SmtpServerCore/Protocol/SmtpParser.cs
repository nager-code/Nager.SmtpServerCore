using System;
using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Nager.SmtpServerCore.Protocol
{
    /// <summary>
    /// Smtp Parser
    /// </summary>
    public sealed class SmtpParser
    {
        static readonly SmtpResponse UnrecognizedCommand = new SmtpResponse(SmtpReplyCode.CommandNotImplemented, "Unrecognized command");
        static readonly SmtpResponse ControlCharacterNotAllowed = new SmtpResponse(SmtpReplyCode.SyntaxError, "a command must not contain control characters");
        static readonly SmtpResponse InvalidParameters = new SmtpResponse(SmtpReplyCode.SyntaxError, "invalid parameters");
        static readonly SmtpResponse MissingFrom = new SmtpResponse(SmtpReplyCode.SyntaxError, "missing the FROM:");
        static readonly SmtpResponse MissingTo = new SmtpResponse(SmtpReplyCode.SyntaxError, "missing the TO:");
        static readonly SmtpResponse InvalidSender = new SmtpResponse(SmtpReplyCode.SyntaxError, "the address of the sender is not valid");
        static readonly SmtpResponse UnrecognizedAuthenticationType = new SmtpResponse(SmtpReplyCode.CommandParameterNotImplemented, "unrecognized authentication type");

        readonly ISmtpCommandFactory _smtpCommandFactory;

        /// <summary>
        /// Smtp Parser
        /// </summary>
        /// <param name="smtpCommandFactory">The factory that creates the commands.</param>
        public SmtpParser(ISmtpCommandFactory smtpCommandFactory)
        {
            _smtpCommandFactory = smtpCommandFactory;
        }

        /// <summary>
        /// Make a command from the buffer.
        /// </summary>
        /// <param name="buffer">The line that has been received, without the CRLF at its end.</param>
        /// <param name="command">The command that is defined within the buffer.</param>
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
            var name = SmtpSyntax.ReadToWhiteSpace(line, ref position);

            if (SmtpSyntax.IsWord(name, "EHLO"u8))
            {
                return TryMakeEhlo(line, position, out command, out errorResponse);
            }

            if (SmtpSyntax.IsWord(name, "HELO"u8))
            {
                return TryMakeHelo(line, position, out command, out errorResponse);
            }

            if (SmtpSyntax.IsWord(name, "MAIL"u8))
            {
                return TryMakeMail(line, position, out command, out errorResponse);
            }

            if (SmtpSyntax.IsWord(name, "RCPT"u8))
            {
                return TryMakeRcpt(line, position, out command, out errorResponse);
            }

            if (SmtpSyntax.IsWord(name, "DATA"u8))
            {
                return TryMakeData(line, position, out command, out errorResponse);
            }

            if (SmtpSyntax.IsWord(name, "QUIT"u8))
            {
                return TryMakeQuit(line, position, out command, out errorResponse);
            }

            if (SmtpSyntax.IsWord(name, "RSET"u8))
            {
                return TryMakeRset(line, position, out command, out errorResponse);
            }

            if (SmtpSyntax.IsWord(name, "NOOP"u8))
            {
                return TryMakeNoop(out command, out errorResponse);
            }

            if (SmtpSyntax.IsWord(name, "STARTTLS"u8))
            {
                return TryMakeStartTls(line, position, out command, out errorResponse);
            }

            if (SmtpSyntax.IsWord(name, "AUTH"u8))
            {
                return TryMakeAuth(line, position, out command, out errorResponse);
            }

            command = null;
            errorResponse = UnrecognizedCommand;

            return false;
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

        /// <summary>
        /// Make a HELO command: "HELO" SP Domain
        /// </summary>
        bool TryMakeHelo(ReadOnlySpan<byte> line, int position, [NotNullWhen(true)] out SmtpCommand? command, [NotNullWhen(false)] out SmtpResponse? errorResponse)
        {
            // according to RFC5321 the HELO command should only accept the Domain
            // and not the address literal, however some mail clients will send the
            // address literal and there is no harm in accepting it
            if (TryReadDomainOrAddress(line, position, false, out var domainOrAddress) == false)
            {
                command = null;
                errorResponse = SmtpResponse.SyntaxError;

                return false;
            }

            command = _smtpCommandFactory.CreateHelo(domainOrAddress);
            errorResponse = null;

            return true;
        }

        /// <summary>
        /// Make an EHLO command: "EHLO" SP ( Domain / address-literal )
        /// </summary>
        bool TryMakeEhlo(ReadOnlySpan<byte> line, int position, [NotNullWhen(true)] out SmtpCommand? command, [NotNullWhen(false)] out SmtpResponse? errorResponse)
        {
            if (TryReadDomainOrAddress(line, position, true, out var domainOrAddress) == false)
            {
                command = null;
                errorResponse = SmtpResponse.SyntaxError;

                return false;
            }

            command = _smtpCommandFactory.CreateEhlo(domainOrAddress);
            errorResponse = null;

            return true;
        }

        /// <summary>
        /// Reads the name the client gives itself.
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <param name="removeBrackets">true to return an address literal without its brackets.</param>
        /// <param name="domainOrAddress">The domain or the address that has been read.</param>
        /// <returns>true if a domain or an address has been read, false if not.</returns>
        static bool TryReadDomainOrAddress(ReadOnlySpan<byte> line, int position, bool removeBrackets, [NotNullWhen(true)] out string? domainOrAddress)
        {
            SmtpSyntax.SkipWhiteSpace(line, ref position);

            var start = position;

            // what follows the valid part of the name is ignored, a client whose host name is not a valid domain
            // (e.g. one with an underscore) can introduce itself and send its message
            if (SmtpSyntax.TryReadDomain(line, ref position))
            {
                domainOrAddress = Encoding.ASCII.GetString(line.Slice(start, position - start));

                return true;
            }

            if (SmtpSyntax.TryReadAddressLiteral(line, ref position))
            {
                var address = line.Slice(start, position - start);

                domainOrAddress = Encoding.ASCII.GetString(removeBrackets ? address.Slice(1, address.Length - 2) : address);

                return true;
            }

            domainOrAddress = null;

            return false;
        }

        /// <summary>
        /// Make a MAIL command: "MAIL FROM:" Reverse-path [SP Mail-parameters]
        /// </summary>
        bool TryMakeMail(ReadOnlySpan<byte> line, int position, [NotNullWhen(true)] out SmtpCommand? command, [NotNullWhen(false)] out SmtpResponse? errorResponse)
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

            if (SmtpSyntax.TryReadReversePath(line, ref position, out var mailbox) == false)
            {
                errorResponse = InvalidSender;

                return false;
            }

            // the optional (ESMTP) parameters
            if (SmtpSyntax.TryReadParameters(line, ref position, out var parameters) == false)
            {
                errorResponse = InvalidParameters;

                return false;
            }

            command = _smtpCommandFactory.CreateMail(mailbox, parameters);
            errorResponse = null;

            return true;
        }

        /// <summary>
        /// Make a RCPT command: "RCPT TO:" ( "&lt;Postmaster&gt;" / Forward-path ) [SP Rcpt-parameters]
        /// </summary>
        bool TryMakeRcpt(ReadOnlySpan<byte> line, int position, [NotNullWhen(true)] out SmtpCommand? command, [NotNullWhen(false)] out SmtpResponse? errorResponse)
        {
            command = null;

            SmtpSyntax.SkipWhiteSpace(line, ref position);

            if (SmtpSyntax.TryReadWord(line, ref position, "TO"u8) == false || position >= line.Length || line[position] != ':')
            {
                errorResponse = MissingTo;

                return false;
            }

            position++;

            // according to the spec, whitespace isnt allowed here anyway
            SmtpSyntax.SkipWhiteSpace(line, ref position);

            if (SmtpSyntax.TryReadPath(line, ref position, out var mailbox) == false && SmtpSyntax.TryReadPostmasterPath(line, ref position, out mailbox) == false)
            {
                errorResponse = SmtpResponse.SyntaxError;

                return false;
            }

            // no extension with a parameter for RCPT is supported, the parameters are ignored but they have to be well formed
            if (SmtpSyntax.TryReadParameters(line, ref position, out _) == false)
            {
                errorResponse = InvalidParameters;

                return false;
            }

            command = _smtpCommandFactory.CreateRcpt(mailbox);
            errorResponse = null;

            return true;
        }

        /// <summary>
        /// Make a DATA command.
        /// </summary>
        bool TryMakeData(ReadOnlySpan<byte> line, int position, [NotNullWhen(true)] out SmtpCommand? command, [NotNullWhen(false)] out SmtpResponse? errorResponse)
        {
            if (HasNoParameter(line, position, out errorResponse) == false)
            {
                command = null;

                return false;
            }

            command = _smtpCommandFactory.CreateData();

            return true;
        }

        /// <summary>
        /// Make a QUIT command.
        /// </summary>
        bool TryMakeQuit(ReadOnlySpan<byte> line, int position, [NotNullWhen(true)] out SmtpCommand? command, [NotNullWhen(false)] out SmtpResponse? errorResponse)
        {
            if (HasNoParameter(line, position, out errorResponse) == false)
            {
                command = null;

                return false;
            }

            command = _smtpCommandFactory.CreateQuit();

            return true;
        }

        /// <summary>
        /// Make a RSET command.
        /// </summary>
        bool TryMakeRset(ReadOnlySpan<byte> line, int position, [NotNullWhen(true)] out SmtpCommand? command, [NotNullWhen(false)] out SmtpResponse? errorResponse)
        {
            if (HasNoParameter(line, position, out errorResponse) == false)
            {
                command = null;

                return false;
            }

            command = _smtpCommandFactory.CreateRset();

            return true;
        }

        /// <summary>
        /// Make a STARTTLS command.
        /// </summary>
        bool TryMakeStartTls(ReadOnlySpan<byte> line, int position, [NotNullWhen(true)] out SmtpCommand? command, [NotNullWhen(false)] out SmtpResponse? errorResponse)
        {
            if (HasNoParameter(line, position, out errorResponse) == false)
            {
                command = null;

                return false;
            }

            command = _smtpCommandFactory.CreateStartTls();

            return true;
        }

        /// <summary>
        /// Returns a value indicating whether nothing follows the name of a command that has no parameter.
        /// </summary>
        static bool HasNoParameter(ReadOnlySpan<byte> line, int position, [NotNullWhen(false)] out SmtpResponse? errorResponse)
        {
            errorResponse = SmtpSyntax.IsEnd(line, position) ? null : SmtpResponse.SyntaxError;

            return errorResponse == null;
        }

        /// <summary>
        /// Make a NOOP command: "NOOP" [ SP String ]
        /// </summary>
        bool TryMakeNoop([NotNullWhen(true)] out SmtpCommand? command, [NotNullWhen(false)] out SmtpResponse? errorResponse)
        {
            // NOOP can be followed by a text that has no meaning (RFC 5321 section 4.1.1.9)
            command = _smtpCommandFactory.CreateNoop();
            errorResponse = null;

            return true;
        }

        /// <summary>
        /// Make an AUTH command: "AUTH" SP sasl-mech [SP initial-response]
        /// </summary>
        bool TryMakeAuth(ReadOnlySpan<byte> line, int position, [NotNullWhen(true)] out SmtpCommand? command, [NotNullWhen(false)] out SmtpResponse? errorResponse)
        {
            command = null;

            SmtpSyntax.SkipWhiteSpace(line, ref position);

            if (position == line.Length)
            {
                errorResponse = SmtpResponse.SyntaxError;

                return false;
            }

            var name = SmtpSyntax.ReadToWhiteSpace(line, ref position);

            AuthenticationMethod method;

            if (SmtpSyntax.IsWord(name, "LOGIN"u8))
            {
                method = AuthenticationMethod.Login;
            }
            else if (SmtpSyntax.IsWord(name, "PLAIN"u8))
            {
                method = AuthenticationMethod.Plain;
            }
            else
            {
                errorResponse = UnrecognizedAuthenticationType;

                return false;
            }

            SmtpSyntax.SkipWhiteSpace(line, ref position);

            if (position == line.Length)
            {
                command = _smtpCommandFactory.CreateAuth(method, null);
                errorResponse = null;

                return true;
            }

            var start = position;

            // nothing follows the response
            if (SmtpSyntax.TryReadBase64(line, ref position) == false || SmtpSyntax.IsEnd(line, position) == false)
            {
                errorResponse = SmtpResponse.SyntaxError;

                return false;
            }

            command = _smtpCommandFactory.CreateAuth(method, Encoding.ASCII.GetString(line.Slice(start, position - start)));
            errorResponse = null;

            return true;
        }
    }
}
