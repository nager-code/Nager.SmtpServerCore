using Microsoft.Extensions.DependencyInjection;
using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Storage;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies where the server gets the services of the application from, when it creates them and who disposes them.
    /// </summary>
    public sealed class ServiceResolutionTests
    {
        static SmtpServerOptions Options(Action<EndpointDefinitionBuilder>? endpoint = null)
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

        static async Task<string?> SendMessageAsync(TestServer server, int messages = 1)
        {
            using var client = await server.ConnectAndReadGreetingAsync();

            string? reply = null;

            for (var i = 0; i < messages; i++)
            {
                reply = await client.SendMessageAsync();
            }

            await client.CommandAsync("QUIT");

            return reply;
        }

        [Fact]
        public async Task InstanceOfTheApplication_IsUsedForEveryMessageAndNotDisposed()
        {
            var messageStore = new DisposableMessageStore();

            await using var server = TestServer.Start(services: services => services.Add(messageStore));

            Assert.Equal("250 Ok", await SendMessageAsync(server));
            Assert.Equal("250 Ok", await SendMessageAsync(server));

            await server.WaitForEndedSessionsAsync(2);

            Assert.Equal(2, messageStore.Messages);
            Assert.False(messageStore.IsDisposed, "the instance belongs to the application");
        }

        [Fact]
        public async Task SingletonOfTheContainer_IsUsedForEveryMessageAndNotDisposedWithASession()
        {
            var messageStore = new DisposableMessageStore();

            await using var server = TestServer.Start(Options(), services => services.AddSingleton<IMessageStore>(messageStore));

            Assert.Equal("250 Ok", await SendMessageAsync(server));
            Assert.Equal("250 Ok", await SendMessageAsync(server));

            await server.WaitForEndedSessionsAsync(2);

            Assert.Equal(2, messageStore.Messages);
            Assert.False(messageStore.IsDisposed, "the container owns its singletons");
        }

        [Fact]
        public async Task ScopedService_IsCreatedForEverySessionAndDisposedWithIt()
        {
            var created = new ConcurrentQueue<DisposableMessageStore>();

            await using var server = TestServer.Start(Options(), services => services.AddScoped<IMessageStore>(_ =>
            {
                var messageStore = new DisposableMessageStore();
                created.Enqueue(messageStore);

                return messageStore;
            }));

            // two messages in the first session, one in the second
            Assert.Equal("250 Ok", await SendMessageAsync(server, messages: 2));
            Assert.Equal("250 Ok", await SendMessageAsync(server));

            await server.WaitForEndedSessionsAsync(2);

            Assert.Equal(new[] { 2, 1 }, created.Select(messageStore => messageStore.Messages).ToArray());

            // the services are released after the event that reports the end of the session
            Assert.True(await TestServer.WaitUntilAsync(() => created.All(messageStore => messageStore.IsDisposed)), "the store has been created for one session");
        }

        [Fact]
        public async Task Services_AreNotCreatedForASessionThatDoesNotNeedThem()
        {
            var created = 0;

            await using var server = TestServer.Start(Options(), services => services.AddScoped<IMessageStore>(_ =>
            {
                created++;

                return new DisposableMessageStore();
            }));

            using (var client = await server.ConnectAndReadGreetingAsync())
            {
                Assert.StartsWith("250", await client.CommandAsync("EHLO client"));
                Assert.StartsWith("221", await client.CommandAsync("QUIT"));
            }

            await server.WaitForEndedSessionsAsync(1);

            Assert.Equal(0, created);
        }

        [Fact]
        public async Task Server_DoesNotStart_WithoutAMessageStore()
        {
            // the server answered "250 Ok" and discarded every message
            await using var serviceProvider = new ServiceCollection().BuildServiceProvider();
            using var server = new SmtpServer(Options(), serviceProvider);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => server.StartAsync(TestContext.Current.CancellationToken));

            Assert.Contains("message store", exception.Message);
        }

        [Fact]
        public async Task Server_DoesNotStart_WithAServiceProviderThatHasNoMessageStore()
        {
            // a service provider that cannot be asked what it contains
            using var server = new SmtpServer(Options(), new EmptyServiceProvider());

            await Assert.ThrowsAsync<InvalidOperationException>(() => server.StartAsync(TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task MessageStoreNull_DiscardsTheMessagesWhenTheApplicationAsksForIt()
        {
            await using var server = TestServer.Start(Options(), services => services.AddSingleton(MessageStore.Null));

            Assert.Equal("250 Ok", await SendMessageAsync(server));
        }

        [Fact]
        public async Task UserAuthenticator_IsTakenFromTheContainer()
        {
            var authenticator = new RecordingUserAuthenticator();

            await using var server = TestServer.Start(
                Options(endpoint => endpoint.AllowUnsecureAuthentication()),
                services => services.AddSingleton(MessageStore.Null).AddSingleton<IUserAuthenticator>(authenticator));

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.Contains("AUTH PLAIN LOGIN", await client.CommandAsync("EHLO client"));

            var reply = await client.CommandAsync("AUTH PLAIN " + Convert.ToBase64String(Encoding.ASCII.GetBytes("\0user\0password")));

            Assert.StartsWith("235 ", reply);
            Assert.Equal(("user", "password"), Assert.Single(authenticator.Logins));
        }

        [Fact]
        public async Task WithoutAUserAuthenticator_NobodyPassesAnEndpointThatRequiresAuthentication()
        {
            await using var server = TestServer.Start(
                Options(endpoint => endpoint.AllowUnsecureAuthentication().AuthenticationRequired()),
                services => services.AddSingleton(MessageStore.Null));

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.DoesNotContain("AUTH", await client.CommandAsync("EHLO client"));

            // any password was answered with "235 go ahead"
            var reply = await client.CommandAsync("AUTH PLAIN " + Convert.ToBase64String(Encoding.ASCII.GetBytes("\0anybody\0wrong password")));

            Assert.StartsWith("502 ", reply);
            Assert.StartsWith("530 ", await client.CommandAsync("MAIL FROM:<from@example.com>"));
        }

        [Fact]
        public async Task AddSmtpServer_RegistersTheServerWithItsOptions()
        {
            var messageStore = new DisposableMessageStore();

            var services = new ServiceCollection();
            services.AddSingleton<IMessageStore>(messageStore);
            services.AddSmtpServer(options => options.ServerName("example.org").Endpoint(endpoint => endpoint.Endpoint(TestServer.LoopbackEndpoint)));

            await using var serviceProvider = services.BuildServiceProvider(validateScopes: true);

            var server = serviceProvider.GetRequiredService<SmtpServer>();

            Assert.Same(server, serviceProvider.GetRequiredService<SmtpServer>());
            Assert.Equal("example.org", serviceProvider.GetRequiredService<SmtpServerOptions>().ServerName);
        }

        [Fact]
        public void TypedServices_RequireAMessageStore()
        {
            var services = new SmtpServerServices { MessageStore = MessageStore.Null };

            Assert.Same(MailboxFilter.Default, services.MailboxFilter);
            Assert.Null(services.UserAuthenticator);
            Assert.IsType<SmtpCommandFactory>(services.CommandFactory);

            Assert.Throws<ArgumentNullException>(() => new SmtpServer(Options(), (SmtpServerServices)null!));
            Assert.Throws<ArgumentNullException>(() => new SmtpServer(Options(), (IServiceProvider)null!));
        }

        sealed class EmptyServiceProvider : IServiceProvider
        {
            public object? GetService(Type serviceType) => null;
        }
    }
}
