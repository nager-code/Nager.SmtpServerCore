namespace Nager.SmtpServerCore.Diagnostics
{
    /// <summary>
    /// The names under which the server reports its metrics and traces, e.g. for OpenTelemetry:
    /// <c>AddMeter(SmtpServerDiagnostics.MeterName)</c> and <c>AddSource(SmtpServerDiagnostics.ActivitySourceName)</c>.
    /// </summary>
    public static class SmtpServerDiagnostics
    {
        /// <summary>
        /// The name of the <see cref="System.Diagnostics.Metrics.Meter"/> of the server.
        /// </summary>
        public const string MeterName = "Nager.SmtpServerCore";

        /// <summary>
        /// The name of the <see cref="System.Diagnostics.ActivitySource"/> of the server.
        /// </summary>
        public const string ActivitySourceName = "Nager.SmtpServerCore";

        /// <summary>
        /// The category of the log messages of the server.
        /// </summary>
        public const string LogCategory = "Nager.SmtpServerCore.SmtpServer";
    }
}
