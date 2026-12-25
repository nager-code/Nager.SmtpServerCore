using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nager.SmtpServerCore.Diagnostics;
using Nager.SmtpServerCore.Mail;
using Nager.SmtpServerCore.Net;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Storage;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies that telemetry observes the server and does not change what it does: a log, a listener for metrics or a listener for
    /// activities that fails does not change a reply, does not end a session, does not lose a session slot and does not keep the server
    /// from accepting or from stopping.
    /// </summary>
    public sealed class TelemetryFailureTests
    {
        static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(5);

        static CancellationToken Cancellation => TestContext.Current.CancellationToken;

        // ---------------------------------------------------------------------------------------------------------------
        // a session
        // ---------------------------------------------------------------------------------------------------------------

        /// <summary>
        /// A filter whose directory is not available for one of the recipients.
        /// </summary>
        sealed class FilterThatFailsForOneRecipient : IMailboxFilter
        {
            public Task<MailboxFilterResult> CanAcceptFromAsync(ISessionContext context, IMailbox from, long size, CancellationToken cancellationToken)
            {
                return Task.FromResult(MailboxFilterResult.Accepted);
            }

            public Task<MailboxFilterResult> CanDeliverToAsync(ISessionContext context, IMailbox to, IMailbox from, CancellationToken cancellationToken)
            {
                if (to.User == "broken")
                {
                    throw new InvalidOperationException("the directory is not available");
                }

                return Task.FromResult(MailboxFilterResult.Accepted);
            }
        }

        sealed class CountingStore : MessageStore
        {
            int _messages;

            public int Messages => Volatile.Read(ref _messages);

            public override Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer, CancellationToken cancellationToken)
            {
                Interlocked.Increment(ref _messages);

                return Task.FromResult(SmtpResponse.Ok);
            }
        }

        /// <summary>
        /// A listener for the metrics of one server that fails with every value that is reported to it.
        /// </summary>
        sealed class FailingMeterFactory : IMeterFactory
        {
            readonly MeterListener _listener = new MeterListener();
            readonly Lock _gate = new Lock();
            Meter? _meter;
            int _values;

            public FailingMeterFactory()
            {
                // every server of the process has a meter of this name, the listener fails for the one of this test only
                _listener.InstrumentPublished = (instrument, listener) =>
                {
                    if (ReferenceEquals(instrument.Meter, _meter))
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                };

                _listener.SetMeasurementEventCallback<long>((_, _, _, _) => Fail());
                _listener.SetMeasurementEventCallback<double>((_, _, _, _) => Fail());
                _listener.Start();
            }

            /// <summary>The number of values that the server has tried to report.</summary>
            public int Values => Volatile.Read(ref _values);

            public Meter Create(MeterOptions options)
            {
                lock (_gate)
                {
                    return _meter ??= new Meter(options.Name, options.Version, options.Tags, this);
                }
            }

            public void Dispose()
            {
                _listener.Dispose();
                _meter?.Dispose();
            }

            void Fail()
            {
                Interlocked.Increment(ref _values);

                throw new InvalidOperationException("the value could not be exported");
            }
        }

        /// <summary>
        /// A listener for activities that fails when it is told that an activity of one server has ended. All servers of the process
        /// report to the same source, the activities of the other tests are left alone.
        /// </summary>
        sealed class FailingActivityListener : IDisposable
        {
            readonly ActivityListener _listener;
            readonly ConcurrentDictionary<string, bool> _sessions = new ConcurrentDictionary<string, bool>();
            int _activities;

            public FailingActivityListener(SmtpServer server)
            {
                server.SessionCreated += (_, args) => _sessions[args.Context.SessionId.ToString()] = true;

                _listener = new ActivityListener
                {
                    ShouldListenTo = source => source.Name == SmtpServerDiagnostics.ActivitySourceName,
                    Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                    ActivityStopped = activity =>
                    {
                        if (activity.GetTagItem("smtp.session.id") is string session && _sessions.ContainsKey(session))
                        {
                            Interlocked.Increment(ref _activities);

                            throw new InvalidOperationException("the activity could not be exported");
                        }
                    },
                };

                ActivitySource.AddActivityListener(_listener);
            }

            /// <summary>The number of activities that the server has tried to report.</summary>
            public int Activities => Volatile.Read(ref _activities);

            public void Dispose() => _listener.Dispose();
        }

        const string RightCredentials = "AHVzZXIAcGFzc3dvcmQ=";
        const string WrongCredentials = "AHVzZXIAd3Jvbmc=";

        /// <summary>
        /// A session that does everything that is reported: it logs in, with the wrong password first, sends a message to a recipient
        /// that the filter fails for and to one that is accepted, and sends a command that the server does not know.
        /// </summary>
        /// <returns>What the client has been told, the last entry is null when the server has closed the connection.</returns>
        static async Task<List<string?>> TalkAsync(TestServer server)
        {
            using var client = await server.ConnectAsync();

            var replies = new List<string?> { await client.ReadReplyAsync() };

            string[] commands =
            [
                "EHLO client.example.com",
                $"AUTH PLAIN {WrongCredentials}",
                $"AUTH PLAIN {RightCredentials}",
                "MAIL FROM:<sender@example.com>",
                "RCPT TO:<broken@example.com>",
                "RCPT TO:<recipient@example.com>",
                "DATA",
                "Subject: test\r\n\r\nHello World\r\n.",
                "FOO",
                "QUIT",
            ];

            foreach (var command in commands)
            {
                replies.Add(await client.CommandAsync(command));
            }

            replies.Add(await client.ReadReplyAsync());

            return replies;
        }

        sealed class Observed
        {
            public required TestServer Server { get; init; }

            public required CountingStore Store { get; init; }

            public ConcurrentQueue<string> Ended { get; } = new ConcurrentQueue<string>();
        }

        static Observed Start(Action<TestServices> telemetry)
        {
            var store = new CountingStore();

            var server = TestServer.Start(
                endpoint => endpoint.AllowUnsecureAuthentication(),
                services =>
                {
                    services.Add(store);
                    services.Add(new FilterThatFailsForOneRecipient());
                    services.Add(new MockUserAuthenticator("user", "password"));

                    telemetry(services);
                });

            var observed = new Observed { Server = server, Store = store };

            server.Server.SessionCompleted += (_, _) => observed.Ended.Enqueue("completed");
            server.Server.SessionCancelled += (_, _) => observed.Ended.Enqueue("cancelled");
            server.Server.SessionFaulted += (_, _) => observed.Ended.Enqueue("faulted");

            return observed;
        }

        /// <summary>
        /// What the client is told by a server that nobody observes.
        /// </summary>
        static async Task<List<string?>> TalkToAServerWithoutTelemetryAsync()
        {
            var observed = Start(_ => { });

            await using var server = observed.Server;

            var replies = await TalkAsync(server);

            // the session of these tests is one that gets somewhere
            Assert.Equal(12, replies.Count);
            Assert.StartsWith("220 ", replies[0]);
            Assert.StartsWith("535 ", replies[2]);
            Assert.StartsWith("235 ", replies[3]);
            Assert.StartsWith("451 ", replies[5]);
            Assert.StartsWith("354 ", replies[7]);
            Assert.Equal("250 Ok", replies[8]);
            Assert.StartsWith("502 ", replies[9]);
            Assert.StartsWith("221 ", replies[10]);
            Assert.Null(replies[11]);

            return replies;
        }

        static async Task AssertTheSessionIsWhatItIsWithoutTelemetryAsync(Observed observed, List<string?> expected)
        {
            var replies = await TalkAsync(observed.Server);

            Assert.Equal(expected, replies);

            await observed.Server.WaitForEndedSessionsAsync(1);

            // the application is told how the session ended, once, and the message has been stored once
            Assert.Equal(["completed"], observed.Ended);
            Assert.Equal(1, observed.Store.Messages);

            // and the server serves the next client
            using var next = await observed.Server.ConnectAndReadGreetingAsync();

            Assert.StartsWith("221 ", await next.CommandAsync("QUIT"));
        }

        [Theory]
        [InlineData("SessionStarted")]
        [InlineData("AuthenticationFailed")]
        [InlineData("AuthenticationSucceeded")]
        [InlineData("ServiceFailed")]
        [InlineData("MessageStored")]
        [InlineData("CommandRejected")]
        [InlineData("SessionCompleted")]
        [InlineData(null)]
        public async Task LogThatFails_ChangesNothingAboutASession(string? failingEvent)
        {
            var expected = await TalkToAServerWithoutTelemetryAsync();

            var logs = new FailingLoggerFactory(failingEvent);
            using var meters = new TestMeterFactory();

            var observed = Start(services =>
            {
                services.Add(logs);
                services.Add(meters);
            });

            await using var server = observed.Server;

            // SessionStarted: the session ended before its greeting. MessageStored: the store had kept the message and the client
            // was not told, it sends the message again. SessionCompleted: the application was not told that the session is over.
            await AssertTheSessionIsWhatItIsWithoutTelemetryAsync(observed, expected);

            if (failingEvent != null)
            {
                Assert.Contains(failingEvent, logs.Events);
            }

            // the log is not the only thing that is told about a session: a session that is over is not counted as an active one
            await server.WaitForEndedSessionsAsync(2);

            Assert.Equal(0, meters.Sum("smtp.server.active_sessions"));
            Assert.Equal(2, meters.Of("smtp.server.session.duration").Count());
        }

        [Fact]
        public async Task ListenerForMetricsThatFails_ChangesNothingAboutASession()
        {
            var expected = await TalkToAServerWithoutTelemetryAsync();

            using var meters = new FailingMeterFactory();

            var observed = Start(services => services.Add(meters));

            await using var server = observed.Server;

            await AssertTheSessionIsWhatItIsWithoutTelemetryAsync(observed, expected);

            // sessions, their duration, the logins, the errors and the message have been reported, all of it failed
            Assert.True(meters.Values >= 8, $"{meters.Values} values have been reported");
        }

        [Fact]
        public async Task ListenerForActivitiesThatFails_ChangesNothingAboutASession()
        {
            var expected = await TalkToAServerWithoutTelemetryAsync();

            var observed = Start(_ => { });

            await using var server = observed.Server;

            using var activities = new FailingActivityListener(server.Server);

            Activity? current = null;

            // what the application does after a message is not a part of the activity of that message
            server.Server.SessionCompleted += (_, _) => current = Activity.Current;

            await AssertTheSessionIsWhatItIsWithoutTelemetryAsync(observed, expected);

            // the message and the session
            Assert.True(await TestServer.WaitUntilAsync(() => activities.Activities >= 2), $"{activities.Activities} activities have been reported");
            Assert.Null(current);
        }

        // ---------------------------------------------------------------------------------------------------------------
        // the server
        // ---------------------------------------------------------------------------------------------------------------

        static SmtpServerOptions Options(int maxConcurrentSessions = 100)
        {
            return new SmtpServerOptionsBuilder()
                .ServerName("localhost")
                .MaxConcurrentSessions(maxConcurrentSessions)
                .Endpoint(endpoint => endpoint.Endpoint(TestServer.LoopbackEndpoint))
                .Build();
        }

        static async Task<bool> CanConnectAsync(int port)
        {
            try
            {
                using var tcpClient = new TcpClient();
                await tcpClient.ConnectAsync(IPAddress.Loopback, port, Cancellation);

                return true;
            }
            catch (SocketException)
            {
                return false;
            }
        }

        /// <summary>
        /// A factory that knows the port of its endpoint and how often an endpoint has been closed.
        /// </summary>
        sealed class ListenerFactory : EndpointListenerFactory
        {
            int _stopped;

            public ListenerFactory()
            {
                EndpointStarted += (_, args) => Port = ((IPEndPoint)args.LocalEndPoint).Port;
                EndpointStopped += (_, _) => Interlocked.Increment(ref _stopped);
            }

            public int Port { get; private set; }

            public int Stopped => Volatile.Read(ref _stopped);

            public async Task<TestClient> ConnectAndReadGreetingAsync()
            {
                var tcpClient = new TcpClient();
                await tcpClient.ConnectAsync(IPAddress.Loopback, Port, Cancellation);

                var client = new TestClient(tcpClient);

                Assert.StartsWith("220 ", await client.ReadReplyAsync());

                return client;
            }
        }

        [Fact]
        public async Task LogThatFailsWhenTheServerStartsToListen_DoesNotFailTheStart()
        {
            var listenerFactory = new ListenerFactory();
            var logs = new FailingLoggerFactory("ServerListening");

            using var server = new SmtpServer(Options(), new SmtpServerServices { MessageStore = MessageStore.Null, EndpointListenerFactory = listenerFactory, LoggerFactory = logs });

            // The endpoint is open when the server says so in its log. The start failed with the exception of the log and left the
            // endpoint open: nothing accepted its connections, and StopAsync and ShutdownTask of this server never completed.
            await server.StartAsync(Cancellation);

            Assert.Contains("ServerListening", logs.Events);

            using (var client = await listenerFactory.ConnectAndReadGreetingAsync())
            {
                Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));
            }

            await server.StopAsync(Cancellation).WaitAsync(WaitTimeout, Cancellation);

            Assert.True(server.ShutdownTask.IsCompleted);
            Assert.Equal(1, listenerFactory.Stopped);
            Assert.False(await CanConnectAsync(listenerFactory.Port), "the endpoint is still open");
        }

        [Theory]
        [InlineData("ServerStoppedListening")]
        [InlineData("ServerStopped")]
        [InlineData(null)]
        public async Task LogThatFailsWhenTheServerStops_DoesNotKeepTheServerFromStoppingCompletely(string? failingEvent)
        {
            var listenerFactory = new ListenerFactory();
            var logs = new FailingLoggerFactory(failingEvent);

            using var server = new SmtpServer(Options(), new SmtpServerServices { MessageStore = MessageStore.Null, EndpointListenerFactory = listenerFactory, LoggerFactory = logs });

            await server.StartAsync(Cancellation);

            // a client that is connected when the server is stopped, it may finish
            using var client = await listenerFactory.ConnectAndReadGreetingAsync();

            var stop = server.StopAsync(Cancellation);

            // the server has stopped listening and says so, to whoever waits for it as well
            Assert.True(await TestServer.WaitUntilAsync(() => logs.Events.Contains("ServerStoppedListening")), "the server has not stopped listening");

            await server.ShutdownTask.WaitAsync(WaitTimeout, Cancellation);

            // The server waits for its sessions. The exception of the log ended the stop: the task of StopAsync failed while the
            // session was still active, and ShutdownTask never completed.
            await Task.Delay(200, Cancellation);

            Assert.False(stop.IsCompleted, $"the server has not waited for its session, the status of its task: {stop.Status}");
            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));
            Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));

            // and that the log failed is not a failure of the stop
            await stop.WaitAsync(WaitTimeout, Cancellation);

            Assert.Contains("ServerStopped", logs.Events);
            Assert.False(await CanConnectAsync(listenerFactory.Port), "the endpoint is still open");
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task LogThatFailsForAConnectionThatCouldNotBeAccepted_DoesNotStopTheEndpointFromAccepting(bool handlerFailsToo)
        {
            // the process cannot open any more connections, every accept fails
            var listenerFactory = new FailingEndpointListenerFactory();
            var logs = new FailingLoggerFactory(handlerFailsToo ? "EventHandlerFailed" : "AcceptFailed");

            using var server = new SmtpServer(Options(), new SmtpServerServices { MessageStore = MessageStore.Null, EndpointListenerFactory = listenerFactory, LoggerFactory = logs });

            if (handlerFailsToo)
            {
                // the handler of the application fails, and so does the log that this is reported to
                server.SessionFaulted += (_, _) => throw new InvalidOperationException("the handler of the application failed");
            }

            await server.StartAsync(Cancellation);

            // The server tries again, after 10 ms, then 20 ms and so on. The exception of the log ended the loop that accepts
            // the connections: the endpoint stayed open and nothing accepted its connections for the rest of the process.
            Assert.True(await TestServer.WaitUntilAsync(() => listenerFactory.AcceptCalls >= 4), $"the server has tried to accept a connection {listenerFactory.AcceptCalls} time(s)");

            Assert.Contains(handlerFailsToo ? "EventHandlerFailed" : "AcceptFailed", logs.Events);
            Assert.False(server.ShutdownTask.IsCompleted, "the server has stopped listening on its own");

            await server.StopAsync(Cancellation).WaitAsync(WaitTimeout, Cancellation);
        }

        /// <summary>
        /// A store that lives as long as its session and fails when it is released.
        /// </summary>
        sealed class StoreThatCannotBeReleased : IMessageStore, IDisposable
        {
            public Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, Stream message, CancellationToken cancellationToken)
            {
                return Task.FromResult(SmtpResponse.Ok);
            }

            public void Dispose() => throw new InvalidOperationException("the store cannot be released");
        }

        [Fact]
        public async Task SessionSlot_IsReleased_WhenReportingThatTheServicesCouldNotBeReleasedFails()
        {
            var logs = new FailingLoggerFactory("SessionServicesNotReleased");

            // one session at a time
            await using var server = TestServer.Start(
                Options(maxConcurrentSessions: 1),
                services =>
                {
                    services.AddSingleton<ILoggerFactory>(logs);
                    services.AddScoped<IMessageStore, StoreThatCannotBeReleased>();
                });

            using (var client = await server.ConnectAndReadGreetingAsync())
            {
                // the store of the session is created
                Assert.Equal("250 Ok", await client.SendMessageAsync());
                Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));
                Assert.Null(await client.ReadReplyAsync());
            }

            Assert.True(await TestServer.WaitUntilAsync(() => logs.Events.Contains("SessionServicesNotReleased")), "the failure of the store has not been logged");

            // The only slot of the server has been released: with the exception of the log it was not, and the server
            // accepted every further connection without ever serving it.
            using var next = await server.ConnectAsync();

            Assert.Equal("220 localhost ESMTP ready", await next.ReadReplyAsync(TimeSpan.FromSeconds(3)));
            Assert.StartsWith("221 ", await next.CommandAsync("QUIT"));
        }
    }
}
