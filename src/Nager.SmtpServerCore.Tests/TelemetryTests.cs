using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.Diagnostics;
using Nager.SmtpServerCore.Net;
using Nager.SmtpServerCore.Storage;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using System;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies what the server reports through ILogger, System.Diagnostics.Metrics and ActivitySource.
    /// </summary>
    public sealed class TelemetryTests
    {
        const string Message = "Subject: test\r\n\r\nHello World";

        static string Credentials(string user, string password) => Convert.ToBase64String(Encoding.ASCII.GetBytes($"\0{user}\0{password}"));

        [Fact]
        public async Task Sessions_AreCountedAndTheirDurationIsMeasured()
        {
            using var metrics = new TestMeterFactory();
            var clock = new TestTimeProvider();

            await using var server = TestServer.Start(
                endpoint => endpoint.SessionTimeout(TimeSpan.FromHours(1)),
                services =>
                {
                    services.Add(metrics);
                    services.Add(clock);
                });

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.Equal(1, metrics.Sum("smtp.server.active_sessions"));
            Assert.Empty(metrics.Of("smtp.server.session.duration"));

            clock.Advance(TimeSpan.FromSeconds(3));

            Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));
            await server.WaitForEndedSessionsAsync(1);

            Assert.Equal(0, metrics.Sum("smtp.server.active_sessions"));

            var duration = Assert.Single(metrics.Of("smtp.server.session.duration"));
            Assert.Equal(3, duration.Value);
            Assert.Equal("completed", duration.Tags["outcome"]);
            Assert.Equal(server.Port, duration.Tags["server.port"]);
        }

        [Fact]
        public async Task SessionThatIsCancelled_IsMeasuredAsCancelled()
        {
            using var metrics = new TestMeterFactory();

            await using var server = TestServer.Start(services: services => services.Add(metrics));

            using var client = await server.ConnectAndReadGreetingAsync();

            // the session has sent its greeting for certain once it has answered a command
            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));

            await server.Server.StopAsync(new System.Threading.CancellationToken(true));

            Assert.Equal("cancelled", Assert.Single(metrics.Of("smtp.server.session.duration")).Tags["outcome"]);
            Assert.Equal(0, metrics.Sum("smtp.server.active_sessions"));

            // the farewell is reported like every reply that ends a command with an error
            Assert.Equal(421, Assert.Single(metrics.Of("smtp.server.command.errors")).Tags["smtp.response.status_code"]);
        }

        [Fact]
        public async Task Messages_AreCountedWithTheirReplyAndTheirSize()
        {
            using var metrics = new TestMeterFactory();
            var failure = new InvalidOperationException("the database is not available");
            var messages = 0;
            var messageStore = new DelegatingTestMessageStore(_ => ++messages == 2 ? throw failure : Task.CompletedTask);

            await using var server = TestServer.Start(services: services =>
            {
                services.Add(metrics);
                services.Add((IMessageStore)messageStore);
            });

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.Equal("250 Ok", await client.SendMessageAsync(Message));
            Assert.StartsWith("554 ", await client.SendMessageAsync(Message));
            Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));

            Assert.Equal(new object?[] { 250, 554 }, metrics.Of("smtp.server.messages").Select(measurement => measurement.Tags["smtp.response.status_code"]).ToArray());
            Assert.All(metrics.Of("smtp.server.message.size"), measurement => Assert.Equal(Message.Length, measurement.Value));
            Assert.Equal(2, metrics.Of("smtp.server.message.size").Count());

            // the failure of the store is a command that ended with an error
            Assert.Equal(554, Assert.Single(metrics.Of("smtp.server.command.errors")).Tags["smtp.response.status_code"]);
        }

        [Fact]
        public async Task Authentications_AreCountedByTheirOutcome()
        {
            using var metrics = new TestMeterFactory();
            var userAuthenticator = new DelegatingUserAuthenticator((user, password) => user switch
            {
                "bob" => password == "secret",
                _ => throw new IOException("the directory is not available"),
            });

            await using var server = TestServer.Start(
                endpoint => endpoint.AllowUnsecureAuthentication(),
                services =>
                {
                    services.Add(metrics);
                    services.Add((IUserAuthenticator)userAuthenticator);
                });

            using var client = await server.ConnectAndReadGreetingAsync();
            Assert.StartsWith("250", await client.CommandAsync("EHLO client"));

            Assert.StartsWith("535 ", await client.CommandAsync("AUTH PLAIN " + Credentials("bob", "wrong")));
            Assert.StartsWith("454 ", await client.CommandAsync("AUTH PLAIN " + Credentials("alice", "secret")));
            Assert.StartsWith("235 ", await client.CommandAsync("AUTH PLAIN " + Credentials("bob", "secret")));

            var attempts = metrics.Of("smtp.server.authentications").ToArray();

            Assert.Equal(new object?[] { "failure", "error", "success" }, attempts.Select(attempt => attempt.Tags["outcome"]).ToArray());
            Assert.All(attempts, attempt => Assert.Equal("PLAIN", attempt.Tags["smtp.auth.mechanism"]));
        }

        [Fact]
        public async Task CommandsThatAreRefused_AreCountedByTheirReply()
        {
            using var metrics = new TestMeterFactory();

            await using var server = TestServer.Start(services: services => services.Add(metrics));

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.StartsWith("502 ", await client.CommandAsync("FOO"));
            Assert.StartsWith("501 ", await client.CommandAsync("RCPT TO:<to@example.com>"));
            Assert.StartsWith("250 ", await client.CommandAsync("NOOP"));

            Assert.Equal(new object?[] { 502, 501 }, metrics.Of("smtp.server.command.errors").Select(measurement => measurement.Tags["smtp.response.status_code"]).ToArray());
        }

        [Fact]
        public async Task FailureOfAService_IsLoggedAsAnErrorWithItsException()
        {
            var log = new TestLoggerFactory();
            var failure = new InvalidOperationException("the database is not available");
            var messageStore = new DelegatingTestMessageStore(_ => throw failure);

            await using var server = TestServer.Start(services: services =>
            {
                services.Add(log);
                services.Add((IMessageStore)messageStore);
            });

            using var client = await server.ConnectAndReadGreetingAsync();

            // the client is only told that the transaction failed, without a handler of ResponseException nobody got to know why
            Assert.StartsWith("554 ", await client.SendMessageAsync(Message));

            var entry = log.Find("ServiceFailed");

            Assert.NotNull(entry);
            Assert.Equal(LogLevel.Error, entry.Level);
            Assert.Same(failure, entry.Exception);
            Assert.Contains("554", entry.Message);
            Assert.Equal(SmtpServerDiagnostics.LogCategory, Assert.Single(log.Categories));
        }

        [Fact]
        public async Task FailedAuthentication_IsLoggedWithTheUserAndWithoutThePassword()
        {
            var log = new TestLoggerFactory();
            var userAuthenticator = new DelegatingUserAuthenticator((user, password) => false);

            await using var server = TestServer.Start(
                endpoint => endpoint.AllowUnsecureAuthentication(),
                services =>
                {
                    services.Add(log);
                    services.Add((IUserAuthenticator)userAuthenticator);
                });

            using var client = await server.ConnectAndReadGreetingAsync();
            Assert.StartsWith("250", await client.CommandAsync("EHLO client"));
            Assert.StartsWith("535 ", await client.CommandAsync("AUTH PLAIN " + Credentials("bob", "the-password")));
            Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));
            await server.WaitForEndedSessionsAsync(1);

            var entry = log.Find("AuthenticationFailed");

            Assert.NotNull(entry);
            Assert.Equal(LogLevel.Information, entry.Level);
            Assert.Contains("bob", entry.Message);
            Assert.Contains("127.0.0.1", entry.Message);
            Assert.DoesNotContain(log.Entries, e => e.Message.Contains("the-password", StringComparison.Ordinal) || e.Message.Contains(Credentials("bob", "the-password"), StringComparison.Ordinal));
        }

        [Fact]
        public async Task ServerAndSessions_AreLogged()
        {
            var log = new TestLoggerFactory();

            var server = TestServer.Start(services: services => services.Add(log));

            using (var client = await server.ConnectAndReadGreetingAsync())
            {
                Assert.StartsWith("502 ", await client.CommandAsync("FOO"));
                Assert.Equal("250 Ok", await client.SendMessageAsync(Message));
                Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));
            }

            await server.WaitForEndedSessionsAsync(1);
            await server.DisposeAsync();

            var events = log.Entries.Select(entry => $"{entry.Level} {entry.EventId.Name}").ToArray();

            Assert.Equal(
                new[]
                {
                    "Information ServerListening",
                    "Debug SessionStarted",
                    "Debug CommandRejected",
                    "Debug MessageStored",
                    "Debug SessionCompleted",
                    "Information ServerStoppedListening",
                    "Information ServerStopped",
                },
                events);
        }

        [Fact]
        public async Task LevelThatIsNotEnabled_IsNotLogged()
        {
            var log = new TestLoggerFactory { MinimumLevel = LogLevel.Information };

            var server = TestServer.Start(services: services => services.Add(log));

            using (var client = await server.ConnectAndReadGreetingAsync())
            {
                Assert.Equal("250 Ok", await client.SendMessageAsync(Message));
                Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));
            }

            await server.WaitForEndedSessionsAsync(1);
            await server.DisposeAsync();

            Assert.Equal(new[] { "ServerListening", "ServerStoppedListening", "ServerStopped" }, log.Entries.Select(entry => entry.EventId.Name).ToArray());
        }

        [Fact]
        public async Task ClientThatGoesAway_IsNotLoggedAsAnError()
        {
            var log = new TestLoggerFactory();

            await using var server = TestServer.Start(services: services => services.Add(log));

            using (var client = await server.ConnectAndReadGreetingAsync())
            {
                await client.BeginMessageAsync();

                // the connection is reset in the middle of a message
                client.Socket.LingerState = new System.Net.Sockets.LingerOption(true, 0);
            }

            await server.WaitForEndedSessionsAsync(1);

            Assert.DoesNotContain(log.Entries, entry => entry.Level >= LogLevel.Warning);
        }

        [Fact]
        public async Task FailingAccept_IsLoggedAsAWarning()
        {
            var log = new TestLoggerFactory();
            var clock = new TestTimeProvider();

            using var server = new SmtpServer(
                new SmtpServerOptionsBuilder().ServerName("localhost").Port(0).Build(),
                new SmtpServerServices { MessageStore = MessageStore.Null, EndpointListenerFactory = new FailingEndpointListenerFactory(), TimeProvider = clock, LoggerFactory = log });

            await server.StartAsync(TestContext.Current.CancellationToken);
            await clock.WaitForTimersAsync(1);
            await server.StopAsync(TestContext.Current.CancellationToken);

            var entry = log.Find("AcceptFailed");

            Assert.NotNull(entry);
            Assert.Equal(LogLevel.Warning, entry.Level);
            Assert.IsType<System.Net.Sockets.SocketException>(entry.Exception);
        }

        [Fact]
        public async Task SessionAndMessage_AreActivities_AndTheWorkOfTheStoreBelongsToTheMessage()
        {
            using var activities = new ActivityRecorder();
            string? activityOfTheStore = null;
            var messageStore = new DelegatingTestMessageStore(_ =>
            {
                activityOfTheStore = Activity.Current?.OperationName;

                return Task.CompletedTask;
            });

            await using var server = TestServer.Start(services: services => services.Add((IMessageStore)messageStore));

            using (var client = await server.ConnectAndReadGreetingAsync())
            {
                Assert.Equal("250 Ok", await client.SendMessageAsync(Message));
                Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));
            }

            await server.WaitForEndedSessionsAsync(1);
            Assert.True(await TestServer.WaitUntilAsync(() => activities.SessionOf(server.Port) != null), "the session has not been reported as an activity");

            var session = activities.SessionOf(server.Port)!;

            Assert.Equal(ActivityKind.Server, session.Kind);
            Assert.Equal("127.0.0.1", session.GetTagItem("client.address"));
            Assert.Equal("completed", session.GetTagItem("smtp.session.outcome"));
            Assert.Equal(ActivityStatusCode.Unset, session.Status);

            var message = Assert.Single(activities.Stopped, activity => activity.OperationName == "SMTP DATA" && activity.ParentSpanId == session.SpanId);

            Assert.Equal(session.TraceId, message.TraceId);
            Assert.Equal((long)Message.Length, message.GetTagItem("smtp.message.size"));
            Assert.Equal(1, message.GetTagItem("smtp.message.recipients"));
            Assert.Equal(250, message.GetTagItem("smtp.response.status_code"));
            Assert.Equal("SMTP DATA", activityOfTheStore);
        }

        [Fact]
        public async Task MessageThatFails_IsAnActivityWithAnError()
        {
            using var activities = new ActivityRecorder();
            var messageStore = new DelegatingTestMessageStore(_ => throw new InvalidOperationException("the database is not available"));

            await using var server = TestServer.Start(services: services => services.Add((IMessageStore)messageStore));

            using (var client = await server.ConnectAndReadGreetingAsync())
            {
                Assert.StartsWith("554 ", await client.SendMessageAsync(Message));
                Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));
            }

            await server.WaitForEndedSessionsAsync(1);
            Assert.True(await TestServer.WaitUntilAsync(() => activities.SessionOf(server.Port) != null), "the session has not been reported as an activity");

            var session = activities.SessionOf(server.Port)!;
            var message = Assert.Single(activities.Stopped, activity => activity.OperationName == "SMTP DATA" && activity.ParentSpanId == session.SpanId);

            Assert.Equal(ActivityStatusCode.Error, message.Status);
            Assert.Equal("the database is not available", message.StatusDescription);
            Assert.Equal(typeof(InvalidOperationException).FullName, message.GetTagItem("error.type"));
            Assert.Equal(554, message.GetTagItem("smtp.response.status_code"));
        }

        [Fact]
        public async Task LoggerAndMeter_AreTakenFromTheServiceProvider()
        {
            var log = new TestLoggerFactory();
            using var metrics = new TestMeterFactory();
            var options = new SmtpServerOptionsBuilder()
                .ServerName("localhost")
                .Endpoint(endpoint => endpoint.Endpoint(TestServer.LoopbackEndpoint))
                .Build();

            await using var server = TestServer.Start(options, services => services
                .AddSingleton(MessageStore.Null)
                .AddSingleton<ILoggerFactory>(log)
                .AddSingleton<IMeterFactory>(metrics));

            using var client = await server.ConnectAndReadGreetingAsync();
            Assert.Equal("250 Ok", await client.SendMessageAsync(Message));

            Assert.NotNull(log.Find("ServerListening"));
            Assert.Equal(1, metrics.Sum("smtp.server.messages"));
        }

        [Fact]
        public void Names_ArePublic()
        {
            // an application names them in its configuration, they must not change
            Assert.Equal(SmtpServerDiagnostics.MeterName, typeof(SmtpServer).Namespace);
            Assert.Equal(SmtpServerDiagnostics.ActivitySourceName, typeof(SmtpServer).Namespace);
            Assert.Equal(SmtpServerDiagnostics.LogCategory, typeof(SmtpServer).FullName);
        }

        static readonly AsyncLocal<string?> Ambient = new AsyncLocal<string?>();

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Sessions_DoNotBelongToTheCodeThatStartedTheServer(bool run)
        {
            using var activities = new ActivityRecorder();
            using var applicationSource = new ActivitySource("Tests.Application");
            using var applicationListener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == "Tests.Application",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            };

            ActivitySource.AddActivityListener(applicationListener);

            var port = 0;
            var listenerFactory = new EndpointListenerFactory();
            listenerFactory.EndpointStarted += (_, args) => port = ((System.Net.IPEndPoint)args.LocalEndPoint).Port;

            using var server = new SmtpServer(
                new SmtpServerOptionsBuilder().ServerName("localhost").Endpoint(endpoint => endpoint.Endpoint(TestServer.LoopbackEndpoint)).Build(),
                new SmtpServerServices { MessageStore = MessageStore.Null, EndpointListenerFactory = listenerFactory });

            var ambientOfTheSession = "not set";
            server.SessionCreated += (_, _) => ambientOfTheSession = Ambient.Value;

            ActivityTraceId startupTrace;
            Task completion;

            // the startup of the application, or the request of an administrator that starts the server
            using (var startup = applicationSource.StartActivity("startup"))
            {
                Assert.NotNull(startup);

                startupTrace = startup.TraceId;
                Ambient.Value = "state of the code that started the server";

                completion = run ? server.RunAsync(TestContext.Current.CancellationToken) : server.StartAsync(TestContext.Current.CancellationToken);
            }

            Ambient.Value = null;

            // a client connects, any time later
            using (var tcpClient = new System.Net.Sockets.TcpClient())
            {
                await tcpClient.ConnectAsync(System.Net.IPAddress.Loopback, port, TestContext.Current.CancellationToken);

                using var client = new TestClient(tcpClient);

                Assert.StartsWith("220 ", await client.ReadReplyAsync());
                Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));
            }

            Assert.True(await TestServer.WaitUntilAsync(() => activities.SessionOf(port) != null), "the session has not been reported as an activity");

            await server.StopAsync(new CancellationToken(true));
            await completion;

            // Every session of the server was a child of the activity that was current when the server was started: one trace
            // without an end, under a parent that ended long ago. And the handlers of the sessions saw the AsyncLocal values of that code.
            var session = activities.SessionOf(port)!;

            Assert.Null(session.ParentId);
            Assert.NotEqual(startupTrace, session.TraceId);
            Assert.Null(ambientOfTheSession);
        }
    }
}
