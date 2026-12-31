using Nager.SmtpServerCore.IO;
using System;
using System.Collections.Generic;
using System.Security.Authentication;

namespace Nager.SmtpServerCore
{
    /// <summary>
    /// Session Context Interface
    /// </summary>
    public interface ISessionContext
    {
        /// <summary>
        /// A unique Id for the Session
        /// </summary>
        public Guid SessionId { get; }

        /// <summary>
        /// Fired when a command is about to execute.
        /// </summary>
        event EventHandler<SmtpCommandEventArgs>? CommandExecuting;

        /// <summary>
        /// Fired when a command has finished executing.
        /// </summary>
        event EventHandler<SmtpCommandEventArgs>? CommandExecuted;

        /// <summary>
        /// Fired when a response exception has occured. 
        /// </summary>
        event EventHandler<SmtpResponseExceptionEventArgs>? ResponseException;

        /// <summary>
        /// Fired when the session has been authenticated.
        /// </summary>
        event EventHandler<EventArgs>? SessionAuthenticated;

        /// <summary>
        /// Gets the options that the server was created with.
        /// </summary>
        SmtpServerOptions ServerOptions { get; }

        /// <summary>
        /// Gets the endpoint definition.
        /// </summary>
        EndpointDefinition EndpointDefinition { get; }

        /// <summary>
        /// Gets a value indicating whether the connection is encrypted, from the start on a secure endpoint or after STARTTLS.
        /// </summary>
        bool IsSecure { get; }

        /// <summary>
        /// Gets the version of TLS that the connection is protected with, <see cref="SslProtocols.None"/> as long as it is not encrypted.
        /// </summary>
        /// <remarks>
        /// It is the version that has been negotiated with the client, e.g. <see cref="SslProtocols.Tls13"/>, after STARTTLS and on a
        /// secure endpoint. On a secure endpoint the handshake follows the SessionCreated event: a handler of that event still reads
        /// <see cref="SslProtocols.None"/>, the commands and the message store read the negotiated version.
        /// </remarks>
        SslProtocols SslProtocol { get; }

        /// <summary>
        /// Returns the authentication context.
        /// </summary>
        AuthenticationContext Authentication { get; }

        /// <summary>
        /// Returns a set of propeties for the current session.
        /// </summary>
        IDictionary<string, object> Properties { get; }
    }
}
