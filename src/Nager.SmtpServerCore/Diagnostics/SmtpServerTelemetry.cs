using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Nager.SmtpServerCore.Net;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Text;
using System;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.IO;
using System.Net;
using System.Net.Sockets;

namespace Nager.SmtpServerCore.Diagnostics
{
    /// <summary>
    /// What a server reports about itself: log messages, metrics and activities. Nothing of it costs more than a check as long as nobody listens.
    /// </summary>
    /// <remarks>
    /// Telemetry observes the server, it must not change what the server does. Whoever listens can fail: a logging provider passes its
    /// exception on to whoever logs (its file cannot be written, it has been disposed with the host while the server still stops), and a
    /// listener for metrics or activities is code of the application as well. Such an exception ends here. There is no place left to
    /// report it to, and the server would otherwise answer a client differently, lose a session slot or not stop because nobody could be told.
    /// </remarks>
    internal sealed partial class SmtpServerTelemetry
    {
        internal const string Completed = "completed";
        internal const string Cancelled = "cancelled";
        internal const string Faulted = "faulted";

        static readonly ActivitySource ActivitySource = new ActivitySource(
            SmtpServerDiagnostics.ActivitySourceName,
            typeof(SmtpServerTelemetry).Assembly.GetName().Version?.ToString());

        readonly ILogger _logger;
        readonly SmtpServerInstruments _instruments;
        readonly TimeProvider _timeProvider;

        internal SmtpServerTelemetry(ILoggerFactory? loggerFactory, IMeterFactory? meterFactory, TimeProvider timeProvider)
        {
            _logger = (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger(SmtpServerDiagnostics.LogCategory);
            _instruments = SmtpServerInstruments.For(meterFactory);
            _timeProvider = timeProvider;
        }

        /// <summary>
        /// What is kept from the start of a session to its end.
        /// </summary>
        internal readonly struct SessionScope
        {
            internal SessionScope(Activity? activity, long started, int port)
            {
                Activity = activity;
                Started = started;
                Port = port;
            }

            internal Activity? Activity { get; }

            internal long Started { get; }

            internal int Port { get; }
        }

        internal SessionScope SessionStarted(SmtpSessionContext context)
        {
            var remoteEndPoint = GetEndPoint(context, EndpointListener.RemoteEndPointKey);
            var localEndPoint = GetEndPoint(context, EndpointListener.LocalEndPointKey) ?? context.EndpointDefinition.Endpoint;
            var port = (localEndPoint as IPEndPoint)?.Port ?? 0;

            var current = Activity.Current;
            Activity? activity = null;

            try
            {
                activity = ActivitySource.StartActivity("SMTP session", ActivityKind.Server);
                if (activity is { IsAllDataRequested: true })
                {
                    activity.SetTag("smtp.session.id", context.SessionId.ToString());
                    activity.SetTag("server.port", port);

                    if (remoteEndPoint is IPEndPoint client)
                    {
                        activity.SetTag("client.address", client.Address.ToString());
                        activity.SetTag("client.port", client.Port);
                    }
                }
            }
            catch (Exception)
            {
                // a listener failed when it was told about the activity: there is none, also not as the current one
                Activity.Current = current;
            }

            // the session is counted whatever happens to the log entry: its end counts it down again
            try
            {
                _instruments.ActiveSessions.Add(1, SmtpServerInstruments.Port(port));
            }
            catch (Exception)
            {
            }

            try
            {
                LogSessionStarted(context.SessionId, remoteEndPoint, localEndPoint);
            }
            catch (Exception)
            {
            }

            return new SessionScope(activity, _timeProvider.GetTimestamp(), port);
        }

        internal void SessionEnded(SmtpSessionContext context, in SessionScope scope, string outcome, Exception? exception)
        {
            var duration = _timeProvider.GetElapsedTime(scope.Started);

            try
            {
                _instruments.ActiveSessions.Add(-1, SmtpServerInstruments.Port(scope.Port));
            }
            catch (Exception)
            {
            }

            try
            {
                _instruments.SessionDuration.Record(duration.TotalSeconds, SmtpServerInstruments.Port(scope.Port), SmtpServerInstruments.Outcome(outcome));
            }
            catch (Exception)
            {
            }

            if (scope.Activity is { } activity)
            {
                activity.SetTag("smtp.session.outcome", outcome);

                if (exception != null)
                {
                    activity.SetStatus(ActivityStatusCode.Error, exception.Message);
                    activity.SetTag("error.type", exception.GetType().FullName);
                }

                Stop(activity);
            }

            switch (outcome)
            {
                case Completed:
                    try
                    {
                        LogSessionCompleted(context.SessionId, duration.TotalMilliseconds);
                    }
                    catch (Exception)
                    {
                    }

                    break;

                case Cancelled:
                    try
                    {
                        LogSessionCancelled(context.SessionId, duration.TotalMilliseconds);
                    }
                    catch (Exception)
                    {
                    }

                    break;

                default:
                    SessionFaulted(context, exception);
                    break;
            }
        }

        /// <summary>
        /// Reports a session that ended with an exception, also one that never got a slot.
        /// </summary>
        internal void SessionFaulted(SmtpSessionContext context, Exception? exception)
        {
            try
            {
                if (exception is IOException or SocketException)
                {
                    // the client went away, on the internet that is not worth more than a note
                    LogConnectionLost(context.SessionId, exception);
                    return;
                }

                if (exception != null && ReferenceEquals(exception, context.HandshakeFault))
                {
                    // The TLS handshake failed: plain text on a port that speaks TLS, a protocol version that is not offered, a client
                    // that does not trust the certificate. Every port scanner does that, it is nothing that the operator has to act on.
                    LogHandshakeFailed(context.SessionId, exception);
                    return;
                }

                LogSessionFaulted(context.SessionId, exception);
            }
            catch (Exception)
            {
            }
        }

        internal void ResponseException(SmtpSessionContext context, SmtpResponseException exception)
        {
            var replyCode = (int)exception.Response.ReplyCode;

            try
            {
                _instruments.CommandErrors.Add(1, SmtpServerInstruments.StatusCode(replyCode));
            }
            catch (Exception)
            {
            }

            try
            {
                if (exception.InnerException != null)
                {
                    // a service of the application failed, the client is only told that something went wrong
                    LogServiceFailed(context.SessionId, replyCode, exception.InnerException);
                    return;
                }

                LogCommandRejected(context.SessionId, replyCode, SingleLine.Escape(exception.Response.Message));
            }
            catch (Exception)
            {
            }
        }

        internal void Authenticated(SmtpSessionContext context, string method, string? user, bool? succeeded)
        {
            var outcome = succeeded switch { true => "success", false => "failure", null => "error" };

            try
            {
                _instruments.Authentications.Add(1, SmtpServerInstruments.Outcome(outcome), new System.Collections.Generic.KeyValuePair<string, object?>("smtp.auth.mechanism", method));
            }
            catch (Exception)
            {
            }

            // The name is what the client sent. With a line break in it, a client could write a log entry of its own choice,
            // e.g. the successful login of somebody else.
            user = SingleLine.Escape(user);

            try
            {
                if (succeeded == true)
                {
                    LogAuthenticationSucceeded(context.SessionId, user, method);
                }
                else if (succeeded == false)
                {
                    LogAuthenticationFailed(context.SessionId, user, method, GetEndPoint(context, EndpointListener.RemoteEndPointKey));
                }
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// Starts the activity of a message that is passed to the message store, what the store does is a part of it.
        /// </summary>
        internal static Activity? MessageStarted(SmtpSessionContext context)
        {
            var current = Activity.Current;

            try
            {
                var activity = ActivitySource.StartActivity("SMTP DATA", ActivityKind.Server);
                if (activity is { IsAllDataRequested: true })
                {
                    activity.SetTag("smtp.session.id", context.SessionId.ToString());
                    activity.SetTag("smtp.message.recipients", context.Transaction.To.Count);
                }

                return activity;
            }
            catch (Exception)
            {
                // a listener failed when it was told about the activity: there is none, also not as the current one
                Activity.Current = current;

                return null;
            }
        }

        /// <summary>
        /// Ends the activity of a message, the client has been answered.
        /// </summary>
        internal static void MessageActivityEnded(Activity? activity)
        {
            if (activity != null)
            {
                Stop(activity);
            }
        }

        /// <summary>
        /// Stops an activity and tells whoever listens.
        /// </summary>
        static void Stop(Activity activity)
        {
            var parent = activity.Parent;

            try
            {
                activity.Dispose();
            }
            catch (Exception)
            {
            }

            if (ReferenceEquals(Activity.Current, activity))
            {
                // the activity is over also when a listener failed to hear of it, what follows is not a part of it
                Activity.Current = parent;
            }
        }

        /// <summary>
        /// The message has not been received completely or is not accepted as it is, the store has not been asked to keep it.
        /// </summary>
        internal static void MessageNotReceived(Activity? activity, long size, Exception exception)
        {
            if (activity == null)
            {
                return;
            }

            activity.SetTag("smtp.message.size", size);

            if (exception is SmtpResponseException responseException)
            {
                activity.SetTag("smtp.response.status_code", (int)responseException.Response.ReplyCode);
                activity.SetStatus(ActivityStatusCode.Error, SingleLine.Escape(responseException.Response.Message));
            }
            else
            {
                activity.SetStatus(ActivityStatusCode.Error, exception.Message);
                activity.SetTag("error.type", exception.GetType().FullName);
            }
        }

        internal void MessageEnded(SmtpSessionContext context, Activity? activity, long size, SmtpResponse response, Exception? exception)
        {
            var replyCode = (int)response.ReplyCode;

            try
            {
                _instruments.Messages.Add(1, SmtpServerInstruments.StatusCode(replyCode));
            }
            catch (Exception)
            {
            }

            try
            {
                _instruments.MessageSize.Record(size);
            }
            catch (Exception)
            {
            }

            if (activity != null)
            {
                activity.SetTag("smtp.message.size", size);
                activity.SetTag("smtp.response.status_code", replyCode);

                if (exception != null)
                {
                    activity.SetStatus(ActivityStatusCode.Error, exception.Message);
                    activity.SetTag("error.type", exception.GetType().FullName);
                }
                else if (replyCode >= 400)
                {
                    activity.SetStatus(ActivityStatusCode.Error, SingleLine.Escape(response.Message));
                }
            }

            try
            {
                // The store has answered and may have kept the message. A log that fails here must not keep the client from
                // being told: it would send the message again.
                LogMessageStored(context.SessionId, size, context.Transaction.To.Count, replyCode);
            }
            catch (Exception)
            {
            }
        }

        internal void ServerListening(EndPoint endPoint, bool isSecure)
        {
            try
            {
                LogServerListening(endPoint, isSecure);
            }
            catch (Exception)
            {
            }
        }

        internal void ServerStoppedListening()
        {
            try
            {
                LogServerStoppedListening();
            }
            catch (Exception)
            {
            }
        }

        internal void ServerStopped()
        {
            try
            {
                LogServerStopped();
            }
            catch (Exception)
            {
            }
        }

        internal void AcceptFailed(EndPoint endPoint, TimeSpan retryDelay, Exception exception)
        {
            try
            {
                LogAcceptFailed(endPoint, retryDelay.TotalMilliseconds, exception);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// The connection of a client has been closed because of a limit per client. Every refusal is counted. The log gets an entry
        /// when the limiter says so: somebody who floods the server must not fill its log as well.
        /// </summary>
        /// <param name="context">The context with the connection of the client, it never became a session.</param>
        /// <param name="refusal">The reason why the client is not served.</param>
        /// <param name="refused">What there is to report about the client.</param>
        internal void ConnectionRefused(SmtpSessionContext context, ClientRefusal refusal, RefusedClient refused)
        {
            var reason = refusal switch
            {
                ClientRefusal.TooManySessions => "concurrency",
                ClientRefusal.TooManyConnections => "rate",
                _ => "locked",
            };

            var localEndPoint = GetEndPoint(context, EndpointListener.LocalEndPointKey) ?? context.EndpointDefinition.Endpoint;

            try
            {
                _instruments.RefusedConnections.Add(1, SmtpServerInstruments.Port((localEndPoint as IPEndPoint)?.Port ?? 0), SmtpServerInstruments.Reason(reason));
            }
            catch (Exception)
            {
            }

            if (refused.Report == false)
            {
                return;
            }

            try
            {
                LogConnectionRefused(RemoteAddress(context), localEndPoint, reason, refused.Client.ToString(), refused.Unreported);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// The address of a client has been locked, too many logins from it have failed.
        /// </summary>
        /// <param name="context">The session with the failure that the address has been locked for.</param>
        /// <param name="client">What the server tells the client by.</param>
        internal void ClientLocked(SmtpSessionContext context, ClientKey client)
        {
            try
            {
                _instruments.ClientLocks.Add(1);
            }
            catch (Exception)
            {
            }

            try
            {
                LogClientLocked(
                    client.ToString(),
                    context.ServerOptions.AuthenticationFailuresPerClientPeriod.TotalSeconds,
                    context.ServerOptions.MaxAuthenticationFailuresPerClient,
                    RemoteAddress(context),
                    context.SessionId);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// A session is ended because the server has refused too many of its commands. Every such session is counted. The log gets an
        /// entry when the limiter says so: a client can have a session ended like this with every connection that it may open.
        /// </summary>
        /// <param name="context">The session.</param>
        /// <param name="report">true if the log gets an entry.</param>
        /// <param name="unreported">The number of such sessions of the client that the log got no entry for since the last one.</param>
        internal void TooManyErrors(SmtpSessionContext context, bool report, int unreported)
        {
            try
            {
                var localEndPoint = GetEndPoint(context, EndpointListener.LocalEndPointKey) ?? context.EndpointDefinition.Endpoint;

                _instruments.SessionsEndedForErrors.Add(1, SmtpServerInstruments.Port((localEndPoint as IPEndPoint)?.Port ?? 0));
            }
            catch (Exception)
            {
            }

            if (report == false)
            {
                return;
            }

            try
            {
                LogTooManyErrors(context.SessionId, context.Errors, RemoteAddress(context), unreported);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// The address of the client in the form in which the limits per client count it: a client that reaches an endpoint for
        /// both protocols over IPv4 is reported as an IPv4 address, not as one that is mapped to IPv6.
        /// </summary>
        static IPAddress? RemoteAddress(SmtpSessionContext context)
        {
            return context.RemoteAddress is { } address ? ClientKey.Normalize(address) : null;
        }

        internal void SessionServicesNotReleased(SmtpSessionContext context, Exception exception)
        {
            try
            {
                LogSessionServicesNotReleased(context.SessionId, exception);
            }
            catch (Exception)
            {
            }
        }

        /// <summary>
        /// A handler of the application for an event of the server failed. Nobody waits for such a handler, the log is where its exception goes.
        /// </summary>
        /// <param name="context">The session the event has been raised for.</param>
        /// <param name="eventName">The name of the event.</param>
        /// <param name="exception">The exception of the handler.</param>
        internal void EventHandlerFailed(SmtpSessionContext context, string eventName, Exception exception)
        {
            try
            {
                LogEventHandlerFailed(context.SessionId, eventName, exception);
            }
            catch (Exception)
            {
            }
        }

        static EndPoint? GetEndPoint(SmtpSessionContext context, string key)
        {
            return context.Properties.TryGetValue(key, out var value) ? value as EndPoint : null;
        }

        [LoggerMessage(1, LogLevel.Information, "The SMTP server listens on {EndPoint} (secure: {IsSecure}).", EventName = "ServerListening")]
        partial void LogServerListening(EndPoint endPoint, bool isSecure);

        [LoggerMessage(2, LogLevel.Information, "The SMTP server has stopped listening.", EventName = "ServerStoppedListening")]
        partial void LogServerStoppedListening();

        [LoggerMessage(3, LogLevel.Information, "The SMTP server has stopped, all sessions have ended.", EventName = "ServerStopped")]
        partial void LogServerStopped();

        [LoggerMessage(4, LogLevel.Warning, "A connection on {EndPoint} could not be accepted, the next attempt follows in {RetryDelay} ms.", EventName = "AcceptFailed")]
        partial void LogAcceptFailed(EndPoint endPoint, double retryDelay, Exception exception);

        [LoggerMessage(10, LogLevel.Debug, "Session {SessionId} started, {RemoteEndPoint} is connected to {LocalEndPoint}.", EventName = "SessionStarted")]
        partial void LogSessionStarted(Guid sessionId, EndPoint? remoteEndPoint, EndPoint? localEndPoint);

        [LoggerMessage(11, LogLevel.Debug, "Session {SessionId} completed after {Duration} ms.", EventName = "SessionCompleted")]
        partial void LogSessionCompleted(Guid sessionId, double duration);

        [LoggerMessage(12, LogLevel.Debug, "Session {SessionId} has been cancelled after {Duration} ms.", EventName = "SessionCancelled")]
        partial void LogSessionCancelled(Guid sessionId, double duration);

        [LoggerMessage(13, LogLevel.Debug, "Session {SessionId} lost its connection.", EventName = "ConnectionLost")]
        partial void LogConnectionLost(Guid sessionId, Exception? exception);

        [LoggerMessage(14, LogLevel.Error, "Session {SessionId} failed.", EventName = "SessionFaulted")]
        partial void LogSessionFaulted(Guid sessionId, Exception? exception);

        [LoggerMessage(15, LogLevel.Warning, "The services of session {SessionId} could not be released.", EventName = "SessionServicesNotReleased")]
        partial void LogSessionServicesNotReleased(Guid sessionId, Exception exception);

        [LoggerMessage(16, LogLevel.Debug, "Session {SessionId}: the TLS handshake with the client failed.", EventName = "HandshakeFailed")]
        partial void LogHandshakeFailed(Guid sessionId, Exception? exception);

        [LoggerMessage(17, LogLevel.Error, "Session {SessionId}: a handler of the application for the {Event} event failed.", EventName = "EventHandlerFailed")]
        partial void LogEventHandlerFailed(Guid sessionId, string @event, Exception exception);

        [LoggerMessage(20, LogLevel.Debug, "Session {SessionId}: a command has been answered with {ReplyCode} {Message}.", EventName = "CommandRejected")]
        partial void LogCommandRejected(Guid sessionId, int replyCode, string? message);

        [LoggerMessage(21, LogLevel.Error, "Session {SessionId}: a service of the application failed, the client has been answered with {ReplyCode}.", EventName = "ServiceFailed")]
        partial void LogServiceFailed(Guid sessionId, int replyCode, Exception exception);

        [LoggerMessage(22, LogLevel.Warning, "Session {SessionId}: the session is ended, the server has refused {Errors} of its commands. The client is {RemoteAddress}, {Unreported} more session(s) of it that ended like this have not been logged since the last entry.", EventName = "TooManyErrors")]
        partial void LogTooManyErrors(Guid sessionId, int errors, IPAddress? remoteAddress, int unreported);

        [LoggerMessage(30, LogLevel.Debug, "Session {SessionId}: {User} authenticated with {Method}.", EventName = "AuthenticationSucceeded")]
        partial void LogAuthenticationSucceeded(Guid sessionId, string? user, string method);

        [LoggerMessage(31, LogLevel.Information, "Session {SessionId}: the authentication of {User} with {Method} failed, the client is {RemoteEndPoint}.", EventName = "AuthenticationFailed")]
        partial void LogAuthenticationFailed(Guid sessionId, string? user, string method, EndPoint? remoteEndPoint);

        [LoggerMessage(50, LogLevel.Warning, "A connection from {RemoteAddress} to {LocalEndPoint} has been refused: {Reason}. The limit applies to {Client}, {Unreported} more refusal(s) have not been logged since the last entry for it.", EventName = "ConnectionRefused")]
        partial void LogConnectionRefused(IPAddress? remoteAddress, EndPoint localEndPoint, string reason, string client, int unreported);

        [LoggerMessage(51, LogLevel.Warning, "The client {Client} is locked for {Period} s, {Failures} logins from it have failed. The last one came from {RemoteAddress} in session {SessionId}.", EventName = "ClientLocked")]
        partial void LogClientLocked(string client, double period, int failures, IPAddress? remoteAddress, Guid sessionId);

        [LoggerMessage(40, LogLevel.Debug, "Session {SessionId}: a message of {Size} bytes for {Recipients} recipient(s) has been answered with {ReplyCode}.", EventName = "MessageStored")]
        partial void LogMessageStored(Guid sessionId, long size, int recipients, int replyCode);
    }
}
