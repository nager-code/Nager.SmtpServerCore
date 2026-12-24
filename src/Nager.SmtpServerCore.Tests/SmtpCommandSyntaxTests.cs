using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Mail;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using System;
using System.Buffers;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies that the <see cref="SmtpParser"/> reads a command the same way no matter how it arrives,
    /// and that a client which sends an invalid command gets a reply that says why.
    /// </summary>
    public sealed class SmtpCommandSyntaxTests
    {
        static bool TryMake(ReadOnlySequence<byte> buffer, out SmtpCommand command, out SmtpResponse errorResponse)
        {
            var successful = new SmtpParser(new SmtpCommandFactory()).TryMake(ref buffer, out var made, out var response);

            // the tests check which of the two is null
            command = made!;
            errorResponse = response!;

            return successful;
        }

        static bool TryMake(string line, out SmtpCommand command, out SmtpResponse errorResponse)
            => TryMake(new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(line)), out command, out errorResponse);

        static ReadOnlySequence<byte> InSegments(params string[] values)
        {
            var segments = new ByteArraySegmentList();

            foreach (var value in values)
            {
                segments.Append(Encoding.UTF8.GetBytes(value));
            }

            return segments.Build();
        }

        [Fact]
        public void Command_IsReadTheSameWayWhereverItIsSplitIntoSegments()
        {
            // a command that crosses the boundary of two blocks of the receive buffer arrives in two segments
            const string line = "MAIL FROM:<user@example.com> SIZE=1234 BODY=8BITMIME";

            for (var i = 1; i < line.Length; i++)
            {
                var successful = TryMake(InSegments(line.Substring(0, i), line.Substring(i)), out var command, out var errorResponse);

                Assert.True(successful, $"split after '{line.Substring(0, i)}': {errorResponse?.Message}");

                var mail = Assert.IsType<MailCommand>(command);
                Assert.Equal("user", mail.Address.User);
                Assert.Equal("example.com", mail.Address.Host);
                Assert.Equal("1234", mail.Parameters["SIZE"]);
                Assert.Equal("8BITMIME", mail.Parameters["BODY"]);
            }
        }

        [Fact]
        public void UnknownCommand_InSegments_IsRejected()
        {
            // starts like EHLO but is longer
            var successful = TryMake(InSegments("EH", "LOXYZ"), out _, out var errorResponse);

            Assert.False(successful);
            Assert.Equal(SmtpReplyCode.CommandNotImplemented, errorResponse.ReplyCode);
        }

        [Theory]
        [InlineData("en-US")]
        [InlineData("tr-TR")]
        public void LowercaseCommand_IsRecognizedInEveryCulture(string culture)
        {
            var previousCulture = CultureInfo.CurrentCulture;

            try
            {
                // the upper case of i is not I in Turkish
                CultureInfo.CurrentCulture = new CultureInfo(culture);

                Assert.True(TryMake("mail from:<from@example.com>", out var command, out var errorResponse), errorResponse?.Message);
                Assert.IsType<MailCommand>(command);
            }
            finally
            {
                CultureInfo.CurrentCulture = previousCulture;
            }
        }

        [Theory]
        [InlineData("EHLO client\nMAIL FROM:<smuggled@evil.test>")]
        [InlineData("MAIL FROM:<from@example.com>\rRCPT TO:<smuggled@evil.test>")]
        [InlineData("NOOP\0")]
        public void ControlCharacter_IsRejected(string line)
        {
            var successful = TryMake(line, out _, out var errorResponse);

            Assert.False(successful);
            Assert.Equal(SmtpReplyCode.SyntaxError, errorResponse.ReplyCode);
        }

        [Theory]
        [InlineData("MAIL TO:<from@example.com>", SmtpReplyCode.SyntaxError, "FROM")]
        [InlineData("RCPT FROM:<to@example.com>", SmtpReplyCode.SyntaxError, "TO")]
        [InlineData("MAIL FROM:<from@example.com> SIZE=1 SIZE=2", SmtpReplyCode.SyntaxError, "parameters")]
        [InlineData("MAIL FROM:<from@example.com> SIZE=2000 ;garbage", SmtpReplyCode.SyntaxError, "parameters")]
        [InlineData("RCPT TO:<to@example.com> NOTIFY=NEVER !!!", SmtpReplyCode.SyntaxError, "parameters")]
        [InlineData("AUTH CRAM-MD5", SmtpReplyCode.CommandParameterNotImplemented, "authentication")]
        public void InvalidCommand_IsRejectedWithTheReason(string line, SmtpReplyCode replyCode, string reason)
        {
            var successful = TryMake(line, out _, out var errorResponse);

            Assert.False(successful);
            Assert.Equal(replyCode, errorResponse.ReplyCode);
            Assert.Contains(reason, errorResponse.Message);
        }

        [Theory]
        [InlineData("HELO[127.0.0.1]")]
        [InlineData("EHLO1.2.3.4")]
        [InlineData("EHLO.example.com")]
        [InlineData("NOOP.")]
        [InlineData("DATA;")]
        [InlineData("QUIT1")]
        [InlineData("MAIL:FROM:<from@example.com>")]
        [InlineData("AUTH=PLAIN")]
        public void CommandName_WithoutWhitespaceBehindIt_IsNotRecognized(string line)
        {
            // the name of a command ends at whitespace or at the end of the line, what is attached to it belongs to the name
            var successful = TryMake(line, out var command, out var errorResponse);

            Assert.False(successful);
            Assert.Null(command);
            Assert.Equal(SmtpReplyCode.CommandNotImplemented, errorResponse.ReplyCode);
        }

        [Theory]
        [InlineData("EHLO example.com")]
        [InlineData("EHLO\texample.com")]
        [InlineData("ehlo   example.com")]
        public void CommandName_IsSeparatedByWhitespace(string line)
        {
            Assert.True(TryMake(line, out var command, out var errorResponse), errorResponse?.Message);
            Assert.Equal("example.com", Assert.IsType<EhloCommand>(command).DomainOrAddress);
        }

        [Theory]
        [InlineData("AUTH PLAIN=dGVzdAB0ZXN0AHRlc3Q=")]
        [InlineData("AUTH PLAIN^dGVzdAB0ZXN0AHRlc3Q=")]
        [InlineData("AUTH LOGIN;")]
        [InlineData("AUTH PLAIN1")]
        [InlineData("AUTH PLAIN-CLIENTTOKEN dGVzdA==")]
        public void Auth_WithATextAttachedToTheMethod_IsAnotherMethod(string line)
        {
            // the server took the character behind PLAIN or LOGIN for the separator, whatever it was
            var successful = TryMake(line, out var command, out var errorResponse);

            Assert.False(successful);
            Assert.Null(command);
            Assert.Equal(SmtpReplyCode.CommandParameterNotImplemented, errorResponse.ReplyCode);
        }

        [Theory]
        [InlineData("AUTH PLAIN dGVzdAB0ZXN0AHRlc3Q= more")]
        [InlineData("AUTH PLAIN dGVzdAB0ZXN0AHRlc3Q=more")]
        [InlineData("AUTH PLAIN dGVzdAB0ZXN0AHRlc3Q===")]
        [InlineData("AUTH LOGIN dGVzdA== dGVzdA==")]
        public void Auth_WithATextBehindTheResponse_IsRejected(string line)
        {
            // the text was ignored: the server authenticated with the first part of the line
            var successful = TryMake(line, out var command, out var errorResponse);

            Assert.False(successful);
            Assert.Null(command);
            Assert.Equal(SmtpReplyCode.SyntaxError, errorResponse.ReplyCode);
        }

        [Theory]
        [InlineData("AUTH PLAIN dGVzdAB0ZXN0AHRlc3Q=", "dGVzdAB0ZXN0AHRlc3Q=")]
        [InlineData("AUTH PLAIN  dGVzdAB0ZXN0AHRlc3Q=", "dGVzdAB0ZXN0AHRlc3Q=")]
        [InlineData("AUTH PLAIN dGVzdAB0ZXN0AHRlc3Q= ", "dGVzdAB0ZXN0AHRlc3Q=")]
        [InlineData("auth  plain", null)]
        [InlineData("AUTH LOGIN  ", null)]
        public void Auth_IsReadWithWhitespaceBetweenItsParts(string line, string? response)
        {
            Assert.True(TryMake(line, out var command, out var errorResponse), errorResponse?.Message);
            Assert.Equal(response, Assert.IsType<AuthCommand>(command).Parameter);
        }

        [Theory]
        [InlineData("EHLO WIN_SERVER01")]
        [InlineData("HELO my_host.example.com")]
        public void Helo_WithAHostNameThatIsNotAValidDomain_IsAccepted(string line)
        {
            // an underscore is not allowed in a domain, a client with such a host name is served nevertheless
            Assert.True(TryMake(line, out var command, out var errorResponse), errorResponse?.Message);
            Assert.NotNull(command);
        }

        [Theory]
        [InlineData("NOOP")]
        [InlineData("NOOP keepalive")]
        public void Noop_CanBeFollowedByAText(string line)
        {
            Assert.True(TryMake(line, out var command, out var errorResponse), errorResponse?.Message);
            Assert.IsType<NoopCommand>(command);
        }

        [Theory]
        [InlineData("RCPT TO:<Postmaster>", "Postmaster")]
        [InlineData("rcpt to:<POSTMASTER> NOTIFY=NEVER", "POSTMASTER")]
        [InlineData("RCPT TO: <postmaster> ", "postmaster")]
        public void Rcpt_AcceptsThePostmasterWithoutADomain(string line, string user)
        {
            Assert.True(TryMake(line, out var command, out var errorResponse), errorResponse?.Message);

            var address = Assert.IsType<RcptCommand>(command).Address;

            Assert.Equal(user, address.User);
            Assert.Equal(string.Empty, address.Host);
        }

        [Theory]
        [InlineData("RCPT TO:<webmaster>", "syntax error")]
        [InlineData("RCPT TO:<Postmaster@>", "syntax error")]
        [InlineData("RCPT TO:< Postmaster>", "syntax error")]
        [InlineData("RCPT TO:<Postmaster >", "syntax error")]
        [InlineData("RCPT TO:<Postmasters>", "syntax error")]
        [InlineData("RCPT TO:Postmaster", "syntax error")]
        [InlineData("RCPT TO:<Postmaster> !!!", "parameters")]
        [InlineData("MAIL FROM:<Postmaster>", "sender")]
        public void OnlyThePostmaster_IsAddressedWithoutADomain(string line, string reason)
        {
            var successful = TryMake(line, out var command, out var errorResponse);

            Assert.False(successful);
            Assert.Null(command);
            Assert.Equal(SmtpReplyCode.SyntaxError, errorResponse.ReplyCode);
            Assert.Contains(reason, errorResponse.Message);
        }

        [Fact]
        public async Task MessageForThePostmaster_IsStoredWithTheRecipient()
        {
            var store = new MockMessageStore();
            var serviceProvider = new ServiceProvider();
            serviceProvider.Add(store);

            var client = new MockClientStream("EHLO client\r\nMAIL FROM:<from@example.com>\r\nRCPT TO:<Postmaster>\r\nDATA\r\nSubject: test\r\n\r\ntext\r\n.\r\nQUIT\r\n");
            var options = new SmtpServerOptionsBuilder().ServerName("localhost").Build();
            var context = new SmtpSessionContext(serviceProvider, options, new EndpointDefinitionBuilder().Build())
            {
                Pipe = new SecurableDuplexPipe(client, () => { })
            };

            await new SmtpSession(context).RunAsync(TestContext.Current.CancellationToken);

            var message = Assert.Single(store.Messages);
            var recipient = Assert.Single(message.Transaction.To);

            Assert.Equal("Postmaster", recipient.User);
            Assert.Equal(string.Empty, recipient.Host);
            Assert.Equal("Postmaster", recipient.AsAddress());
        }

        [Fact]
        public void Rcpt_IgnoresWellFormedParameters()
        {
            Assert.True(TryMake("RCPT TO:<to@example.com> NOTIFY=NEVER", out var command, out var errorResponse), errorResponse?.Message);
            Assert.Equal("to", Assert.IsType<RcptCommand>(command).Address.User);
        }

        [Fact]
        public async Task InvalidCommand_GetsAReplyAndTheSessionContinues()
        {
            var client = new MockClientStream("EHLO client\r\nMAIL FROM:<from@example.com> SIZE=1 SIZE=2\r\nNOOP\r\nQUIT\r\n");
            var options = new SmtpServerOptionsBuilder().ServerName("localhost").Build();
            var context = new SmtpSessionContext(new ServiceProvider(), options, new EndpointDefinitionBuilder().Build())
            {
                Pipe = new SecurableDuplexPipe(client, () => { })
            };

            await new SmtpSession(context).RunAsync(TestContext.Current.CancellationToken);

            // the greeting and the reply to EHLO come first
            var replies = client.ServerOutput.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Where(line => line.StartsWith("250-") == false).Skip(2).ToArray();

            Assert.Equal(3, replies.Length);
            Assert.StartsWith("501 invalid parameters", replies[0]);
            Assert.Equal("250 Ok", replies[1]);
            Assert.StartsWith("221 ", replies[2]);
        }

        [Fact]
        public async Task PipelinedCommands_AreAllAnswered()
        {
            // 600 commands do not fit into one block of the receive buffer
            const int repetitions = 300;
            await using var server = TestServer.Start();
            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            await client.SendAsync(string.Concat(Enumerable.Repeat("MAIL FROM:<user@example.com> SIZE=1234 BODY=8BITMIME\r\nRSET\r\n", repetitions)));

            for (var i = 0; i < repetitions * 2; i++)
            {
                var reply = await client.ReadReplyAsync();

                Assert.True(reply == "250 Ok", $"reply {i + 1} of {repetitions * 2} is '{reply}', {server.DescribeFaults()}");
            }
        }

        [Fact]
        public void EveryCommandOfTheCommandFactory_CanBeReplaced()
        {
            // CreateAuth was the only method that could not be overridden
            Assert.All(
                typeof(ISmtpCommandFactory).GetMethods(),
                method => Assert.True(typeof(SmtpCommandFactory).GetMethod(method.Name)!.IsVirtual && typeof(SmtpCommandFactory).GetMethod(method.Name)!.IsFinal == false, $"{method.Name} is not virtual"));
        }

        [Fact]
        public void MailParameter_CanHaveAnInternationalizedValue()
        {
            // SMTPUTF8 is offered, it allows characters outside of ASCII in the value of a parameter (RFC 6531 section 3.3)
            Assert.True(TryMake("MAIL FROM:<jörg@example.com> SMTPUTF8 ENVID=grüße SIZE=100", out var command, out var errorResponse), errorResponse?.Message);

            var mail = Assert.IsType<MailCommand>(command);
            Assert.Equal("grüße", mail.Parameters["ENVID"]);
            Assert.Equal("100", mail.Parameters["SIZE"]);
            Assert.True(mail.Parameters.ContainsKey("SMTPUTF8"));
        }

        [Theory]
        [InlineData("MAIL FROM:<from@example.com")]
        [InlineData("MAIL FROM:from@")]
        [InlineData("RCPT TO:<to@example.com")]
        [InlineData("RCPT TO:<>")]
        public void InvalidAddress_IsRejectedWithAText(string line)
        {
            var successful = TryMake(line, out _, out var errorResponse);

            Assert.False(successful);
            Assert.Equal(SmtpReplyCode.SyntaxError, errorResponse.ReplyCode);
            Assert.False(string.IsNullOrWhiteSpace(errorResponse.Message), "the reply does not say what is wrong");
        }
    }
}
