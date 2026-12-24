using Nager.SmtpServerCore.Net;
using Nager.SmtpServerCore.Tests.Helpers;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies on which endpoints the <see cref="EndpointListenerFactory"/> can listen.
    /// </summary>
    public sealed class EndpointListenerFactoryTests
    {
        [Fact]
        public void IPv4Endpoint_CanBeOpened()
        {
            var endpointDefinition = new EndpointDefinitionBuilder().Endpoint(new IPEndPoint(IPAddress.Loopback, 0)).Build();

            using var listener = new EndpointListenerFactory().CreateListener(endpointDefinition);

            Assert.NotNull(listener);
        }

        [Fact]
        public async Task IPv4Endpoint_AcceptsConnections()
        {
            await using var server = TestServer.Start();
            using var client = await server.ConnectAsync();

            var greeting = await client.ReadReplyAsync();

            Assert.StartsWith("220 ", greeting);
        }

        [Fact]
        public void DefaultEndpoint_CanBeOpenedOnAHostWithoutIPv6()
        {
            Assert.SkipWhen(Socket.OSSupportsIPv6, "can only be verified on a host without IPv6");

            // Port() listens on IPAddress.IPv6Any
            var endpointDefinition = new EndpointDefinitionBuilder().Port(0).Build();

            using var listener = new EndpointListenerFactory().CreateListener(endpointDefinition);

            Assert.NotNull(listener);
        }
    }
}
