# What is Nager.SmtpServerCore?

**Nager.SmtpServerCore** is a lightweight yet powerful SMTP server implementation in C#.  
Built entirely in .NET, it leverages the Task Parallel Library (TPL) for maximum performance.

## Origin & Development
**Nager.SmtpServerCore** is based on the original [SmtpServer library by cosullivan](https://github.com/cosullivan/SmtpServer). This repository represents an independent continuation and further development of the project, focusing on modern .NET standards and long-term maintainability.

## 🆕 What's New?

Check the [Changelog](https://github.com/nager/Nager.SmtpServerCore/blob/main/CHANGELOG.md)

## ⚡ Supported ESMTP Extensions

Nager.SmtpServerCore currently supports the following extensions:

- STARTTLS
- SIZE
- PIPELINING
- 8BITMIME
- SMTPUTF8
- AUTH PLAIN LOGIN

## Installation

The package is available on [NuGet](https://www.nuget.org/packages/Nager.SmtpServerCore)
```powershell
PM> install-package Nager.SmtpServerCore
```

## 🚀 Getting Started

Starting a basic SMTP server requires only a few lines of code:

```cs
var options = new SmtpServerOptionsBuilder()
    .ServerName("localhost")
    .Port(25, 587)
    .Build();

var services = new SmtpServerServices
{
    MessageStore = new SampleMessageStore()
};

var smtpServer = new SmtpServer(options, services);
await smtpServer.RunAsync(CancellationToken.None);
```

`RunAsync` runs the server until the token is cancelled. An application that has to do something else in between
starts and stops the server itself:

```cs
await smtpServer.StartAsync(); // returns when the server listens on all of its endpoints

// stops listening at once, the active sessions get 30 seconds to finish
using var gracePeriod = new CancellationTokenSource(TimeSpan.FromSeconds(30));
await smtpServer.StopAsync(gracePeriod.Token);
```

A server is used once: stopping it is final, also when it is stopped while it starts or before it has been started.
`ShutdownTask` completes when the server no longer listens, which includes a server that never did: one that could not be started or has been stopped before.

The message store is required, a server does not accept messages that nobody stores.
Use `MessageStore.Null` for a server that is meant to discard every message, e.g. in a test.

### What hooks are provided?

There are three hooks that can be implemented; IMessageStore, IMailboxFilter, and IUserAuthenticator.

```cs
var options = new SmtpServerOptionsBuilder()
    .ServerName("localhost")
    .Endpoint(builder =>
        builder
            .Port(9025, true)
            .AllowUnsecureAuthentication(false)
            .Certificate(CreateCertificate()))
    .Build();

var services = new SmtpServerServices
{
    MessageStore = new SampleMessageStore(),
    MailboxFilter = new SampleMailboxFilter(),
    UserAuthenticator = new SampleUserAuthenticator()
};

var smtpServer = new SmtpServer(options, services);
await smtpServer.RunAsync(CancellationToken.None);

static X509Certificate2 CreateCertificate()
{
    return X509CertificateLoader.LoadPkcs12FromFile("Certificate.pfx", "P@ssw0rd");
}
```

These instances are used for every session and are never disposed by the server.
Without a user authenticator the server does not offer authentication.

#### With dependency injection

The server also takes its services from an `IServiceProvider`, e.g. the one of `Microsoft.Extensions.DependencyInjection`:

```cs
services.AddScoped<IMessageStore, DatabaseMessageStore>();
services.AddSingleton<IMailboxFilter, SampleMailboxFilter>();
services.AddSmtpServer(options => options.ServerName("localhost").Port(25, 587));
```

Every session gets a scope of its own: a service that is registered as scoped is created once for a session, when the session needs it for the first time, and is disposed when the session ends.
The server does not start when no `IMessageStore` is registered.

A message store reads the message while the client sends it, the server does not keep a message in memory:

```cs
public sealed class FileMessageStore : IMessageStore
{
    public async Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, Stream message, CancellationToken cancellationToken)
    {
        var path = Path.Combine("mail", $"{Guid.NewGuid():N}.eml");

        try
        {
            await using var file = File.Create(path);

            // ends when the client has ended the message
            await message.CopyToAsync(file, cancellationToken);
        }
        catch
        {
            // The message is not complete or not accepted: the connection or the session ended, the client
            // stopped sending, the message is larger than allowed or a line of it does not end with CRLF.
            // Nothing of it is kept.
            File.Delete(path);

            throw;
        }

        return SmtpResponse.Ok;
    }
}
```

The stream ends when the message is complete. Reading fails for a message that is not, let that exception pass.
A read that waits for the client ends with the session (its timeout, the stop of the server) whatever token it has been given, also a synchronous one,
and when the client sends nothing for the `CommandWaitTimeout`.
The client gets the reply of the store when it has sent the complete message. A store that answers earlier, e.g. because it does not want
the message at all, leaves the rest to the server.
The stream belongs to the server. A store does not have to release it, and one that does (`using`, `await using`) may do so whenever it gets to it,
also in a task of its own after it has returned.

A store that derives from `MessageStore` gets the complete message in memory instead:

```cs
public class SampleMessageStore : MessageStore
{
    public override async Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, ReadOnlySequence<byte> buffer, CancellationToken cancellationToken)
    {
        await using var stream = new MemoryStream();

        var position = buffer.GetPosition(0);
        while (buffer.TryGet(ref position, out var memory))
        {
            await stream.WriteAsync(memory, cancellationToken);
        }

        stream.Position = 0;

        var message = await MimeKit.MimeMessage.LoadAsync(stream, cancellationToken);
        Console.WriteLine(message.TextBody);

        return SmtpResponse.Ok;
    }
}
```

```cs
public class SampleMailboxFilter : MailboxFilter
{
    public override Task<MailboxFilterResult> CanAcceptFromAsync(ISessionContext context, IMailbox @from, long size, CancellationToken cancellationToken)
    {
        // true accepts the sender, false rejects it with "550 mailbox unavailable"
        return Task.FromResult<MailboxFilterResult>(string.Equals(@from.Host, "test.com", StringComparison.OrdinalIgnoreCase));
    }

    public override Task<MailboxFilterResult> CanDeliverToAsync(ISessionContext context, IMailbox to, IMailbox @from, CancellationToken cancellationToken)
    {
        if (to.User == "new")
        {
            // a rejection with a reply of its own
            return Task.FromResult(MailboxFilterResult.Reject(new SmtpResponse(SmtpReplyCode.Unavailable, "try again in 5 minutes")));
        }

        return Task.FromResult(MailboxFilterResult.Accepted);
    }
}
```

```cs
public class SampleUserAuthenticator : UserAuthenticator
{
    public override Task<bool> AuthenticateAsync(ISessionContext context, string user, string password, CancellationToken cancellationToken)
    {
        // verify the credentials against your user store, never write a password to a log
        return Task.FromResult(user == "user" && password == "password");
    }
}
```

When one of these services throws an exception, the client gets a reply that the request failed (`451`, `454` or `554`) and the exception is reported through `ISessionContext.ResponseException`:

```cs
smtpServer.SessionCreated += (sender, args) =>
{
    args.Context.ResponseException += (_, e) => Console.WriteLine(e.Exception.InnerException ?? e.Exception);
};
```

### Adding a command

The server has the commands HELO, EHLO, MAIL, RCPT, DATA, RSET, NOOP, QUIT, STARTTLS and AUTH. Another command is a class that derives
from `SmtpCommand`, and a definition that says how the command is read and in which states of a session it is accepted.

```cs
public sealed class VrfyCommand : SmtpCommand
{
    public static readonly SmtpCommandDefinition Definition = new SmtpCommandDefinition(
        "VRFY",
        SmtpSessionStates.WaitingForMail | SmtpSessionStates.WithinTransaction | SmtpSessionStates.CanAcceptData,
        text => text.Length == 0 ? null : new VrfyCommand(text)); // null is answered with "501 syntax error"

    public VrfyCommand(string mailbox) : base("VRFY")
    {
        Mailbox = mailbox;
    }

    public string Mailbox { get; }

    public override async Task<bool> ExecuteAsync(SmtpCommandContext context, CancellationToken cancellationToken)
    {
        await context.WriteReplyAsync(new SmtpResponse(SmtpReplyCode.CantVerifyUser, "send some mail, I will try my best"), cancellationToken);

        return true;
    }
}
```

```cs
var options = new SmtpServerOptionsBuilder()
    .ServerName("localhost")
    .Port(25)
    .Command(VrfyCommand.Definition)
    .Build();
```

A definition can also name the state that follows the command (`NextState`), a condition (`CanExecute`, e.g. only for a client that is authenticated)
and the keyword that announces an extension in the reply to EHLO (`EhloKeyword`).
A command of the server itself is replaced or wrapped with an `ISmtpCommandFactory`.
On an endpoint that requires authentication, MAIL, RCPT and DATA refuse a client that has not authenticated (`530`), whatever command started the transaction.

### Adding a way to authenticate

A client authenticates with PLAIN or LOGIN, the `IUserAuthenticator` verifies the user and the password. Another mechanism, e.g. a token instead of
a password, derives from `AuthenticationMechanism`. It conducts the exchange with the client. The AUTH command counts the failed attempts,
replies to the client and reports the outcome, for every mechanism the same way.

```cs
public sealed class XOAuth2Mechanism : AuthenticationMechanism
{
    readonly ITokenValidator _tokens;

    public XOAuth2Mechanism(ITokenValidator tokens) : base("XOAUTH2")
    {
        _tokens = tokens;
    }

    public override async Task<AuthenticationMechanismResult> AuthenticateAsync(AuthenticationExchange exchange, CancellationToken cancellationToken)
    {
        // the client sends its response with the command, or it is asked for it
        var response = exchange.InitialResponse ?? await exchange.ChallengeAsync(string.Empty, cancellationToken);

        if (AuthenticationExchange.TryDecodeBase64(response, out var text) == false || TryRead(text, out var user, out var token) == false)
        {
            return AuthenticationMechanismResult.Invalid; // 501, not a failed attempt
        }

        return await _tokens.IsValidAsync(user, token, cancellationToken)
            ? AuthenticationMechanismResult.Succeeded(user)
            : AuthenticationMechanismResult.Failed(user); // 535, counts as a failed attempt
    }
}
```

```cs
var options = new SmtpServerOptionsBuilder()
    .ServerName("localhost")
    .Port(587)
    .AuthenticationMechanisms(AuthenticationMechanism.Plain, AuthenticationMechanism.Login, new XOAuth2Mechanism(tokens))
    .Build();
```

The same call switches a mechanism off: `.AuthenticationMechanisms(AuthenticationMechanism.Plain)` offers PLAIN only.
An exception of a mechanism means that the credentials could not be verified: the client is told to try again later (`454`) and the attempt does not count.

## 📈 Logging, metrics and tracing

The server reports through the interfaces of .NET, so it shows up in OpenTelemetry and in every other tool that reads them.
With a service provider it takes `ILoggerFactory`, `IMeterFactory` and `TimeProvider` from there, without one from `SmtpServerServices`.

```cs
builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics.AddMeter(SmtpServerDiagnostics.MeterName))
    .WithTracing(tracing => tracing.AddSource(SmtpServerDiagnostics.ActivitySourceName));
```

| Metric | Type | Tags |
|---|---|---|
| `smtp.server.active_sessions` | UpDownCounter | `server.port` |
| `smtp.server.session.duration` (s) | Histogram | `server.port`, `outcome` (`completed`, `cancelled`, `faulted`) |
| `smtp.server.messages` | Counter | `smtp.response.status_code` |
| `smtp.server.message.size` (By) | Histogram | |
| `smtp.server.authentications` | Counter | `outcome` (`success`, `failure`, `error`), `smtp.auth.mechanism` |
| `smtp.server.command.errors` | Counter | `smtp.response.status_code` |
| `smtp.server.refused_connections` | Counter | `server.port`, `smtp.refusal.reason` (`concurrency`, `rate`, `locked`) |
| `smtp.server.client.locks` | Counter | |
| `smtp.server.session.too_many_errors` | Counter | `server.port` |

A session is an activity (`SMTP session`), a message is a child of it (`SMTP DATA`): it starts when the client starts to send the message and ends with the reply of the message store.
What the message store does, e.g. a call of a database, belongs to the activity of the message.

The log category is `Nager.SmtpServerCore.SmtpServer`. A failure of the message store, the mailbox filter or the user authenticator is logged
as an error with its exception, a failed authentication as information with the user and the address of the client, sessions and messages on the debug level.
A client that goes away or fails the TLS handshake is logged on the debug level as well, every port scanner does that.
A password is never logged.

An attack is logged as a warning, with the address of the client in a form that a tool like fail2ban can act on:

| Event | Log entry |
|---|---|
| `ConnectionRefused` | `A connection from 203.0.113.7 to 192.0.2.1:25 has been refused: concurrency. The limit applies to 203.0.113.7, 0 more refusal(s) have not been logged since the last entry for it.` |
| `ClientLocked` | `The client 203.0.113.7 is locked for 600 s, 10 logins from it have failed. The last one came from 203.0.113.7 in session 6f9619ff-8b86-d011-b42d-00c04fc964ff.` |
| `TooManyErrors` | `Session 6f9619ff-8b86-d011-b42d-00c04fc964ff: the session is ended, the server has refused 20 of its commands. The client is 203.0.113.7, 0 more session(s) of it that ended like this have not been logged since the last entry.` |

A connection is refused for too many sessions at the same time (`concurrency`), too many connections in the period (`rate`) or because its address is locked (`locked`).
Every one of them is counted in `smtp.server.refused_connections`, every session that is ended for its errors in `smtp.server.session.too_many_errors`.
The log gets one `ConnectionRefused` and one `TooManyErrors` entry for a client in a minute, a client that floods the server must not fill its log as well. An address is locked once in its period.
For a client with an IPv6 address the limit applies to its network, e.g. `2001:db8:1:2::/64`.

A handler of the application for `SessionCompleted`, `SessionCancelled` or `SessionFaulted` that throws is logged as an error (`EventHandlerFailed`),
nobody waits for it. It changes nothing about the session or the server.

The same holds for whoever listens: a logging provider, a listener for the metrics or a listener for the activities that throws
changes nothing about what the server does. Its exception ends in the server, there is nowhere left to report it to.

## 🔒 Security defaults

- **TLS**: an endpoint that is marked as secure needs a certificate, building it without one throws. TLS 1.2 and TLS 1.3 are enabled, use `SupportedSslProtocols` to change that.
  A message store or an event handler reads from the context of the session whether a connection is encrypted (`ISessionContext.IsSecure`) and with which version of TLS (`ISessionContext.SslProtocol`, `SslProtocols.None` without encryption).
- **Authentication**: AUTH is only offered once a user authenticator has been added (or a mechanism that does not need one), and only on a secure connection unless `AllowUnsecureAuthentication` is set. Nobody can authenticate without a user authenticator, the library has none that accepts every password.
- **Message size**: a message may have 25 MB, see `MaxMessageSize`. The server does not keep a message in memory, a store that derives from `MessageStore` does.
- **Line endings**: a message that contains a CR or LF outside of a CRLF is rejected, because such a message can hide a second message (SMTP smuggling). `AllowBareNewlines` turns the check off.
- **Limits of a session**: `MaxConcurrentSessions` (100), `MaxRcptToCount` (10), `MaxAuthenticationAttempts` (3), `MaxRetryCount` (5 commands that fail one after the other), `MaxErrorsPerSession` (20 commands that the server refuses, a message that is accepted gives them back), `CommandWaitTimeout` (5 minutes, also the time a client has for the TLS handshake and for the next part of a message) and the `SessionTimeout` of an endpoint (2 minutes) limit what a single session can use.
- **Limits of a client**: a session ends and its client connects again, so the server counts by address as well. One address has 10 sessions at the same time (`MaxConcurrentSessionsPerClient`), opens 60 connections in a minute (`MaxConnectionsPerClient`) and is locked for 10 minutes after 10 logins that failed within 10 minutes (`MaxAuthenticationFailuresPerClient`).
  A client beyond a limit is told to come back later (`421`) and its connection is closed, on an endpoint with implicit TLS without a handshake. A client with an IPv6 address is counted by its /64 network. `0` turns a limit off.
- **Trusted networks**: the limits of a client do not apply to the host itself (`127.0.0.0/8` and `::1`). `TrustedNetworks` replaces that list, name the addresses of your own relay, load balancer or monitoring there.
  Behind a system that hides the addresses of the clients every client has the address of that system. The server does not speak the PROXY protocol.
- **Memory**: when the store derives from `MessageStore`, the messages take `MaxConcurrentSessions` × `MaxMessageSize` at the worst, 2.5 GB with the defaults. A store that implements `IMessageStore` gets the message as a stream and does not have to keep it.

```cs
var options = new SmtpServerOptionsBuilder()
    .ServerName("mail.example.com")
    .Port(25)
    .MaxErrorsPerSession(10)
    .MaxConcurrentSessionsPerClient(20)
    .MaxConnectionsPerClient(120, TimeSpan.FromMinutes(1))
    .MaxAuthenticationFailuresPerClient(5, TimeSpan.FromMinutes(30))
    .TrustedNetworks(IPNetwork.Parse("127.0.0.0/8"), IPNetwork.Parse("::1/128"), IPNetwork.Parse("10.0.0.0/8"))
    .Build();
```

### What the limits of a client cannot do

- **Clients that share an address share its limits**: clients behind NAT, a company behind one address, the hosts of one IPv6 /64 network. One of them that guesses passwords gets the address locked, and none of them is served until the period is over.
- **A mail server that delivers over many connections at the same time** is told `421` for those beyond `MaxConcurrentSessionsPerClient` and tries them again later. Postfix opens up to 20 connections to one destination by default. Raise the limit or name the server in `TrustedNetworks` if you expect such a sender.
- **The limits stop one address, not many.** Ten addresses with ten sessions each hold the 100 sessions of the server. Raise `MaxConcurrentSessions`, a session that waits costs little, and keep attackers away from the server: with a firewall, or with a tool like fail2ban that reads the warnings `ConnectionRefused`, `ClientLocked` and `TooManyErrors` (see the log entries above).
  Somebody with a larger IPv6 network than a /64 has many clients as well, a /56 has 256 of them.
- **The limit of errors belongs to a session.** A client that connects again has all its errors again, and so has a client that delivers a message in between. With the defaults one address can still try about 1,200 recipients in a minute, 60 connections with 20 of them each.
  Every one of those sessions is counted and reported (`TooManyErrors`): block the address on that, or lower `MaxConnectionsPerClient`.
- **A period starts with the first connection or failed login that is counted**, the next ones do not move it. Around the end of a period a client can have up to twice the limit within a short time.
- **The server does not judge the sender of a message.** SPF, DKIM, DMARC and blocklists belong in a mailbox filter or behind the message store.
- **An own `IEndpointListener` has to report the address of the client** (`EndpointListener.RemoteEndPointKey`), the limits do not apply to a connection without one.
