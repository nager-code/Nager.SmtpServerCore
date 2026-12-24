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

var smtpServer = new SmtpServer(options, ServiceProvider.Default);
await smtpServer.StartAsync(CancellationToken.None);
```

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

var serviceProvider = new ServiceProvider();
serviceProvider.Add(new SampleMessageStore());
serviceProvider.Add(new SampleMailboxFilter());
serviceProvider.Add(new SampleUserAuthenticator());

var smtpServer = new SmtpServer(options, serviceProvider);
await smtpServer.StartAsync(CancellationToken.None);

static X509Certificate2 CreateCertificate()
{
    return X509CertificateLoader.LoadPkcs12FromFile("Certificate.pfx", "P@ssw0rd");
}
```

An instance that is added to the service provider is used for every session and is never disposed by the server.
Add a factory (`IMessageStoreFactory`, `IMailboxFilterFactory`, `IUserAuthenticatorFactory`) when every session needs its own instance, the server disposes an instance that a factory created.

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
    public override Task<bool> CanAcceptFromAsync(ISessionContext context, IMailbox @from, int size, CancellationToken cancellationToken)
    {
        // return false to reject the sender with "550 mailbox unavailable",
        // throw an SmtpResponseException to send another reply
        return Task.FromResult(string.Equals(@from.Host, "test.com", StringComparison.OrdinalIgnoreCase));
    }

    public override Task<bool> CanDeliverToAsync(ISessionContext context, IMailbox to, IMailbox @from, CancellationToken cancellationToken)
    {
        return Task.FromResult(true);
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

## 🔒 Security defaults

- **TLS**: an endpoint that is marked as secure needs a certificate, building it without one throws. TLS 1.2 and TLS 1.3 are enabled, use `SupportedSslProtocols` to change that.
- **Authentication**: AUTH is only offered once a user authenticator has been added, and only on a secure connection unless `AllowUnsecureAuthentication` is set. `UserAuthenticator.Default` accepts every password and is meant for tests.
- **Message size**: a message may have 25 MB, see `MaxMessageSize`.
- **Line endings**: a message that contains a CR or LF outside of a CRLF is rejected, because such a message can hide a second message (SMTP smuggling). `AllowBareNewlines` turns the check off.
- **Limits**: `MaxConcurrentSessions` (100), `MaxRcptToCount` (10), `MaxAuthenticationAttempts` (3), `MaxRetryCount` (5), `CommandWaitTimeout` (5 minutes) and the `SessionTimeout` of an endpoint (2 minutes) limit what a single client can use.
