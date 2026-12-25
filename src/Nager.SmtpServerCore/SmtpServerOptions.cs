using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.Protocol;
using System;
using System.Collections.Generic;

namespace Nager.SmtpServerCore
{
    /// <summary>
    /// The options of an SMTP server, they are built with the <see cref="SmtpServerOptionsBuilder"/>.
    /// </summary>
    public sealed class SmtpServerOptions
    {
        internal SmtpServerOptions()
        {
        }

        /// <summary>
        /// Gets the maximum message size option.
        /// </summary>
        public MaxMessageSizeOptions MaxMessageSizeOptions { get; internal set; } = new MaxMessageSizeOptions(MaxMessageSizeHandling.Strict, SmtpServerOptionsBuilder.DefaultMaxMessageSize);

        /// <summary>
        /// The maximum number of concurrent SMTP sessions allowed.
        /// </summary>
        public int MaxConcurrentSessions { get; internal set; }

        /// <summary>
        /// The maximum number of retries before quitting the session.
        /// </summary>
        public int MaxRetryCount { get; internal set; }

        /// <summary>
        /// Gets the maximum number of recipients allowed for a single SMTP transaction.
        /// </summary>
        public int MaxRcptToCount { get; internal set; }

        /// <summary>
        /// The maximum number of authentication attempts.
        /// </summary>
        public int MaxAuthenticationAttempts { get; internal set; }

        /// <summary>
        /// Gets the SMTP server name.
        /// </summary>
        public string? ServerName { get; internal set; }

        /// <summary>
        /// Gets the collection of endpoints to listen on.
        /// </summary>
        public IReadOnlyList<EndpointDefinition> Endpoints => EndpointList;

        /// <summary>
        /// The endpoints, the builder adds to this list.
        /// </summary>
        internal List<EndpointDefinition> EndpointList { get; } = new List<EndpointDefinition>();

        /// <summary>
        /// Gets the commands that the application has added to the commands of SMTP.
        /// </summary>
        public IReadOnlyList<SmtpCommandDefinition> Commands => CommandList;

        internal List<SmtpCommandDefinition> CommandList { get; } = new List<SmtpCommandDefinition>();

        /// <summary>
        /// Gets the mechanisms that a client can authenticate with, in the order in which they are announced.
        /// </summary>
        public IReadOnlyList<AuthenticationMechanism> AuthenticationMechanisms { get; internal set; } = [AuthenticationMechanism.Plain, AuthenticationMechanism.Login];

        /// <summary>
        /// The commands of SMTP and the commands of the application, for the parser and the state machine of a session.
        /// </summary>
        internal SmtpCommandRegistry CommandRegistry { get; set; } = SmtpCommandRegistry.Default;

        /// <summary>
        /// The timeout to use when waiting for a command from the client.
        /// </summary>
        public TimeSpan CommandWaitTimeout { get; internal set; }

        /// <summary>
        /// Gets the maximum number of bytes a single command or authentication line may contain (excluding the terminating CRLF).
        /// A session that sends a longer line is closed with a "500 line too long" reply.
        /// This limit does not apply to the message content sent after the DATA command, use <see cref="MaxMessageSizeOptions"/> for that.
        /// </summary>
        public int MaxLineLength { get; internal set; }

        /// <summary>
        /// Gets a value indicating whether a message may contain a CR or LF that is not part of a CRLF.
        /// Such a message is rejected by default: a server or client that treats a single LF as the end of a line
        /// reads the content differently, which can be used to hide a second message inside the first one (SMTP smuggling).
        /// </summary>
        public bool AllowBareNewlines { get; internal set; }

        /// <summary>
        /// Gets the custom SMTP greeting message that the server sends immediately after a client connects,
        /// typically as the initial "220" response. The message can be dynamically generated based on the session context.
        /// If not set, a default greeting will be used (e.g., "220 mail.example.com ESMTP ready").
        /// </summary>
        public Func<ISessionContext, string>? CustomSmtpGreeting { get; internal set; }
    }
}
