using System;
using System.Net;

namespace Nager.SmtpServerCore.Net
{
    /// <summary>
    /// Endpoint EventArgs
    /// </summary>
    public sealed class EndpointEventArgs : EventArgs
    {
        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="endpointDefinition">The endpoint definition.</param>
        /// <param name="localEndPoint">The locally bound endpoint.</param>
        public EndpointEventArgs(EndpointDefinition endpointDefinition, EndPoint localEndPoint)
        {
            EndpointDefinition = endpointDefinition;
            LocalEndPoint = localEndPoint;
        }

        /// <summary>
        /// Returns the endpoint definition.
        /// </summary>
        public EndpointDefinition EndpointDefinition { get; }

        /// <summary>
        /// Returns the locally bound endpoint
        /// </summary>
        public EndPoint LocalEndPoint { get; }
    }
}
