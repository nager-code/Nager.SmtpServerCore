using Nager.SmtpServerCore.IO;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Protocol
{
    /// <summary>
    /// Helo Command
    /// </summary>
    public class HeloCommand : SmtpCommand
    {
        /// <summary>
        /// Smtp Helo Command
        /// </summary>
        public const string Command = "HELO";

        /// <summary>
        /// The name of the command, how its line is read and the states of a session that it is accepted in.
        /// </summary>
        internal static readonly SmtpCommandDefinition Definition = new SmtpCommandDefinition(Command, SmtpSessionStates.Initialized | SmtpSessionStates.WaitingForMail, TryMake)
        {
            NextState = SmtpSessionStates.WaitingForMail,
        };

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="domainOrAddress">The domain name.</param>
        public HeloCommand(string domainOrAddress) : base(Command)
        {
            DomainOrAddress = domainOrAddress;
        }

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

            var response = new SmtpResponse(SmtpReplyCode.Ok, GetGreeting(session));

            await session.Pipe.Output.WriteReplyAsync(response, cancellationToken).ConfigureAwait(false);

            return true;
        }

        /// <summary>
        /// Returns the greeting to display to the remote host.
        /// </summary>
        /// <param name="context">The session context.</param>
        /// <returns>The greeting text to display to the remote host.</returns>
        protected virtual string GetGreeting(ISessionContext context)
        {
            return $"{context.ServerOptions.ServerName} Hello {DomainOrAddress}, haven't we met before?";
        }

        /// <summary>
        /// Gets the domain name.
        /// </summary>
        public string DomainOrAddress { get; }

        /// <summary>
        /// Reads the command from its line: "HELO" SP Domain
        /// </summary>
        static bool TryMake(ReadOnlySpan<byte> line, int position, ISmtpCommandFactory commandFactory, [NotNullWhen(true)] out SmtpCommand? command, [NotNullWhen(false)] out SmtpResponse? errorResponse)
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

            command = commandFactory.CreateHelo(domainOrAddress);
            errorResponse = null;

            return true;
        }

        /// <summary>
        /// Reads the name that a client introduces itself with: a domain or an address literal.
        /// </summary>
        /// <param name="line">The line of the command.</param>
        /// <param name="position">The position behind the name of the command.</param>
        /// <param name="removeBrackets">true to return an address literal without its brackets.</param>
        /// <param name="domainOrAddress">The domain or the address that has been read.</param>
        /// <returns>true if a domain or an address has been read, false if not.</returns>
        internal static bool TryReadDomainOrAddress(ReadOnlySpan<byte> line, int position, bool removeBrackets, [NotNullWhen(true)] out string? domainOrAddress)
        {
            SmtpSyntax.SkipWhiteSpace(line, ref position);

            var start = position;

            // what follows the valid part of the name is ignored, a client whose host name is not a valid domain
            // (e.g. one with an underscore) can introduce itself and send its message
            if (SmtpAddressSyntax.TryReadDomain(line, ref position))
            {
                domainOrAddress = Encoding.ASCII.GetString(line.Slice(start, position - start));

                return true;
            }

            if (SmtpAddressSyntax.TryReadAddressLiteral(line, ref position))
            {
                var address = line.Slice(start, position - start);

                domainOrAddress = Encoding.ASCII.GetString(removeBrackets ? address.Slice(1, address.Length - 2) : address);

                return true;
            }

            domainOrAddress = null;

            return false;
        }
    }
}
