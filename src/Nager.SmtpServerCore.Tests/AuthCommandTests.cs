using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    public class AuthCommandTests
    {
        /// <summary>
        /// Constructor.
        /// </summary>
        public AuthCommandTests()
        {
        }

        private SmtpSessionContext GetSmtpSessionContextWithUserAuthenticator()
        {
            var memoryStream = new MemoryStream();

            var serviceProvider = new TestServices();
            serviceProvider.Add(new MockUserAuthenticator(username: "test", password: "1234"));
            var smtpServerOptions = new SmtpServerOptionsBuilder().Build();
            var endpointDefinitions = new EndpointDefinitionBuilder().Build();

            var smtpSessionContext = new SmtpSessionContext(serviceProvider, smtpServerOptions, endpointDefinitions)
            {
                Pipe = new SecurableDuplexPipe(memoryStream, () => { })
            };

            return smtpSessionContext;
        }

        private SmtpSessionContext GetSmtpSessionContextWithoutUserAuthenticator()
        {
            var memoryStream = new MemoryStream();

            var serviceProvider = new TestServices();
            var smtpServerOptions = new SmtpServerOptionsBuilder().Build();
            var endpointDefinitions = new EndpointDefinitionBuilder().Build();

            var smtpSessionContext = new SmtpSessionContext(serviceProvider, smtpServerOptions, endpointDefinitions)
            {
                Pipe = new SecurableDuplexPipe(memoryStream, () => { })
            };

            return smtpSessionContext;
        }

        /// <summary>
        /// A connection that looks at the session at the moment at which a reply is written to it.
        /// </summary>
        sealed class ObservingStream : MemoryStream
        {
            public Func<string>? Observe { get; set; }

            public List<string> Observations { get; } = new List<string>();

            public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            {
                Observations.Add($"{Encoding.ASCII.GetString(buffer.Span).TrimEnd()} | {Observe?.Invoke()}");

                await base.WriteAsync(buffer, cancellationToken);
            }
        }

        [Fact]
        public async Task Session_IsAuthenticatedWhenTheClientIsToldSo()
        {
            var stream = new ObservingStream();

            var serviceProvider = new TestServices();
            serviceProvider.Add(new MockUserAuthenticator(username: "test", password: "1234"));

            var context = new SmtpSessionContext(serviceProvider, new SmtpServerOptionsBuilder().Build(), new EndpointDefinitionBuilder().Build())
            {
                Pipe = new SecurableDuplexPipe(stream, () => { })
            };

            stream.Observe = () => $"authenticated={context.Authentication.IsAuthenticated} user={context.Authentication.User}";

            var response = Convert.ToBase64String(Encoding.UTF8.GetBytes("\0test\01234"));

            Assert.True(await new AuthCommand(AuthenticationMechanism.Plain, response).ExecuteAsync(context.CommandContext, TestContext.Current.CancellationToken));

            // A client that has the reply can look at the session, e.g. a test or a client on the same machine.
            // The session was marked as authenticated after the reply had been written.
            Assert.Equal(["235 go ahead | authenticated=True user=test"], stream.Observations);
        }

        [Fact]
        public async Task Test_Login_WithoutUserAuthenticator()
        {
            //TODO: missing logic for password next line

            var smtpSessionContext = this.GetSmtpSessionContextWithoutUserAuthenticator();

            var authCommand = new AuthCommand(AuthenticationMechanism.Login, "myuser");
            var successful = await authCommand.ExecuteAsync(smtpSessionContext.CommandContext, CancellationToken.None);

            Assert.False(successful);
        }

        [Fact]
        public async Task Test_Login_WithUserAuthenticator()
        {
            //TODO: missing logic for password next line

            var smtpSessionContext = this.GetSmtpSessionContextWithUserAuthenticator();

            var authCommand = new AuthCommand(AuthenticationMechanism.Login, "myuser");
            var successful = await authCommand.ExecuteAsync(smtpSessionContext.CommandContext, CancellationToken.None);

            Assert.False(successful);
        }

        [Fact]
        public async Task Test_Plain_WithUserAuthenticator()
        {
            var smtpSessionContext = this.GetSmtpSessionContextWithUserAuthenticator();

            var authCommand = new AuthCommand(AuthenticationMechanism.Plain, "dGVzdAB0ZXN0ADEyMzQ=");
            var successful = await authCommand.ExecuteAsync(smtpSessionContext.CommandContext, CancellationToken.None);

            Assert.True(successful);
        }
    }
}
