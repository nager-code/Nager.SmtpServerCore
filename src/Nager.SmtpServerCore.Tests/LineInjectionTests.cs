using Microsoft.Extensions.Logging;
using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using Nager.SmtpServerCore.Text;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipelines;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Text of a client must stay on the line that the server writes it to: a line break in a reply starts a second reply,
    /// a line break in a log entry a second entry.
    /// </summary>
    public sealed class LineInjectionTests
    {
        static CancellationToken Cancellation => TestContext.Current.CancellationToken;

        static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

        sealed class DelegatingMechanism : AuthenticationMechanism
        {
            readonly Func<AuthenticationExchange, AuthenticationMechanismResult> _authenticate;

            public DelegatingMechanism(string name, Func<AuthenticationExchange, AuthenticationMechanismResult> authenticate) : base(name)
            {
                _authenticate = authenticate;
            }

            public override Task<AuthenticationMechanismResult> AuthenticateAsync(AuthenticationExchange exchange, CancellationToken cancellationToken)
            {
                return Task.FromResult(_authenticate(exchange));
            }
        }

        sealed class TalkativeEhloCommand : EhloCommand
        {
            public TalkativeEhloCommand() : base("client")
            {
            }

            protected override string GetGreeting(ISessionContext context) => "hello\r\n250 Ok\r\n250 AUTH PLAIN";

            protected override IEnumerable<string> GetExtensions(SmtpCommandContext context) => ["PIPELINING", "X-INFO first\nsecond"];
        }

        // what a log that is written as text would show as an entry of its own
        const string ForgedEntry = "x\r\ninfo: Nager.SmtpServerCore.SmtpServer[30] Session 5d0c7b1e-0000-0000-0000-000000000000: admin authenticated with PLAIN.";

        [Theory]
        [InlineData("PLAIN")]
        [InlineData("LOGIN")]
        public async Task UserNameWithALineBreak_DoesNotStartANewEntryInTheLog(string mechanism)
        {
            using var logs = new TestLoggerFactory();

            await using var server = TestServer.Start(endpoint => endpoint.AllowUnsecureAuthentication(), services =>
            {
                services.Add(new MockUserAuthenticator("user", "password"));
                services.Add(logs);
            });

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            if (mechanism == "PLAIN")
            {
                Assert.StartsWith("535 ", await client.CommandAsync($"AUTH PLAIN {Base64($"\0{ForgedEntry}\0wrong")}"));
            }
            else
            {
                Assert.StartsWith("334 ", await client.CommandAsync("AUTH LOGIN"));
                Assert.StartsWith("334 ", await client.CommandAsync(Base64(ForgedEntry)));
                Assert.StartsWith("535 ", await client.CommandAsync(Base64("wrong")));
            }

            var entry = logs.Find("AuthenticationFailed");

            Assert.NotNull(entry);
            Assert.False(entry.Message.AsSpan().ContainsAny('\r', '\n'), $"the log entry has more than one line:\n{entry.Message}");

            // what the client sent is still there to be read
            Assert.Contains("the authentication of x\\u000D\\u000Ainfo: ", entry.Message);
        }

        [Theory]
        [InlineData(true, "AuthenticationSucceeded")]
        [InlineData(false, "AuthenticationFailed")]
        public async Task UserNameOfAMechanismOfTheApplication_DoesNotStartANewEntryInTheLog(bool succeeds, string eventName)
        {
            using var logs = new TestLoggerFactory();

            var mechanism = new DelegatingMechanism("XTOKEN", _ => succeeds
                ? AuthenticationMechanismResult.Succeeded(ForgedEntry)
                : AuthenticationMechanismResult.Failed(ForgedEntry));

            await using var server = TestServer.Start(
                endpoint => endpoint.AllowUnsecureAuthentication(),
                services => services.Add(logs),
                options => options.AuthenticationMechanisms(mechanism));

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            Assert.StartsWith(succeeds ? "235 " : "535 ", await client.CommandAsync("AUTH XTOKEN"));

            var entry = logs.Find(eventName);

            Assert.NotNull(entry);
            Assert.False(entry.Message.AsSpan().ContainsAny('\r', '\n'), $"the log entry has more than one line:\n{entry.Message}");
        }

        [Fact]
        public async Task ReplyWithTextOfTheClient_IsOneReplyAndOneLogEntry()
        {
            using var logs = new TestLoggerFactory();

            // a mechanism that names the user in a reply of its own
            var mechanism = new DelegatingMechanism("XNAMED", exchange =>
            {
                AuthenticationExchange.TryDecodeBase64(exchange.InitialResponse, out var user);

                throw new SmtpResponseException(new SmtpResponse(SmtpReplyCode.AuthenticationFailed, $"unknown user {user}"));
            });

            await using var server = TestServer.Start(
                endpoint => endpoint.AllowUnsecureAuthentication(),
                services => services.Add(logs),
                options => options.AuthenticationMechanisms(mechanism));

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            // without the check the client read "235 go ahead, ..." as the reply to its next command
            Assert.Equal("535 unknown user x  235 go ahead, 4 retry(ies) remaining.", await client.CommandAsync($"AUTH XNAMED {Base64("x\r\n235 go ahead")}"));
            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));

            var entry = logs.Find("CommandRejected");

            Assert.NotNull(entry);
            Assert.False(entry.Message.AsSpan().ContainsAny('\r', '\n'), $"the log entry has more than one line:\n{entry.Message}");
            Assert.Contains("unknown user x\\u000D\\u000A235 go ahead", entry.Message);
        }

        [Theory]
        [InlineData("first\r\nsecond", "550 first  second\r\n")]
        [InlineData("first\nsecond", "550 first second\r\n")]
        [InlineData("first\rsecond", "550 first second\r\n")]
        [InlineData("\r\n250 Ok", "550   250 Ok\r\n")]
        [InlineData("a\0b\tc\u007fd", "550 a b c d\r\n")]
        [InlineData("nothing to replace", "550 nothing to replace\r\n")]
        [InlineData("", "550 \r\n")]
        [InlineData(null, "550 \r\n")]
        public async Task Reply_IsOneLine(string? message, string expected)
        {
            var stream = new MemoryStream();
            var writer = PipeWriter.Create(stream);

            await writer.WriteReplyAsync(new SmtpResponse(SmtpReplyCode.MailboxUnavailable, message), Cancellation);

            Assert.Equal(expected, Encoding.ASCII.GetString(stream.ToArray()));
        }

        [Fact]
        public async Task ReplyToEhlo_HasOneLineForEveryLineOfTheCommand()
        {
            var stream = new MemoryStream();

            var context = new SmtpSessionContext(new TestServices(), new SmtpServerOptionsBuilder().Build(), new EndpointDefinitionBuilder().Build())
            {
                Pipe = new SecurableDuplexPipe(stream, () => { })
            };

            // a command that derives from EHLO decides what the reply says, not how many replies there are
            Assert.True(await new TalkativeEhloCommand().ExecuteAsync(context.CommandContext, Cancellation));

            Assert.Equal(
                "250-hello  250 Ok  250 AUTH PLAIN\r\n250-PIPELINING\r\n250 X-INFO first second\r\n",
                Encoding.ASCII.GetString(stream.ToArray()));
        }

        [Theory]
        [InlineData("user", "user", "user")]
        [InlineData("", "", "")]
        [InlineData("a\r\nb", "a  b", "a\\u000D\\u000Ab")]
        [InlineData("\n", " ", "\\u000A")]
        [InlineData("a\0b", "a b", "a\\u0000b")]
        [InlineData("tab\there", "tab here", "tab\\u0009here")]
        [InlineData("del\u007f", "del ", "del\\u007F")]
        [InlineData("next\u0085line", "next line", "next\\u0085line")]
        [InlineData("line\u2028separator\u2029", "line separator ", "line\\u2028separator\\u2029")]
        [InlineData("müller@exämple.org", "müller@exämple.org", "müller@exämple.org")]
        public void ControlCharacters_AreReplacedInARepliesAndEscapedInTheLog(string text, string reply, string log)
        {
            Assert.Equal(reply, SingleLine.WithoutControlCharacters(text));
            Assert.Equal(log, SingleLine.Escape(text));
            Assert.Equal(text != reply, SingleLine.ContainsControlCharacter(text));
        }

        [Fact]
        public void TextWithoutControlCharacters_IsNotCopied()
        {
            var text = new string('a', 40);

            Assert.Same(text, SingleLine.WithoutControlCharacters(text));
            Assert.Same(text, SingleLine.Escape(text));
            Assert.Null(SingleLine.Escape(null));
            Assert.Equal(string.Empty, SingleLine.WithoutControlCharacters(null));
        }
    }
}
