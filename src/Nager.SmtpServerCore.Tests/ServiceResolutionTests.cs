using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.Storage;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using System;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies how the services of the application (message store, mailbox filter, user authenticator) are resolved
    /// and who disposes them.
    /// </summary>
    public sealed class ServiceResolutionTests
    {
        static ISmtpServerOptions Options(Action<EndpointDefinitionBuilder>? endpoint = null)
        {
            return new SmtpServerOptionsBuilder()
                .ServerName("localhost")
                .Endpoint(builder =>
                {
                    builder.Endpoint(TestServer.LoopbackEndpoint);
                    endpoint?.Invoke(builder);
                })
                .Build();
        }

        static async Task<string?> SendMessageAsync(TestServer server)
        {
            using var client = await server.ConnectAndReadGreetingAsync();

            var reply = await client.SendMessageAsync();
            await client.CommandAsync("QUIT");

            return reply;
        }

        [Fact]
        public async Task RegisteredInstance_IsNotDisposed()
        {
            var messageStore = new DisposableMessageStore();
            await using var server = TestServer.Start(services: services => services.Add((IMessageStore)messageStore));

            Assert.Equal("250 Ok", await SendMessageAsync(server));
            Assert.Equal("250 Ok", await SendMessageAsync(server));
            Assert.False(messageStore.IsDisposed, "the instance belongs to the application, it is used for every message");
        }

        [Fact]
        public async Task InstanceOfTheServiceProvider_IsNotDisposed()
        {
            // the service provider of the application owns its singletons
            var messageStore = new DisposableMessageStore();
            await using var server = TestServer.Start(Options(), SingleServiceProvider.Of<IMessageStore>(messageStore));

            Assert.Equal("250 Ok", await SendMessageAsync(server));
            Assert.Equal("250 Ok", await SendMessageAsync(server));
            Assert.False(messageStore.IsDisposed);
        }

        [Fact]
        public async Task InstanceCreatedByAFactory_IsDisposedAfterItHasBeenUsed()
        {
            DisposableMessageStore? messageStore = null;
            var factory = new DelegatingMessageStoreFactory(_ => messageStore = new DisposableMessageStore());
            await using var server = TestServer.Start(services: services => services.Add(factory));

            Assert.Equal("250 Ok", await SendMessageAsync(server));
            Assert.True(messageStore!.IsDisposed, "the instance has been created for this message only");
        }

        [Fact]
        public async Task UserAuthenticator_CanBeResolvedWithoutAFactory()
        {
            // the usual registration with dependency injection: services.AddSingleton<IUserAuthenticator, ...>()
            var authenticator = new RecordingUserAuthenticator();
            await using var server = TestServer.Start(
                Options(endpoint => endpoint.AllowUnsecureAuthentication()),
                SingleServiceProvider.Of<IUserAuthenticator>(authenticator));
            using var client = await server.ConnectAndReadGreetingAsync();
            Assert.Contains("AUTH PLAIN LOGIN", await client.CommandAsync("EHLO client"));

            var reply = await client.CommandAsync("AUTH PLAIN " + Convert.ToBase64String(Encoding.ASCII.GetBytes("\0user\0password")));

            Assert.StartsWith("235 ", reply);
            Assert.Equal(("user", "password"), Assert.Single(authenticator.Logins));
        }

        [Fact]
        public void Defaults_DoNotContainAUserAuthenticator()
        {
            var serviceProvider = new ServiceProvider();

            serviceProvider.AddDefaults();

            // the default authenticator accepts every password
            Assert.Null(serviceProvider.GetService(typeof(IUserAuthenticator)));
            Assert.Null(serviceProvider.GetService(typeof(IUserAuthenticatorFactory)));
            Assert.NotNull(serviceProvider.GetService(typeof(IMailboxFilter)));
            Assert.NotNull(serviceProvider.GetService(typeof(IMessageStore)));
        }

        [Fact]
        public async Task Defaults_DoNotLetEverybodyPassAnEndpointThatRequiresAuthentication()
        {
            await using var server = TestServer.Start(
                endpoint => endpoint.AllowUnsecureAuthentication().AuthenticationRequired(),
                services => services.AddDefaults());
            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.DoesNotContain("AUTH", await client.CommandAsync("EHLO client"));

            // any password was answered with "235 go ahead"
            var reply = await client.CommandAsync("AUTH PLAIN " + Convert.ToBase64String(Encoding.ASCII.GetBytes("\0anybody\0wrong password")));

            Assert.StartsWith("502 ", reply);
            Assert.StartsWith("530 ", await client.CommandAsync("MAIL FROM:<from@example.com>"));
        }
    }
}
