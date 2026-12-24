using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.IO;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Protocol
{
    /// <summary>
    /// Start Tls Command
    /// </summary>
    public sealed class StartTlsCommand : SmtpCommand
    {
        /// <summary>
        /// Smtp Start Tls Command
        /// </summary>
        public const string Command = "STARTTLS";

        /// <summary>
        /// The name of the command, how its line is read and the states of a session that it is accepted in.
        /// </summary>
        internal static readonly SmtpCommandDefinition Definition = new SmtpCommandDefinition(Command, SmtpSessionStates.WaitingForMail, TryMake)
        {
            // a connection is encrypted once, and only an endpoint with a certificate can encrypt it
            CanExecute = context => context.EndpointDefinition.CertificateFactory != null && context.IsSecure == false,
        };

        /// <summary>
        /// Constructor.
        /// </summary>
        public StartTlsCommand() : base(Command) { }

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

            await session.Pipe.Output.WriteReplyAsync(SmtpResponse.ServiceReady, cancellationToken).ConfigureAwait(false);

            // STARTTLS is only accepted when the endpoint has a certificate
            var certificateFactory = session.EndpointDefinition.CertificateFactory
                ?? throw new InvalidOperationException($"The endpoint {session.EndpointDefinition.Endpoint} has no certificate.");

            var certificate = certificateFactory.GetServerCertificate(session);

            var protocols = session.EndpointDefinition.SupportedSslProtocols;

            await session.Pipe.UpgradeAsync(certificate, protocols, cancellationToken).ConfigureAwait(false);

            // nothing that has been negotiated over the unprotected connection is trusted any longer (RFC 3207 section 4.2),
            // somebody between the client and the server could have sent it
            session.Authentication = AuthenticationContext.Unauthenticated;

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

            command = commandFactory.CreateStartTls();
            errorResponse = null;

            return true;
        }
    }
}
