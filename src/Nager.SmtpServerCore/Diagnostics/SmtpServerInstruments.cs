using System.Collections.Generic;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;

namespace Nager.SmtpServerCore.Diagnostics
{
    /// <summary>
    /// The instruments of the server, they exist once for a meter however many servers report to it.
    /// </summary>
    internal sealed class SmtpServerInstruments
    {
        static readonly string? Version = typeof(SmtpServerInstruments).Assembly.GetName().Version?.ToString();
        static readonly Meter DefaultMeter = new Meter(SmtpServerDiagnostics.MeterName, Version);
        static readonly ConditionalWeakTable<Meter, SmtpServerInstruments> Cache = new ConditionalWeakTable<Meter, SmtpServerInstruments>();

        SmtpServerInstruments(Meter meter)
        {
            ActiveSessions = meter.CreateUpDownCounter<long>(
                "smtp.server.active_sessions",
                "{session}",
                "The number of sessions that are running.");

            SessionDuration = meter.CreateHistogram(
                "smtp.server.session.duration",
                "s",
                "The duration of the sessions.",
                advice: new InstrumentAdvice<double> { HistogramBucketBoundaries = [0.01, 0.05, 0.1, 0.5, 1, 5, 10, 30, 60, 120, 300] });

            Messages = meter.CreateCounter<long>(
                "smtp.server.messages",
                "{message}",
                "The number of messages that have been passed to the message store, by the reply to the client.");

            MessageSize = meter.CreateHistogram(
                "smtp.server.message.size",
                "By",
                "The size of the messages that have been passed to the message store.",
                advice: new InstrumentAdvice<long> { HistogramBucketBoundaries = [1_024, 10_240, 102_400, 1_048_576, 5_242_880, 10_485_760, 26_214_400, 52_428_800, 104_857_600] });

            Authentications = meter.CreateCounter<long>(
                "smtp.server.authentications",
                "{attempt}",
                "The number of authentication attempts, by their outcome.");

            CommandErrors = meter.CreateCounter<long>(
                "smtp.server.command.errors",
                "{command}",
                "The number of commands that the server refused, timeouts and failures of the services of the application, by the reply to the client.");

            RefusedConnections = meter.CreateCounter<long>(
                "smtp.server.refused_connections",
                "{connection}",
                "The number of connections that have been closed because of a limit per client, by the reason.");

            SessionsEndedForErrors = meter.CreateCounter<long>(
                "smtp.server.session.too_many_errors",
                "{session}",
                "The number of sessions that have been ended because the server refused too many of their commands.");

            ClientLocks = meter.CreateCounter<long>(
                "smtp.server.client.locks",
                "{lock}",
                "The number of times that the address of a client has been locked because of logins that failed.");
        }

        internal UpDownCounter<long> ActiveSessions { get; }

        internal Histogram<double> SessionDuration { get; }

        internal Counter<long> Messages { get; }

        internal Histogram<long> MessageSize { get; }

        internal Counter<long> Authentications { get; }

        internal Counter<long> CommandErrors { get; }

        internal Counter<long> RefusedConnections { get; }

        internal Counter<long> SessionsEndedForErrors { get; }

        internal Counter<long> ClientLocks { get; }

        /// <summary>
        /// Returns the instruments of the meter of the factory, or of the meter of the library when the application has no factory.
        /// </summary>
        /// <param name="meterFactory">The meter factory of the application.</param>
        /// <returns>The instruments to report to.</returns>
        internal static SmtpServerInstruments For(IMeterFactory? meterFactory)
        {
            var meter = meterFactory?.Create(new MeterOptions(SmtpServerDiagnostics.MeterName) { Version = Version }) ?? DefaultMeter;

            return Cache.GetValue(meter, static meter => new SmtpServerInstruments(meter));
        }

        internal static KeyValuePair<string, object?> Port(int port) => new KeyValuePair<string, object?>("server.port", port);

        internal static KeyValuePair<string, object?> StatusCode(int replyCode) => new KeyValuePair<string, object?>("smtp.response.status_code", replyCode);

        internal static KeyValuePair<string, object?> Outcome(string outcome) => new KeyValuePair<string, object?>("outcome", outcome);

        internal static KeyValuePair<string, object?> Reason(string reason) => new KeyValuePair<string, object?>("smtp.refusal.reason", reason);
    }
}
