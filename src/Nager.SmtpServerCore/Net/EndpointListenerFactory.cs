using System;
using System.Net;
using System.Net.Sockets;

namespace Nager.SmtpServerCore.Net
{
    /// <summary>
    /// Endpoint Listener Factory
    /// </summary>
    public class EndpointListenerFactory : IEndpointListenerFactory
    {
        /// <summary>
        /// Raised when an endpoint has been started.
        /// </summary>
        public event EventHandler<EndpointEventArgs>? EndpointStarted;

        /// <summary>
        /// Raised when an endpoint has been stopped. That includes an endpoint that is closed again
        /// because a handler for <see cref="EndpointStarted"/> failed.
        /// </summary>
        public event EventHandler<EndpointEventArgs>? EndpointStopped;

        /// <inheritdoc />
        public virtual IEndpointListener CreateListener(EndpointDefinition endpointDefinition)
        {
            var endpoint = endpointDefinition.Endpoint;

            // the default endpoint listens on all IPv6 addresses, a host without IPv6 can only offer its IPv4 addresses
            if (Socket.OSSupportsIPv6 == false && endpoint.Address.Equals(IPAddress.IPv6Any))
            {
                endpoint = new IPEndPoint(IPAddress.Any, endpoint.Port);
            }

            var tcpListener = new TcpListener(endpoint);

            try
            {
                // the dual mode accepts IPv4 connections on an IPv6 endpoint, an IPv4 socket does not support it
                if (endpoint.AddressFamily == AddressFamily.InterNetworkV6)
                {
                    tcpListener.Server.DualMode = true;
                }

                tcpListener.Start();
            }
            catch
            {
                tcpListener.Stop();
                throw;
            }

            var endpointEventArgs = new EndpointEventArgs(endpointDefinition, tcpListener.LocalEndpoint);

            try
            {
                OnEndpointStarted(endpointEventArgs);
            }
            catch
            {
                // the listener is not handed to the server when a handler of the application fails, nobody else would close its port
                tcpListener.Stop();

                try
                {
                    // the handlers that came before the one that failed have been told about an endpoint, it is gone again
                    OnEndpointStopped(endpointEventArgs);
                }
                catch (Exception)
                {
                    // why the endpoint could not be started is what the caller gets to know
                }

                throw;
            }

            return new EndpointListener(tcpListener, () => OnEndpointStopped(endpointEventArgs));
        }

        /// <summary>
        /// Raises the EndPointStarted Event.
        /// </summary>
        /// <param name="args">The event data.</param>
        protected virtual void OnEndpointStarted(EndpointEventArgs args)
        {
            EndpointStarted?.Invoke(this, args);
        }

        /// <summary>
        /// Raises the EndPointStopped Event.
        /// </summary>
        /// <param name="args">The event data.</param>
        protected virtual void OnEndpointStopped(EndpointEventArgs args)
        {
            EndpointStopped?.Invoke(this, args);
        }
    }
}
