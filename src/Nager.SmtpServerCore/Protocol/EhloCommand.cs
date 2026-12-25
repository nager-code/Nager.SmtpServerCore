using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Text;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Protocol
{
    /// <summary>
    /// Ehlo Command
    /// </summary>
    public class EhloCommand : SmtpCommand
    {
        /// <summary>
        /// Smtp Ehlo Command
        /// </summary>
        public const string Command = "EHLO";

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
        /// <param name="domainOrAddress">The domain name or address literal.</param>
        public EhloCommand(string domainOrAddress) : base(Command)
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

            var output = new[] { GetGreeting(session) }.Union(GetExtensions(context)).ToArray();

            // every line of the reply is one line, also one of a class that derives from this command
            for (var i = 0; i < output.Length - 1; i++)
            {
                session.Pipe.Output.WriteLine($"250-{SingleLine.WithoutControlCharacters(output[i])}");
            }

            session.Pipe.Output.WriteLine($"250 {SingleLine.WithoutControlCharacters(output[output.Length - 1])}");

            await session.Pipe.Output.FlushReplyAsync(cancellationToken).ConfigureAwait(false);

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
        /// Returns the list of extensions that are current for the context.
        /// </summary>
        /// <param name="context">The context that the command is executed in.</param>
        /// <returns>The list of extensions that are current for the context.</returns>
        protected virtual IEnumerable<string> GetExtensions(SmtpCommandContext context)
        {
            ArgumentNullException.ThrowIfNull(context);

            var session = context.SessionContext;

            yield return "PIPELINING";
            yield return "8BITMIME";
            yield return "SMTPUTF8";

            if (StartTlsCommand.Definition.CanExecute!(session))
            {
                yield return "STARTTLS";
            }

            if (session.ServerOptions.MaxMessageSizeOptions.Length > 0)
            {
                yield return $"SIZE {session.ServerOptions.MaxMessageSizeOptions.Length}";
            }

            if (session.IsSecure || session.EndpointDefinition.AllowUnsecureAuthentication)
            {
                // a mechanism that verifies a password is only offered when there is somebody to verify it
                var mechanisms = session.ServerOptions.AuthenticationMechanisms
                    .Where(mechanism => mechanism.RequiresUserAuthenticator == false || session.HasUserAuthenticator)
                    .Select(mechanism => mechanism.Name)
                    .ToList();

                if (mechanisms.Count > 0)
                {
                    yield return $"AUTH {string.Join(' ', mechanisms)}";
                }
            }

            // the extensions that the application has added with its commands
            foreach (var definition in session.ServerOptions.CommandRegistry.Definitions)
            {
                if (definition.EhloKeyword != null && (definition.CanExecute == null || definition.CanExecute(session)))
                {
                    yield return definition.EhloKeyword;
                }
            }
        }

        /// <summary>
        /// Gets the domain name or address literal.
        /// </summary>
        public string DomainOrAddress { get; }

        /// <summary>
        /// Reads the command from its line: "EHLO" SP ( Domain / address-literal )
        /// </summary>
        static bool TryMake(ReadOnlySpan<byte> line, int position, ISmtpCommandFactory commandFactory, [NotNullWhen(true)] out SmtpCommand? command, [NotNullWhen(false)] out SmtpResponse? errorResponse)
        {
            if (HeloCommand.TryReadDomainOrAddress(line, position, true, out var domainOrAddress) == false)
            {
                command = null;
                errorResponse = SmtpResponse.SyntaxError;

                return false;
            }

            command = commandFactory.CreateEhlo(domainOrAddress);
            errorResponse = null;

            return true;
        }
    }
}
