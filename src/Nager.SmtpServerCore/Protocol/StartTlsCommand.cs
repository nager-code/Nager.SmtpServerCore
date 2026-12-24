using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.IO;
using System;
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
        internal override async Task<bool> ExecuteAsync(SmtpSessionContext context, CancellationToken cancellationToken)
        {
            await context.Pipe.Output.WriteReplyAsync(SmtpResponse.ServiceReady, cancellationToken).ConfigureAwait(false);

            // STARTTLS is only accepted when the endpoint has a certificate
            var certificateFactory = context.EndpointDefinition.CertificateFactory
                ?? throw new InvalidOperationException($"The endpoint {context.EndpointDefinition.Endpoint} has no certificate.");

            var certificate = certificateFactory.GetServerCertificate(context);

            var protocols = context.EndpointDefinition.SupportedSslProtocols;

            await context.Pipe.UpgradeAsync(certificate, protocols, cancellationToken).ConfigureAwait(false);

            // nothing that has been negotiated over the unprotected connection is trusted any longer (RFC 3207 section 4.2),
            // somebody between the client and the server could have sent it
            context.Authentication = AuthenticationContext.Unauthenticated;

            return true;
        }
    }
}
