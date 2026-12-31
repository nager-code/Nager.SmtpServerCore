using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.Protocol;
using System;
using System.Collections.Generic;
using System.Net;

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
        /// Gets the maximum number of commands of a session that the server may have refused before it ends the session (421), 0 for no limit.
        /// A message that is accepted gives the client the whole number again.
        /// </summary>
        /// <remarks>
        /// Every command counts that is answered with a negative reply (4xx or 5xx): a command that is not understood or not expected,
        /// a sender or a recipient that the <see cref="Storage.IMailboxFilter"/> refuses, a login that fails, a message that is rejected.
        /// The recipients beyond <see cref="MaxRcptToCount"/> do not count, a client cannot know that limit.
        /// <see cref="MaxRetryCount"/> only counts commands that fail one after the other, and a recipient that is refused is not one of them:
        /// without this limit a client can try as many addresses in one session as it likes.
        /// </remarks>
        public int MaxErrorsPerSession { get; internal set; }

        /// <summary>
        /// Gets the maximum number of sessions that one client may have at the same time, 0 for no limit.
        /// A client that connects once more is told to come back later (421) and its connection is closed.
        /// </summary>
        /// <remarks>
        /// A client is told from another by its address, with IPv6 by its /64 network. Without this limit one address can take
        /// all the sessions of the server (<see cref="MaxConcurrentSessions"/>) and nobody else is served.
        /// The limits per client do not apply to the <see cref="TrustedNetworks"/>, and not to a client whose address is not known:
        /// an own <see cref="Net.IEndpointListener"/> reports it with <see cref="Net.EndpointListener.RemoteEndPointKey"/>.
        /// A session counts until the server has closed its connection, which is a moment after the application has been told
        /// that the session ended.
        /// </remarks>
        public int MaxConcurrentSessionsPerClient { get; internal set; }

        /// <summary>
        /// Gets the maximum number of connections that one client may open within <see cref="ConnectionsPerClientPeriod"/>, 0 for no limit.
        /// A client that connects once more is told to come back later (421) and its connection is closed.
        /// </summary>
        public int MaxConnectionsPerClient { get; internal set; }

        /// <summary>
        /// Gets the period that <see cref="MaxConnectionsPerClient"/> applies to, it starts with the first connection that is counted.
        /// </summary>
        public TimeSpan ConnectionsPerClientPeriod { get; internal set; }

        /// <summary>
        /// Gets the maximum number of logins of one client that may fail within <see cref="AuthenticationFailuresPerClientPeriod"/>,
        /// 0 for no limit. The address of the client is locked for the same period then: its sessions end with the next AUTH command
        /// and its connections are refused (421).
        /// </summary>
        /// <remarks>
        /// <see cref="MaxAuthenticationAttempts"/> limits the attempts of one session, a client that connects again has them again.
        /// This limit is the one that keeps a client from guessing passwords.
        /// </remarks>
        public int MaxAuthenticationFailuresPerClient { get; internal set; }

        /// <summary>
        /// Gets the period that <see cref="MaxAuthenticationFailuresPerClient"/> applies to and that an address is locked for.
        /// </summary>
        public TimeSpan AuthenticationFailuresPerClientPeriod { get; internal set; }

        /// <summary>
        /// Gets the networks whose clients the limits per client do not apply to, by default the addresses of the host itself (loopback).
        /// </summary>
        public IReadOnlyList<IPNetwork> TrustedNetworks { get; internal set; } = SmtpServerOptionsBuilder.DefaultTrustedNetworks;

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
