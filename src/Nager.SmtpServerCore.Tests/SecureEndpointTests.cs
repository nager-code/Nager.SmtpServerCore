using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using System;
using System.Net;
using System.Security.Authentication;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies that an endpoint that is configured as secure never talks to a client over an unprotected connection.
    /// </summary>
    public sealed class SecureEndpointTests
    {
        [Fact]
        public void SecureEndpoint_WithoutCertificate_CannotBeBuilt()
        {
            // the server greeted the client in plain text on such an endpoint, e.g. on port 465
            Assert.Throws<InvalidOperationException>(() => new EndpointDefinitionBuilder().Port(465, isSecure: true).Build());
            Assert.Throws<InvalidOperationException>(() => new SmtpServerOptionsBuilder().Endpoint(endpoint => endpoint.Port(465).IsSecure(true)));
            Assert.Throws<InvalidOperationException>(() => new SmtpServerOptionsBuilder().Port(465, isSecure: true));
        }

        [Fact]
        public void SecureEndpoint_WithCertificate_CanBeBuilt()
        {
            using var certificate = TestServer.CreateCertificate();

            var endpoint = new EndpointDefinitionBuilder().Port(465, isSecure: true).Certificate(certificate).Build();

            Assert.True(endpoint.IsSecure);
            Assert.NotNull(endpoint.CertificateFactory);
        }

        [Fact]
        public void UnsecureEndpoint_DoesNotNeedACertificate()
        {
            var options = new SmtpServerOptionsBuilder().Port(25, isSecure: false).Port(587).Build();

            Assert.All(options.Endpoints, endpoint => Assert.False(endpoint.IsSecure));
        }

        [Fact]
        public async Task Server_DoesNotStart_WhenASecureEndpointHasNoCertificate()
        {
            // an own implementation of the endpoint definition is not verified by the builder
            var options = new SmtpServerOptionsBuilder().ServerName("localhost").Endpoint(new SecureEndpointWithoutCertificate()).Build();
            using var server = new SmtpServer(options, new ServiceProvider());

            await Assert.ThrowsAsync<InvalidOperationException>(() => server.StartAsync(TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task Session_IsNotStartedOverAnUnprotectedConnection()
        {
            var options = new SmtpServerOptionsBuilder().ServerName("localhost").Build();
            var serviceProvider = new ServiceProvider();
            var client = new MockClientStream("EHLO client\r\nQUIT\r\n");
            var context = new SmtpSessionContext(serviceProvider, options, new SecureEndpointWithoutCertificate())
            {
                Pipe = new SecurableDuplexPipe(client, () => { })
            };

            using var server = new SmtpServer(options, serviceProvider);
            Exception? fault = null;
            server.SessionFaulted += (_, args) => fault = args.Exception;

            using var manager = new SmtpSessionManager(server, 1);
            manager.Run(context, TestContext.Current.CancellationToken);
            await manager.WaitAsync();

            Assert.Equal(string.Empty, client.ServerOutput);
            Assert.IsType<InvalidOperationException>(fault);
        }

        sealed class SecureEndpointWithoutCertificate : IEndpointDefinition
        {
            public IPEndPoint Endpoint => TestServer.LoopbackEndpoint;

            public bool IsSecure => true;

            public bool AuthenticationRequired => false;

            public bool AllowUnsecureAuthentication => false;

            public TimeSpan SessionTimeout => TimeSpan.FromSeconds(30);

            public ICertificateFactory? CertificateFactory => null;

            public SslProtocols SupportedSslProtocols => SslProtocols.Tls12 | SslProtocols.Tls13;
        }
    }
}
