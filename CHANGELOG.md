# Change Log

## Unreleased

### Changes in behaviour

- **`SmtpServer.StartAsync` returns when the server listens**, it no longer runs until the server stops. Code that awaits it to keep the server running has to call the new `RunAsync`, which behaves as `StartAsync` did. The token of `StartAsync` only cancels the start, it does not stop the server afterwards. A server is stopped with the new `StopAsync`, with `Shutdown`, with `Dispose` or with the token of `RunAsync`. A server that is running cannot be started a second time (`InvalidOperationException`).
- A session that the server ends on its own is closed with `421` instead of `221`: after the timeout of the session, of a command or of an authentication challenge, when the server stops and after too many failed authentication attempts. `221` is the reply to QUIT, a client that had just sent a command or the end of a message read it as the positive reply to that and could consider a message as delivered that has not been stored.
- A session that is cancelled while a message is stored is answered with `421` only. It got `554` first, which tells the client that the message is rejected for good.
- A session that is cancelled while a command is executed raises `SessionCancelled`, it raised `SessionCompleted`.
- A message that contains a CR or LF outside of a CRLF is rejected with `554`, such a message can hide a second message (SMTP smuggling). `SmtpServerOptionsBuilder.AllowBareNewlines()` restores the previous behaviour. `ISmtpServerOptions` has the new member `AllowBareNewlines`.
- A secure endpoint without a certificate is rejected when it is built (`InvalidOperationException`), it used to talk to its clients without TLS. This includes `SmtpServerOptionsBuilder.Port(port, isSecure: true)`, use `Endpoint(builder => builder.Port(port, true).Certificate(certificate))`.
- TLS 1.3 is enabled by default in addition to TLS 1.2.
- The server does not start without a message store (`InvalidOperationException`). Without one it answered `250 Ok` and discarded every message. `MessageStore.Null` (it was `MessageStore.Default`) is the store for a server that is meant to discard.
- Nobody can authenticate without an `IUserAuthenticator`. `UserAuthenticator.Default`, which accepted every password, has been removed, as has `ServiceProvider.AddDefaults()`, which registered it.
- With a service provider that supports scopes (`IServiceScopeFactory`), every session gets a scope of its own. A service is resolved once for a session, when the session needs it for the first time, not once for every command. A service that is registered as scoped lives as long as the session, a transient one as well.
- `SmtpServer.Shutdown()` no longer cancels the active sessions, it only stops the listeners as documented. Cancel the token passed to `RunAsync`, or the token of `StopAsync`, to end the sessions.
- The server fails to start at once when an endpoint cannot be opened or when no endpoint is configured.
- A connection is only accepted when a session slot is free, until then it waits in the queue of the operating system. With several endpoints, each endpoint can have accepted one connection that waits for its slot.
- Options the server cannot work with throw an `ArgumentOutOfRangeException`: `MaxConcurrentSessions`, `MaxRetryCount`, `MaxRcptToCount` and `MaxAuthenticationAttempts` below 1, `CommandWaitTimeout` and `SessionTimeout` that are not greater than zero.
- An instance that the application passes to the server, or a singleton of its service provider, is no longer disposed by the server. A service that has been created for a session is disposed with the scope of the session.
- The default greeting no longer contains the version of the library.
- `MailboxExtensionMethods.AsAddress` quotes the user of an address when that is required, e.g. `"a@b"@example.com`.
- Malformed commands that were accepted are rejected with `501`: malformed or repeated MAIL parameters, a SIZE that is not a number, text after the address of RCPT, control characters in a command.
- AUTH PLAIN on behalf of another identity (authzid) is rejected, as is authentication data that is not valid Base64.
- The name of a command has to be followed by whitespace or by the end of the line. `HELO[127.0.0.1]` or `EHLO1.2.3.4` were accepted and are answered with `502` like every other unknown command.
- The method of AUTH has to be followed by whitespace, `AUTH PLAIN=...` or `AUTH LOGIN;` were accepted and are answered with `504`. A text behind the initial response was ignored and is rejected with `501`. More than one whitespace character in front of the initial response is accepted.
- The library no longer makes its internals visible to an assembly named `SampleApp`.
- Stopping a server is final, whenever it comes. A server that is stopped with `StopAsync`, `Shutdown` or `Dispose` before it has been started does not start any more: `StartAsync` throws an `InvalidOperationException` and `RunAsync` completes at once. After `Shutdown` the server used to open its endpoints and to close them right away, and `StartAsync` reported a server that listens.
- The sessions and the handlers of the application for their events no longer run in the execution context of the code that started the server: they do not see its `AsyncLocal` values, and a session is not a child of the activity that was current at that time.
- A client that sends nothing for the `CommandWaitTimeout` while it sends a message is ended with `421 Timeout while waiting for input.`, the time starts again with every part of the message that arrives. A read of the message ends with an `OperationCanceledException` when the session is cancelled, whatever token the message store passes to it, a synchronous read as well.
- **The server limits what one client may do, without being asked to.** A client is told from another by its address, with IPv6 by its /64 network. One client may have 10 sessions at the same time and may open 60 connections within a minute. A client that connects once more is answered with `421 too many connections from your address` and its connection is closed; on a secure endpoint it is closed without the TLS handshake. After 10 logins that failed within 10 minutes the address is locked for 10 minutes: its connections are refused with `421` and the sessions that it has open end with their next AUTH command. `MaxConcurrentSessionsPerClient`, `MaxConnectionsPerClient` and `MaxAuthenticationFailuresPerClient` set the limits, 0 turns a limit off. They do not apply to the host itself (127.0.0.0/8 and ::1) and to the networks that are named with `TrustedNetworks`. **A server that gets its messages from a relay, a gateway or a load balancer sees the address of that system for every client: name it with `TrustedNetworks`, otherwise all of its clients share the limits of one.**
- A session ends with `421 too many errors` when the server has refused 20 of its commands. Every command counts that is answered with a negative reply (4xx or 5xx): a command that is not understood or not expected, a sender or a recipient that the mailbox filter refuses, a login that fails, a message that is rejected. The recipients beyond `MaxRcptToCount` (`452`) do not count, a client cannot know that limit. A message that is accepted gives the client all 20 again. `MaxErrorsPerSession` sets the number, 0 turns the limit off. A negative reply that a command of the application writes with `SmtpCommandContext.WriteReplyAsync` counts as well.

### Added

- The public API of the package is compared with the last release (12.2.0) whenever the library is built (`EnablePackageValidation`). A change that breaks an application fails the build unless `CompatibilitySuppressions.xml` lists it. The file lists the 117 breaking changes of this version, all of them are described here.
- A message store can read a message while the client sends it: `IMessageStore.SaveAsync` gets the content as a `Stream`. The server no longer collects the complete message before it calls the store, a message of 64 MB needs the block that is being read instead of 64 MB. The stream ends with the message; reading fails when the connection ends first, when the message is larger than allowed and when a line of it does not end with CRLF, so a store never takes a part of a message for the message.
- An application can add a way to authenticate, e.g. XOAUTH2, and can switch PLAIN or LOGIN off: `SmtpServerOptionsBuilder.AuthenticationMechanisms(...)`. A mechanism derives from `AuthenticationMechanism` and conducts the exchange with the client through an `AuthenticationExchange`, the AUTH command counts the failed attempts, replies and reports the outcome for every mechanism the same way. Until now PLAIN and LOGIN were two branches of the AUTH command. A mechanism that does not verify a password is offered by a server without an `IUserAuthenticator`, too.
- An application can add a command, e.g. VRFY or the command of an extension: `SmtpServerOptionsBuilder.Command(SmtpCommandDefinition)`. The definition has the name of the command, reads its parameters and says in which states of a session the command is accepted (`SmtpSessionStates`), optionally the state that follows, a condition and the keyword for the reply to EHLO. Until now the commands were a fixed list in the parser and in the state machine, and a command that the server did not know could not be added without a change of the library.
- `SmtpCommand.ExecuteAsync` is public and gets an `SmtpCommandContext` with the session, the transaction and the connection. It was internal: only the library could write a command, and a command of the application could not hand over to a command of the server.
- `SmtpCommandVisitor.VisitOther` for a command that is not one of the server. The visitor threw a `NotSupportedException` for it, `TracingSmtpCommandVisitor` writes its name.
- `SmtpParser` has a constructor that takes the commands of the application.
- `SmtpServer.RunAsync(cancellationToken)` runs the server until the token is cancelled, `SmtpServer.StartAsync` returns when the server listens on all of its endpoints and `SmtpServer.StopAsync(cancellationToken)` stops listening and waits for the active sessions, which are cancelled when its token is. They fit `IHostedService` and the tests of an application, which no longer have to wait for the server to listen.
- `ISessionContext.SslProtocol` is the version of TLS that has been negotiated with the client, e.g. `Tls13`, and `SslProtocols.None` as long as the connection is not encrypted. A message store and the handlers of the events read it from the context of the session, e.g. to keep it with a message. On a secure endpoint the handshake follows the `SessionCreated` event, a handler of that event still reads `None`.
- Limits per client: `SmtpServerOptionsBuilder.MaxConcurrentSessionsPerClient(count)`, `MaxConnectionsPerClient(count, period)`, `MaxAuthenticationFailuresPerClient(count, period)` and `TrustedNetworks(networks)`, with the properties of `SmtpServerOptions` that belong to them. Every limit that the server had ended with the session, a client that connected again started from zero. The server remembers at most 100,000 addresses, and only as long as there is something to remember: an address with a session, with connections in the current period, with failed logins or with a lock. When there are more, the clients that cannot be remembered are served without being counted, so that somebody with that many addresses cannot keep everybody else out.
- `SmtpServerOptionsBuilder.MaxErrorsPerSession(count)` and `SmtpServerOptions.MaxErrorsPerSession`: how many commands of a session the server refuses before it ends the session.
- `SmtpServerServices` holds the services of the application with their types: `new SmtpServer(options, new SmtpServerServices { MessageStore = store })`. The message store is required, the mailbox filter, the user authenticator, the command factory and the endpoint listener factory are optional.
- The server logs through `ILogger` (category `Nager.SmtpServerCore.SmtpServer`): the failure of a service of the application as an error with its exception, a failed authentication, a failing accept, the start and the stop of the server, and sessions and messages on the debug level. Until now a failure of the message store was only visible to a handler of `ISessionContext.ResponseException`. The library references `Microsoft.Extensions.Logging.Abstractions`.
- The server reports metrics through `System.Diagnostics.Metrics` (meter `Nager.SmtpServerCore`): active sessions, the duration of the sessions, messages by their reply, the size of the messages, authentications by their outcome and commands that ended with an error. A session and a message are activities of the `ActivitySource` `Nager.SmtpServerCore`, the work of the message store is a part of the activity of the message. `SmtpServerDiagnostics` has the names, the README the list.
- The timeouts run on a `TimeProvider`: the session timeout, the timeout of a command and of an authentication challenge and the delay after a failing accept. It is `SmtpServerServices.TimeProvider`, or the `TimeProvider` of the service provider, and the clock of the system by default. A test lets a timeout elapse with `FakeTimeProvider.Advance` instead of waiting for it.
- `services.AddSmtpServer(options => ...)` registers the server and its options with `Microsoft.Extensions.DependencyInjection`. The library references `Microsoft.Extensions.DependencyInjection.Abstractions`.

### Changed

- `IMessageStore.SaveAsync` gets a `Stream` instead of a `ReadOnlySequence<byte>`. **A store that derives from `MessageStore` does not change**: the class reads the message into memory and calls `SaveAsync` with the buffer as before. A store that implements `IMessageStore` itself reads the stream, or derives from `MessageStore`. `MessageStore.Null` does not read the message at all.
- The store is called when the client starts to send the message, not when the message has been received. The client gets the reply of the store when it has sent the complete message, as before. A store that answers or fails before it has read the message to its end leaves the rest to the server; if the rest is not accepted (too large, a bare newline) the client is told that instead.
- The activity `SMTP DATA` and the duration of a message include the transfer of the message, they used to cover the call of the store only.
- The old and the new way to read a message gave the same content, the same size, the same finding for bare newlines and left the same bytes for the next command in 26 million random messages, however they arrived and however they were read. The DATA command gave the same replies, the same calls of the store and the same events in 6.2 million executions, with the exception of the limit described under "Fixed".
- Every command of the server brings its own syntax and its states along, the parser and the state machine look a command up and know none by themselves. The replies are the same: the old and the new parser gave the same result for every line of a comparison with several hundred million lines, the old and the new state machine accepted and rejected the same commands with the same replies in 15 million states.
- `EhloCommand.GetExtensions` gets the `SmtpCommandContext` instead of the `ISessionContext`.
- `AuthCommand.Mechanism` (an `AuthenticationMechanism`) replaces `AuthCommand.Method`, and `ISmtpCommandFactory.CreateAuth` gets the mechanism instead of the `AuthenticationMethod`. `TracingSmtpCommandVisitor` writes `AUTH: Mechanism=PLAIN` instead of `AUTH: Method=Plain`. PLAIN and LOGIN behave as before: the old and the new AUTH command gave the same replies, called the user authenticator with the same credentials and ended the same way in 1.4 million exchanges with random responses and a user authenticator that accepts, refuses or fails.
- `IMailboxFilter` returns a `MailboxFilterResult` instead of a `bool`: `Accepted`, `Rejected` (`550`) or `MailboxFilterResult.Reject(response)` with a reply of its own, e.g. `450` for greylisting or `552` for a full mailbox. Until now a filter had to throw an `SmtpResponseException` for that, which counted as an error of the client. A filter that only says yes or no changes the return type of its methods and still returns `true` or `false`. The size that `CanAcceptFromAsync` gets is a `long`, a message of more than 2 GB was announced as 2 GB.
- `ISessionContext` no longer has the `Pipe` of the connection, a message store, a mailbox filter or an event handler that wrote to it broke the dialogue with the client. `ISessionContext.IsSecure` says whether the connection is encrypted and `ISessionContext.SslProtocol` with which version of TLS, it replaces `ISessionContext.Pipe.SslProtocol`.
- The options are classes instead of interfaces: `SmtpServerOptions` replaces `ISmtpServerOptions`, `EndpointDefinition` replaces `IEndpointDefinition` and `MaxMessageSizeOptions` no longer has the interface `IMaxMessageSizeOptions`. They are created with `SmtpServerOptionsBuilder` and `EndpointDefinitionBuilder` and cannot be changed afterwards. A new option does not break an implementation of the interface any more, as `AllowBareNewlines` did.
- The library is marked as compatible with trimming and native AOT (`IsAotCompatible`), the analyzers for both run with every build.
- The library is annotated for nullable reference types. What can be null says so: `ISmtpServerOptions.ServerName` and `CustomSmtpGreeting`, `IEndpointDefinition.CertificateFactory`, `AuthenticationContext.User`, `SmtpResponse.Message`, `AuthCommand.Parameter`, the result of `AsAddress` (an empty mailbox has no address) and the value of a MAIL parameter that has no value (`IReadOnlyDictionary<string, string?>`). `SmtpParser.TryMake` tells the compiler which of its two results is set. A project with nullable reference types enabled gets warnings where it does not handle these cases.

### Removed

- The enum `AuthenticationMethod`, a mechanism is an `AuthenticationMechanism` (`AuthenticationMechanism.Plain`, `AuthenticationMechanism.Login`).
- The service provider of the library and what came with it: `ComponentModel.ServiceProvider`, `ServiceProviderExtensions`, `DisposableContainer<T>`, `ISessionContextInstanceFactory<T>`, `IMessageStoreFactory`, `IMailboxFilterFactory`, `IUserAuthenticatorFactory`, `DelegatingMessageStoreFactory`, `DelegatingMailboxFilterFactory`, `DelegatingUserAuthenticatorFactory` and `ISessionContext.ServiceProvider`. Use `SmtpServerServices`, or register the services as scoped with a dependency injection container when every session needs its own instance. A service gets what it needs through its constructor instead of looking it up in the session context.
- `PipelineException` and `PipelineCancelledException`, the library never threw them.
- The library targets .NET 10 only. The build for .NET Standard 2.1 has been removed, with it the support for .NET 8 and .NET 9, which are out of support since November 2026, and for older runtimes.
- `SmtpParser` reads the bytes of a command directly, it is several times faster and accepts and rejects the same commands as before. The public members that came with splitting a line into tokens have been removed: the types `TokenReader`, `Token` and `TokenKind`, and the methods of `SmtpParser` for the parts of a command (`TryMakeHelo`, `TryMakeMailbox`, ...). `SmtpParser.TryMake` for a line is unchanged.

### Fixed

- A server that was stopped while it started kept running. `StopAsync` took it for a server that had not been started and returned, e.g. when a host is stopped while it starts. The stop waits for the start now and then stops the server.
- A server that was disposed while it started left its endpoints open, the ports stayed taken as long as the process lived.
- `Shutdown()` threw an `ObjectDisposedException` for a server that had been disposed, `StopAsync` and a second `Dispose` did not.
- Code that awaited `ShutdownTask` ran inside the stop of the server. When it waited there for the server to stop (`RunAsync(...).Wait()`), it waited for itself.
- `ShutdownTask` never completed for a server that was stopped with `StopAsync`, `Shutdown` or `Dispose` before it had been started, and not for one whose start failed because of its options or a missing service. `server.Shutdown(); await server.ShutdownTask;` waited for ever when the stop came first. The task completes when the server no longer listens, also when it never did.
- Every session was a child of the activity that was current when the server was started, e.g. the startup of the application: one trace without an end for all the sessions of the server.
- A handler for `SessionFaulted` that threw for a connection that could not be accepted ended the loop that accepts the connections of the endpoint. A server with one endpoint stopped listening without a word, with several the endpoint kept its port and never greeted a client again. Such a failed accept, e.g. when the process has run out of file descriptors, raises the event with a session that never had a client, so a handler that reads the remote endpoint from the context throws. The exception is logged (`EventHandlerFailed`) and the endpoint goes on, the reason why the connection could not be accepted is logged before the handler is called.
- A handler for `EndpointStopped` that threw ended the stop of the server: the other endpoints stayed open, `ShutdownTask` never completed and the sessions were not waited for. The server stops completely, the task of `RunAsync` and `StopAsync` reports the exception afterwards (an `AggregateException` when more than one handler or listener failed).
- A handler for `EndpointStarted` that threw left the endpoint open that had just been started, the port stayed taken and the start could not be repeated. The start still fails with the exception of the handler.
- An endpoint that is closed again because a handler for `EndpointStarted` threw is reported with `EndpointStopped`. The handlers that had been told about the endpoint before the one that failed kept an endpoint that did not exist any more.
- A handler for `SessionCompleted` that threw made the session a faulted one as well: `SessionFaulted` was raised and an error logged for a session that had completed. The exception of a handler for `SessionCancelled` or `SessionFaulted` was lost as the exception of a task nobody waits for. Both are logged as an error (`EventHandlerFailed`) and change nothing about the session.
- A logging provider that throws changed what the server did, `Microsoft.Extensions.Logging` passes the exception of a provider on to whoever logs (a file that cannot be written, a provider that has been disposed with the host while the server still stops). A session ended before its greeting or without the reply to a message that the store had kept, so the client sent the message again. The application was not told that a session had ended. A session slot was lost, with `MaxConcurrentSessions(1)` the server served nobody any more. An endpoint stopped accepting connections for good, a start failed with its endpoints left open, and a stop did not wait for the sessions. The same went for a listener for the metrics or the activities that throws. Telemetry observes the server: an exception of whoever listens ends there and changes nothing.
- **Security:** one address could take the server from everybody else. Nothing limited the sessions of one client: a hundred connections that did not send a byte held every session of the server until the timeout of the session, and whoever connected meanwhile waited for a greeting that did not come. See the limits per client above.
- **Security:** passwords could be guessed without end. `MaxAuthenticationAttempts` ends a session after three failed logins, but nothing was remembered beyond the session: a client that connected again had three more attempts, as often as it liked. The failed logins are counted by address now, also when they are spread over many sessions, and a login that succeeds does not give the attempts back.
- **Security:** a client could try as many recipients in one session as it liked, and learn from the replies which addresses exist. `MaxRetryCount` counts the commands that fail one after the other and started again with every command that did not throw. A recipient that the mailbox filter refused was such a command, and so was every valid command between two that the server did not understand. See `MaxErrorsPerSession` above.
- **Security:** a client that started a message and then sent nothing could keep its session for good. The timeout of the session and the stop of the server only ended a read of the message that the store had passed the token of the session to. A store that read without it (`CopyToAsync(file)`, a library that takes no token) or synchronously (`Stream.Read` has none) waited for the client, with the connection, one of the `MaxConcurrentSessions` and, when it read synchronously, a thread, and `StopAsync` waited with it. The session ends every read of the message now.
- **Security:** with the timeout of the session switched off, nothing limited how long a client could take between two parts of a message. A client has the `CommandWaitTimeout` for the next part, then the session ends with `421 Timeout while waiting for input.`.
- A message store that returned while a read of the message still waited for the client (a timeout written with `Task.WaitAsync`, a failure in another task than the one that copies the message) left that read behind. It took the rest of the message, so the session never saw its end and the client never got a reply, and it wrote into the buffer of the store after the store had returned. Such a read is ended before the session reads on.
- `ISecurableDuplexPipe.SslProtocol` of the connections of the library threw an `ObjectDisposedException` when the session had closed its stream and not yet released the pipe. The pipe remembers the version that has been negotiated.
- Two reads of a message at the same time are refused with an `InvalidOperationException`, they took each other's bytes.
- A message store that released the message after it had returned, e.g. a task of its own that reads the message with `await using` and gets to the end of that block when the store has failed in another task, could end the session with a `NullReferenceException`: the client got no reply and the connection was closed. The release waited for the read of the session and took the timer of that read away. Releasing the message ends a read of the store and nothing else, whenever it comes.
- With TLS, a client could get an error of TLS in place of the `421` of a session that was cancelled. A reply that was written when the session had been cancelled already (a command that took its time and did not look at the token) was encrypted and then not sent, and the client cannot read what follows a missing record. Such a reply is not started any more, it is sent together with the farewell.
- A session that was cancelled while a reply to a rejected command or a rejected message was written (`501`, `554`, ...) was closed without that reply and without `421`.
- A session that was cancelled while it answered QUIT sent `221` and `421`. The client gets its `221`.
- A cancelled session whose client was gone was reported as faulted (`SessionFaulted`, with the `IOException` of the farewell that could not be written). The farewell is a courtesy, the session is reported as cancelled.
- A session could end without a reply when a command arrived at the moment at which the server stopped waiting for it (`CommandWaitTimeout`): the timeout came too late for that command, ended the wait for the next one instead, and that was taken for the end of the connection. It happened to about 3 of 1000 sessions with a command at that moment. Such a wait goes on now, only its own token ends it.
- `MaxMessageSize` was compared with everything that had arrived when a command was read. A client that sent its commands and a message within the limit in one packet, which PIPELINING allows, got `552` for its MAIL command and lost its session. The limit applies to the content of a message only, a command is limited by `MaxLineLength`.
- A command that arrives together with the end of the connection is executed, a connection of the application (`IEndpointListener`) can deliver both at once.
- **Security:** nothing limited the time of a TLS handshake but the timeout of the session. With that one switched off (`SessionTimeout(Timeout.InfiniteTimeSpan)`), a client that sent nothing after `STARTTLS`, or after it connected to an endpoint that speaks TLS, kept its session and one of the `MaxConcurrentSessions` for good. The handshake has the `CommandWaitTimeout` now, a session that exceeds it ends with an `AuthenticationException`.
- STARTTLS said `220` before it asked for the certificate. When the certificate factory failed, the client started a handshake that nobody answered and the session ended. The client gets `454 TLS not available due to temporary reason` and the session goes on.
- A session that was cancelled during the handshake of STARTTLS wrote its `421` in plain text into the handshake of the client. After a handshake that did not succeed nothing is written any more.
- An authentication mechanism that gave up on the client with a timeout of its own (a cancelled `ChallengeAsync`) ended the session as faulted and without a reply. It is a failure of the mechanism like any other: `454`, and the session goes on.
- A client that fails the TLS handshake (plain text on a port that speaks TLS, a protocol version that is not offered) was logged as an error with a stack trace, on the internet that is most of the log. It is logged on the debug level as `HandshakeFailed`; `SessionFaulted` is raised as before.
- **Security:** on an endpoint that requires authentication only MAIL asked whether the client has authenticated. A command of the application that starts a transaction (`NextState = WithinTransaction`) let a client that has not authenticated name recipients and send a message. RCPT and DATA refuse such a client with `530` as well.
- **Security:** a user name with a control character in it (a NUL, a line break) is not passed to the user authenticator any more, the attempt fails with `535`. LOGIN passed on whatever the client had encoded, e.g. `admin\0@evil.example`.
- The response to an authentication challenge was decoded by a decoder that skips white space and line breaks wherever they are, so `dXNl\ncg==` was read as `user`. A response consists of the characters of base64 only, as the response that is sent with the AUTH command always did.
- `AUTH <mechanism> =` is the response without content (RFC 4954) and was answered with `501 syntax error`. It reaches the mechanism now, which a mechanism of the application such as EXTERNAL needs. `AuthenticationExchange.TryDecodeBase64` decodes `=` to an empty text.
- **Security:** a client could write log entries of its own choice. The user name of a failed or successful authentication went into the log as the client sent it, a line break in it started a new line, e.g. the successful login of somebody else. Control characters in a logged user name or reply text are written as their code now (`\u000D\u000A`).
- **Security:** a reply is one line. A reply whose text contained a line break, because the application built it with text of the client (`new SmtpResponse(code, $"unknown user {user}")`), became two replies, and the client took the second one for the reply to its next command. Control characters in the text of a reply are replaced with a space, also in the lines of the reply to EHLO.
- The examples run without any setup: the secure examples read their certificate from a path on the machine of the original author, they create one for `localhost` now. The example that `Program.cs` starts sent a message to 1,000 recipients and ended with "Too many recipients" since the limit of 10 exists. The setting of `ServicePointManager`, which has no effect on a connection of today, has been removed; the client of the examples accepts the certificate of the examples and says why a real client must not.
- A session was marked as authenticated after the `235` had been written. A client that looked at the session right after the reply, e.g. a test through `ISessionContext.Authentication`, could find it not authenticated yet. The session is authenticated when the client is told so.
- `MaxMessageSize` is the size of the content of a message. Until now everything that had arrived counted: the end of the message (5 bytes) and a command that the client sent right after it, so a message of the size that the server announces with `SIZE` was rejected with `552`, and whether a message near the limit was accepted depended on how its packets arrived. No message that was accepted before is rejected now.
- A connection that failed while a message was received, or while the reply to it was written, was reported as a failure of the message store (`ResponseException` with `554`, an error in the log).
- A message store that could not be resolved was answered with `554` right after the `354`, and the message that the client then sent was read as commands. The message is read first.
- About one of a thousand sessions that were cancelled right after a reply (the session timeout elapsed, or the server stopped) was closed without the `421`. The writer of the connection cancels a flush through a token of its own; a cancellation that came at the moment at which the reply was written stayed pending and hit the farewell instead, which was dropped without an exception. `WriteReplyAsync` now sends a reply whose flush ended that way. Found by a test that failed in one of about ten runs of the suite; 18,000 sessions that are cancelled right after a reply now all get their farewell, before the fix 1 to 15 of 6,000 did not.
- A session that was cancelled between two commands got its farewell, but the application was not told: `ISessionContext.ResponseException` was only raised when the cancellation met the session a moment later, while it waited for the next command. Which of the two happened was a matter of microseconds.
- An endpoint that was built without `Port` or `Endpoint` let `StartAsync` fail with a `NullReferenceException`, it is reported as an `InvalidOperationException` that names the reason.
- `RCPT TO:<Postmaster>` was rejected, RFC 5321 requires a server to accept the postmaster without a domain. The recipient is passed on with the user as written and an empty host, `AsAddress` returns it without an `@` and `new Mailbox(address)` accepts an address without an `@`.
- Quoted addresses were unescaped as a regular expression: a client could put line breaks into the user of an address, and an invalid escape closed the session.
- The host of an internationalized address lost its non ASCII characters.
- A command that crossed the boundary of two receive buffers could close the session without a reply (`NotImplementedException`, `IndexOutOfRangeException`), with pipelining after a few hundred commands.
- Lower case commands were not recognized when the culture of the thread was Turkish.
- A SIZE larger than 2 GB bypassed the size check of MAIL.
- A MAIL parameter with characters outside of ASCII in its value (SMTPUTF8) made the server ignore all parameters of the command, including SIZE.
- `NOOP` with a text was rejected.
- A message without content (`.` directly after DATA) was not recognized, the server waited for more data.
- The end of a message was not found when it was spread over three receive buffers, or when it crossed the boundary of two receive buffers and did not arrive at once. The server waited for more data and the client for the reply.
- The additional dot of a line starting with a dot was not removed from the first line of a message.
- After a message that was not accepted, the next MAIL was rejected with `501 expected DATA`.
- AUTH PLAIN only passed the first line of a password to the user authenticator, and answered malformed credentials with two replies.
- The response to an AUTH challenge was awaited until the session timeout instead of `CommandWaitTimeout`.
- AUTH was rejected after the first message of a session on a secure endpoint.
- AUTH was answered with `502` when an `IUserAuthenticator` was registered with the service provider of the application, although it was advertised.
- A session that authenticated before STARTTLS stayed authenticated afterwards.
- `TracingSmtpCommandVisitor` wrote the credentials of AUTH.
- A session that was cancelled while the server waited for a command was closed without a reply, e.g. when its timeout elapsed or the server stopped. The reply was written with the token that had just been cancelled.
- An `OperationCanceledException` of the message store, mailbox filter or user authenticator that is not the cancellation of the session, e.g. the timeout of an `HttpClient`, was taken for one: the client was told `221 The session has been cancelled.` while the session went on, and the application was not told about the failure of the store. It is handled like every other exception of a service.
- An exception of the message store, mailbox filter or user authenticator was not reported. It is passed to `ISessionContext.ResponseException` as inner exception, the client gets `554`, `451` or `454`.
- A handler of `SessionCreated` blocked the acceptance of other connections.
- A failing accept was retried without a delay.
- A client that did not read the replies of the server kept its session slot forever.
- Endpoints with an IPv4 address could not be opened, and no endpoint could be opened on a host without IPv6.
- `SmtpCommandFactory.CreateAuth` was not virtual.

## v11.1.0

- Added: Configuration option to define the maximum allowed message size.
- Added: Support for custom SMTP greeting messages.
- Improved: Optimized protection against excessively long text segments to enhance stability and performance.

```cs
var options = new SmtpServerOptionsBuilder()
	.ServerName("My mail server")
	.MaxMessageSize(5242880, MaxMessageSizeHandling.Strict) //5MB
	.CommandWaitTimeout(TimeSpan.FromSeconds(60))
```

## v11.0.0

- Added: SslProtocol support to SecurableDuplexPipe.
- Added: GitHub workflow for automated build and unit tests.
- Added: Summary information to classes for improved code documentation.
- Added: Session timeout to automatically close connections that remain open for too long.
- Fixed: Missing SessionCreated event in failure scenarios.

## v10.0.1

- Fixed a bug that could cause a failure to recognize commands when using a large number of recipients.

## v10.0.0

- Removed MailboxFilterResult in favor of bool result. Implementations can throw SmtpResponseException for more control.
- Handled servers that send the QUIT command and immediately close the connection.
- Added an ICertificateFactory on the Endpoint that allows a new certificate to be created when required without having to restart the server.

## v9.1.0

- Added a ResponseException event handler to the ISessionContext to enable external logging of exceptions.

## v9.0.3

- Fixed a bug with the session not closing when the cancellation token was cancelled.

## v9.0.2

- Fixed a performance issue whereby the server would block incoming connections whilst another connection was upgrading to SSL.

## v9.0.0

- Breaking API change by removing the Certificate from the server options and adding it to the endpoint.

## v8

- Version 8 contains substantial refactoring to take advantage of [System.IO.Pipelines](https://www.nuget.org/packages/System.IO.Pipelines/) in an effort to improve throughput performance and reduce memory allocations. 
- In addition to this there are also changes to make service resolution easier via Dependency Injection through utilizing the [IServiceProvider](https://docs.microsoft.com/en-us/dotnet/api/system.iserviceprovider) interface. 
