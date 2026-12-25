using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.IO;
using System;
using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography.X509Certificates;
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
        /// 454, the reply of RFC 3207 for a server that cannot protect the connection at the moment.
        /// </summary>
        static readonly SmtpResponse TlsNotAvailable = new SmtpResponse(SmtpReplyCode.ClientNotPermitted, "TLS not available due to temporary reason");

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

            // STARTTLS is only accepted when the endpoint has a certificate
            var certificateFactory = session.EndpointDefinition.CertificateFactory
                ?? throw new InvalidOperationException($"The endpoint {session.EndpointDefinition.Endpoint} has no certificate.");

            X509Certificate certificate;

            try
            {
                // The certificate comes first: a client that has been told to go ahead starts the handshake, and there is no way
                // left to tell it that there is nothing to shake hands with.
                certificate = certificateFactory.GetServerCertificate(session)
                    ?? throw new InvalidOperationException("The certificate factory did not return a certificate.");
            }
            catch (Exception exception) when (exception.IsCancellationOf(cancellationToken) == false && exception is SmtpResponseException == false)
            {
                // the session goes on without TLS, the client can try again later and the application is told why
                throw new SmtpResponseException(TlsNotAvailable, exception);
            }

            await session.Pipe.Output.WriteReplyAsync(SmtpResponse.ServiceReady, cancellationToken).ConfigureAwait(false);

            await session.UpgradeToTlsAsync(certificate, cancellationToken).ConfigureAwait(false);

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
