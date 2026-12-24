using System;
using System.Net;
using System.Security.Authentication;

namespace Nager.SmtpServerCore
{
    /// <summary>
    /// The definition of an endpoint the server listens on, it is built with the <see cref="EndpointDefinitionBuilder"/>.
    /// </summary>
    public sealed class EndpointDefinition
    {
        internal EndpointDefinition()
        {
        }

        /// <summary>
        /// The IP endpoint to listen on. It is set with Port or Endpoint of the builder, the server does not start with an endpoint that has no address.
        /// </summary>
        public IPEndPoint Endpoint { get; internal set; } = null!;

        /// <summary>
        /// Indicates whether the endpoint is secure by default.
        /// </summary>
        public bool IsSecure { get; internal set; }

        /// <summary>
        /// Gets a value indicating whether the client must authenticate in order to proceed.
        /// </summary>
        public bool AuthenticationRequired { get; internal set; }

        /// <summary>
        /// Gets a value indicating whether authentication should be allowed on an unsecure session.
        /// </summary>
        public bool AllowUnsecureAuthentication { get; internal set; }

        /// <summary>
        /// The timeout of an Smtp session.
        /// </summary>
        public TimeSpan SessionTimeout { get; internal set; }

        /// <summary>
        /// Gets the Server Certificate factory to use when starting a TLS session.
        /// </summary>
        public ICertificateFactory? CertificateFactory { get; internal set; }

        /// <summary>
        /// The supported SSL protocols, TLS 1.2 and TLS 1.3 by default.
        /// </summary>
        public SslProtocols SupportedSslProtocols { get; internal set; }
    }
}
