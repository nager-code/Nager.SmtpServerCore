using Nager.SmtpServerCore.Mail;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using Nager.SmtpServerCore.Tracing;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies that an application can add a command to the server without a change of the parser or the state machine:
    /// the command brings its syntax and the states that it is accepted in along.
    /// </summary>
    public sealed class CustomCommandTests
    {
        const string Credentials = "AHVzZXIAcGFzc3dvcmQ=";

        /// <summary>
        /// VRFY, a command of SMTP that the server does not have.
        /// </summary>
        sealed class VrfyCommand : SmtpCommand
        {
            public const string Command = "VRFY";

            public static readonly SmtpCommandDefinition Definition = new SmtpCommandDefinition(
                Command,
                SmtpSessionStates.WaitingForMail | SmtpSessionStates.WithinTransaction | SmtpSessionStates.CanAcceptData,
                text => text.Length == 0 ? null : new VrfyCommand(text));

            public VrfyCommand(string mailbox) : base(Command)
            {
                Mailbox = mailbox;
            }

            public string Mailbox { get; }

            public override async Task<bool> ExecuteAsync(SmtpCommandContext context, CancellationToken cancellationToken)
            {
                await context.WriteReplyAsync(new SmtpResponse(SmtpReplyCode.CantVerifyUser, $"cannot verify <{Mailbox}> for {context.Session.ServerOptions.ServerName}"), cancellationToken);

                return true;
            }
        }

        /// <summary>
        /// A command that does what its test tells it to.
        /// </summary>
        sealed class DelegatingCommand : SmtpCommand
        {
            readonly Func<SmtpCommandContext, CancellationToken, Task<bool>> _execute;

            public DelegatingCommand(string name, Func<SmtpCommandContext, CancellationToken, Task<bool>> execute) : base(name)
            {
                _execute = execute;
            }

            public override Task<bool> ExecuteAsync(SmtpCommandContext context, CancellationToken cancellationToken) => _execute(context, cancellationToken);
        }

        static SmtpCommandDefinition Define(string name, SmtpSessionStates states, Func<SmtpCommandContext, CancellationToken, Task<bool>> execute)
        {
            return new SmtpCommandDefinition(name, states, _ => new DelegatingCommand(name, execute));
        }

        static async Task<bool> ReplyOkAsync(SmtpCommandContext context, CancellationToken cancellationToken)
        {
            await context.WriteReplyAsync(SmtpResponse.Ok, cancellationToken);

            return true;
        }

        [Fact]
        public async Task ServerWithoutTheCommand_DoesNotRecognizeIt()
        {
            await using var server = TestServer.Start();

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("HELO client");

            Assert.StartsWith("502 Unrecognized command", await client.CommandAsync("VRFY user"));
        }

        [Fact]
        public async Task Command_IsReadAndExecuted()
        {
            await using var server = TestServer.Start(options: options => options.Command(VrfyCommand.Definition));

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("HELO client");

            Assert.Equal("252 cannot verify <user@example.com> for localhost", await client.CommandAsync("VRFY user@example.com"));

            // the case of the name is not significant and the whitespace around the parameters is not part of them
            Assert.Equal("252 cannot verify <Joerg Mueller> for localhost", await client.CommandAsync("vrfy \t Joerg Mueller \t"));

            // the commands of the server work as before
            Assert.Equal("250 Ok", await client.CommandAsync("MAIL FROM:<from@example.com>"));
            Assert.StartsWith("252 ", await client.CommandAsync("VRFY user"));
            Assert.Equal("250 Ok", await client.CommandAsync("RCPT TO:<to@example.com>"));
            Assert.StartsWith("252 ", await client.CommandAsync("VRFY user"));
            Assert.StartsWith("250 ", await client.SendMessageAsync());
            Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));

            Assert.True(server.Faults.IsEmpty, server.DescribeFaults());
        }

        [Fact]
        public async Task Command_IsOnlyAcceptedInItsStates()
        {
            await using var server = TestServer.Start(options: options => options.Command(VrfyCommand.Definition));

            using var client = await server.ConnectAndReadGreetingAsync();

            // the client has not introduced itself, the command is not named among the expected ones
            Assert.Equal("501 expected NOOP/RSET/QUIT/HELO/EHLO, 4 retry(ies) remaining.", await client.CommandAsync("VRFY user"));

            await client.CommandAsync("HELO client");

            // a command of the application is named like the others
            Assert.Equal("501 expected NOOP/RSET/QUIT/HELO/EHLO/MAIL/VRFY, 4 retry(ies) remaining.", await client.CommandAsync("DATA"));
            Assert.StartsWith("252 ", await client.CommandAsync("VRFY user"));
        }

        [Fact]
        public async Task Command_WithParametersThatAreNotValid_IsASyntaxError()
        {
            await using var server = TestServer.Start(options: options => options.Command(VrfyCommand.Definition));

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("HELO client");

            // the factory of the command returned null
            Assert.Equal("501 syntax error, 4 retry(ies) remaining.", await client.CommandAsync("VRFY"));
            Assert.Equal("501 syntax error, 3 retry(ies) remaining.", await client.CommandAsync("VRFY   "));

            // what the server checks for every command is checked for this one, too
            Assert.StartsWith("501 a command must not contain control characters", await client.CommandAsync("VRFY a\0b"));
            Assert.StartsWith("502 Unrecognized command", await client.CommandAsync("VRFYuser"));
        }

        [Fact]
        public async Task Parser_CanReadTheBytesAndReplyWithItsOwnError()
        {
            static bool TryParse(ReadOnlySpan<byte> parameters, [NotNullWhen(true)] out SmtpCommand? command, out SmtpResponse? errorResponse)
            {
                command = null;
                errorResponse = null;

                if (parameters.IsEmpty)
                {
                    // no reply of its own, the server sends "501 syntax error"
                    return false;
                }

                if (int.TryParse(parameters, out var count) == false)
                {
                    errorResponse = new SmtpResponse(SmtpReplyCode.CommandParameterNotImplemented, "a number is expected");

                    return false;
                }

                command = new DelegatingCommand("XCOUNT", async (context, cancellationToken) =>
                {
                    await context.WriteReplyAsync(new SmtpResponse(SmtpReplyCode.Ok, $"counted {count}"), cancellationToken);

                    return true;
                });

                return true;
            }

            await using var server = TestServer.Start(options: options => options.Command(new SmtpCommandDefinition("XCOUNT", SmtpSessionStates.Any, TryParse)));

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.Equal("250 counted 42", await client.CommandAsync("XCOUNT 42"));
            Assert.Equal("504 a number is expected, 4 retry(ies) remaining.", await client.CommandAsync("XCOUNT many"));
            Assert.Equal("501 syntax error, 3 retry(ies) remaining.", await client.CommandAsync("XCOUNT"));
        }

        [Fact]
        public async Task Parser_ThatSucceedsWithoutACommand_IsASyntaxError()
        {
            static bool TryParse(ReadOnlySpan<byte> parameters, [NotNullWhen(true)] out SmtpCommand? command, out SmtpResponse? errorResponse)
            {
                command = null!;
                errorResponse = null;

                return true;
            }

            await using var server = TestServer.Start(options: options => options.Command(new SmtpCommandDefinition("XNONE", SmtpSessionStates.Any, TryParse)));

            using var client = await server.ConnectAndReadGreetingAsync();

            // there is nothing to execute, the session goes on
            Assert.Equal("501 syntax error, 4 retry(ies) remaining.", await client.CommandAsync("XNONE"));
            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));
        }

        [Fact]
        public async Task Command_CanMoveTheSessionToAnotherState()
        {
            // a command that abandons the transaction like RSET
            var definition = new SmtpCommandDefinition("XABORT", SmtpSessionStates.WithinTransaction | SmtpSessionStates.CanAcceptData, _ => new DelegatingCommand("XABORT", ReplyOkAsync))
            {
                NextState = SmtpSessionStates.WaitingForMail,
            };

            await using var server = TestServer.Start(options: options => options.Command(definition));

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("HELO client");
            await client.CommandAsync("MAIL FROM:<from@example.com>");
            Assert.Equal("250 Ok", await client.CommandAsync("RCPT TO:<to@example.com>"));

            Assert.Equal("250 Ok", await client.CommandAsync("XABORT"));

            // the transaction is over: no recipient, no content, and the command itself is not accepted outside of a transaction
            Assert.StartsWith("501 expected NOOP/RSET/QUIT/HELO/EHLO/MAIL,", await client.CommandAsync("RCPT TO:<other@example.com>"));
            Assert.StartsWith("501 expected ", await client.CommandAsync("DATA"));
            Assert.StartsWith("501 expected ", await client.CommandAsync("XABORT"));
            Assert.Equal("250 Ok", await client.CommandAsync("MAIL FROM:<from@example.com>"));
        }

        [Theory]
        [InlineData(SmtpSessionStates.WithinTransaction)]
        [InlineData(SmtpSessionStates.CanAcceptData)]
        public async Task CommandThatStartsATransaction_DoesNotGetAroundTheAuthenticationThatTheEndpointRequires(SmtpSessionStates nextState)
        {
            var store = new MockMessageStore();

            // a command of the application that starts a transaction, e.g. for an envelope that is given in another form than with MAIL
            var definition = new SmtpCommandDefinition("XSENDER", SmtpSessionStates.WaitingForMail, text => new DelegatingCommand("XSENDER", async (context, cancellationToken) =>
            {
                context.Transaction.From = new Mailbox(text);

                if (nextState == SmtpSessionStates.CanAcceptData)
                {
                    context.Transaction.To.Add(new Mailbox("to@example.com"));
                }

                await context.WriteReplyAsync(SmtpResponse.Ok, cancellationToken);

                return true;
            }))
            {
                NextState = nextState,
            };

            await using var server = TestServer.Start(
                endpoint => endpoint.AllowUnsecureAuthentication().AuthenticationRequired(),
                services =>
                {
                    services.Add(new MockUserAuthenticator("user", "password"));
                    services.Add(store);
                },
                options => options.Command(definition));

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("EHLO client");

            Assert.Equal("530 authentication required", await client.CommandAsync("MAIL FROM:<from@example.com>"));

            // MAIL was the only command that asked whether the client has authenticated
            Assert.Equal("250 Ok", await client.CommandAsync("XSENDER from@example.com"));
            Assert.Equal("530 authentication required", await client.CommandAsync("RCPT TO:<to@example.com>"));
            Assert.Equal(nextState == SmtpSessionStates.CanAcceptData ? "530 authentication required" : "501 expected NOOP/RSET/QUIT/RCPT, 4 retry(ies) remaining.", await client.CommandAsync("DATA"));
            Assert.Empty(store.Messages);

            // a client that authenticates sends its message as ever
            Assert.Equal("250 Ok", await client.CommandAsync("RSET"));
            Assert.StartsWith("235 ", await client.CommandAsync($"AUTH PLAIN {Convert.ToBase64String(Encoding.ASCII.GetBytes("\0user\0password"))}"));
            Assert.Equal("250 Ok", await client.CommandAsync("XSENDER from@example.com"));
            Assert.Equal("250 Ok", await client.CommandAsync("RCPT TO:<other@example.com>"));
            Assert.StartsWith("354 ", await client.CommandAsync("DATA"));
            Assert.Equal("250 Ok", await client.CommandAsync("Subject: test\r\n\r\nauthenticated\r\n."));
            Assert.Single(store.Messages);
        }

        [Fact]
        public async Task Command_ThatDidNotSucceed_LeavesTheStateAsItIs()
        {
            var succeed = false;

            var definition = new SmtpCommandDefinition("XABORT", SmtpSessionStates.WithinTransaction, _ => new DelegatingCommand("XABORT", async (context, cancellationToken) =>
            {
                // the test changes its mind as soon as it has the reply, the command must not look twice
                var succeeded = succeed;

                await context.WriteReplyAsync(succeeded ? SmtpResponse.Ok : new SmtpResponse(SmtpReplyCode.TransactionFailed, "not now"), cancellationToken);

                return succeeded;
            }))
            {
                NextState = SmtpSessionStates.WaitingForMail,
            };

            await using var server = TestServer.Start(options: options => options.Command(definition));

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("HELO client");
            await client.CommandAsync("MAIL FROM:<from@example.com>");

            Assert.Equal("554 not now", await client.CommandAsync("XABORT"));
            Assert.Equal("554 not now", await client.CommandAsync("XABORT"));

            succeed = true;

            Assert.Equal("250 Ok", await client.CommandAsync("XABORT"));
            Assert.StartsWith("501 expected ", await client.CommandAsync("XABORT"));
        }

        [Fact]
        public async Task Command_WithACondition_IsOnlyAcceptedAndAnnouncedWhenItHolds()
        {
            var definition = new SmtpCommandDefinition("XWHOAMI", SmtpSessionStates.WaitingForMail, _ => new DelegatingCommand("XWHOAMI", async (context, cancellationToken) =>
            {
                await context.WriteReplyAsync(new SmtpResponse(SmtpReplyCode.Ok, context.Session.Authentication.User!), cancellationToken);

                return true;
            }))
            {
                CanExecute = context => context.Authentication.IsAuthenticated,
                EhloKeyword = "XWHOAMI",
            };

            await using var server = TestServer.Start(
                endpoint => endpoint.AllowUnsecureAuthentication(),
                services => services.Add(new MockUserAuthenticator("user", "password")),
                options => options.Command(definition));

            using var client = await server.ConnectAndReadGreetingAsync();

            var extensions = (await client.CommandAsync("EHLO client"))!.Split('\n');
            Assert.DoesNotContain("250-XWHOAMI", extensions);
            Assert.DoesNotContain("250 XWHOAMI", extensions);
            Assert.StartsWith("501 expected NOOP/RSET/QUIT/AUTH/HELO/EHLO/MAIL,", await client.CommandAsync("XWHOAMI"));

            Assert.StartsWith("235 ", await client.CommandAsync($"AUTH PLAIN {Credentials}"));

            extensions = (await client.CommandAsync("EHLO client"))!.Split('\n');
            Assert.Equal("250 XWHOAMI", extensions[^1]);
            Assert.Equal("250 user", await client.CommandAsync("XWHOAMI"));
        }

        [Fact]
        public async Task Extension_IsAnnouncedAfterTheExtensionsOfTheServer()
        {
            await using var server = TestServer.Start(options: options => options
                .Command(new SmtpCommandDefinition("XFIRST", SmtpSessionStates.Any, _ => new DelegatingCommand("XFIRST", ReplyOkAsync)) { EhloKeyword = "XFIRST 1 2" })
                .Command(VrfyCommand.Definition)
                .Command(new SmtpCommandDefinition("XSECOND", SmtpSessionStates.Any, _ => new DelegatingCommand("XSECOND", ReplyOkAsync)) { EhloKeyword = "XSECOND" }));

            using var client = await server.ConnectAndReadGreetingAsync();

            var reply = (await client.CommandAsync("EHLO client"))!.Split('\n');

            // a command without a keyword is not announced
            Assert.Equal(["250-PIPELINING", "250-8BITMIME", "250-SMTPUTF8", $"250-SIZE {SmtpServerOptionsBuilder.DefaultMaxMessageSize}", "250-XFIRST 1 2", "250 XSECOND"], reply[1..]);

            // HELO has no extensions
            Assert.DoesNotContain("XFIRST", await client.CommandAsync("HELO client"));
        }

        [Fact]
        public async Task Command_CanWriteAReplyOfSeveralLinesToTheConnection()
        {
            var definition = Define("HELP", SmtpSessionStates.Any, async (context, cancellationToken) =>
            {
                var output = context.Pipe.Output;

                output.Write(Encoding.ASCII.GetBytes("214-Commands of this server:\r\n214-HELO EHLO MAIL RCPT DATA\r\n214 See RFC 5321\r\n"));
                await output.FlushAsync(cancellationToken);

                return true;
            });

            await using var server = TestServer.Start(options: options => options.Command(definition));

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.Equal("214-Commands of this server:\n214-HELO EHLO MAIL RCPT DATA\n214 See RFC 5321", await client.CommandAsync("HELP"));
            Assert.Equal("250 Ok", await client.CommandAsync("NOOP"));
        }

        [Fact]
        public async Task Command_SeesTheTransactionOfTheSession()
        {
            var definition = Define("XSTATUS", SmtpSessionStates.Any, async (context, cancellationToken) =>
            {
                var transaction = context.Transaction;
                var text = $"from={transaction.From?.AsAddress()} to={string.Join(",", transaction.To.Select(to => to.AsAddress()))} secure={context.Session.IsSecure}";

                await context.WriteReplyAsync(new SmtpResponse(SmtpReplyCode.Ok, text), cancellationToken);

                return true;
            });

            await using var server = TestServer.Start(options: options => options.Command(definition));

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("HELO client");
            await client.CommandAsync("MAIL FROM:<from@example.com>");
            await client.CommandAsync("RCPT TO:<to@example.com>");

            Assert.Equal("250 from=from@example.com to=to@example.com secure=False", await client.CommandAsync("XSTATUS"));
        }

        [Fact]
        public async Task Command_ThatThrowsAResponseException_IsAnsweredWithItsReply()
        {
            var definition = Define("XFAIL", SmtpSessionStates.Any, (_, _) => throw new SmtpResponseException(new SmtpResponse(SmtpReplyCode.TransactionFailed, "no")));

            await using var server = TestServer.Start(options: options => options.Command(definition).MaxRetryCount(2));

            using var client = await server.ConnectAndReadGreetingAsync();

            // like for a command of the server, it counts as an error of the client
            Assert.Equal("554 no, 1 retry(ies) remaining.", await client.CommandAsync("XFAIL"));
            Assert.Equal("554 no, 0 retry(ies) remaining.", await client.CommandAsync("XFAIL"));
            Assert.Null(await client.ReadReplyAsync());

            Assert.Equal(2, server.ResponseExceptions.Count);
        }

        [Fact]
        public async Task Command_ThatFails_EndsTheSessionAsFaulted()
        {
            var definition = Define("XFAIL", SmtpSessionStates.Any, (_, _) => throw new InvalidOperationException("broken command"));

            await using var server = TestServer.Start(options: options => options.Command(definition));

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.Null(await client.CommandAsync("XFAIL"));

            await server.WaitForEndedSessionsAsync(1);
            Assert.Equal("broken command", Assert.IsType<InvalidOperationException>(Assert.Single(server.Faults)).Message);
        }

        [Fact]
        public async Task Definition_ThatCreatesACommandWithAnotherName_FailsWithAMessageThatSaysSo()
        {
            // the state machine would not find the command and would tell the client to send "VRFY" in reply to "VRFY"
            var definition = new SmtpCommandDefinition("VRFY", SmtpSessionStates.Any, _ => new DelegatingCommand("VERIFY", ReplyOkAsync));

            await using var server = TestServer.Start(options: options => options.Command(definition));

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.Null(await client.CommandAsync("VRFY user"));

            await server.WaitForEndedSessionsAsync(1);

            var exception = Assert.IsType<InvalidOperationException>(Assert.Single(server.Faults));
            Assert.Contains("VRFY", exception.Message);
            Assert.Contains("VERIFY", exception.Message);
        }

        [Fact]
        public void Command_WithoutAName_IsRejected()
        {
            Assert.Throws<ArgumentNullException>(() => new DelegatingCommand(null!, ReplyOkAsync));
        }

        [Fact]
        public async Task Events_AreRaisedForTheCommand()
        {
            var executing = new List<string>();
            var executed = new List<string>();

            await using var server = TestServer.Start(options: options => options.Command(VrfyCommand.Definition));

            server.Server.SessionCreated += (_, args) =>
            {
                args.Context.CommandExecuting += (_, e) => executing.Add(e.Command is VrfyCommand vrfy ? $"VRFY {vrfy.Mailbox}" : e.Command.Name);
                args.Context.CommandExecuted += (_, e) => executed.Add(e.Command.Name);
            };

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("HELO client");
            await client.CommandAsync("VRFY user");
            await client.CommandAsync("QUIT");

            await server.WaitForEndedSessionsAsync(1);

            Assert.Equal(["HELO", "VRFY user", "QUIT"], executing);
            Assert.Equal(["HELO", "VRFY", "QUIT"], executed);
        }

        [Fact]
        public void Visitor_VisitsACommandThatItDoesNotKnow()
        {
            var output = new StringWriter();

            // the visitor threw a NotSupportedException for every command that is not one of the server
            new TracingSmtpCommandVisitor(output).Visit(new VrfyCommand("confidential"));
            new TracingSmtpCommandVisitor(output).Visit(new NoopCommand());

            Assert.Equal($"VRFY{Environment.NewLine}NOOP{Environment.NewLine}", output.ToString());
        }

        [Fact]
        public async Task CommandOfTheServer_CanBeWrapped()
        {
            await using var server = TestServer.Start(services: services => services.Add(new GreylistingCommandFactory()));

            using var client = await server.ConnectAndReadGreetingAsync();
            await client.CommandAsync("HELO client");
            await client.CommandAsync("MAIL FROM:<from@example.com>");

            // ExecuteAsync was internal: a command of the application could not hand over to the command of the server
            Assert.Equal("450 try again later", await client.CommandAsync("RCPT TO:<first@example.com>"));
            Assert.StartsWith("501 expected NOOP/RSET/QUIT/RCPT,", await client.CommandAsync("DATA"));
            Assert.Equal("250 Ok", await client.CommandAsync("RCPT TO:<first@example.com>"));
            Assert.StartsWith("250 ", await client.SendMessageAsync());
        }

        sealed class GreylistingCommandFactory : SmtpCommandFactory
        {
            readonly HashSet<string> _seen = new HashSet<string>();

            public override SmtpCommand CreateRcpt(IMailbox address) => new GreylistingRcptCommand(base.CreateRcpt(address), address, _seen);
        }

        /// <summary>
        /// Rejects a recipient the first time and leaves the rest to the RCPT command of the server.
        /// </summary>
        sealed class GreylistingRcptCommand : SmtpCommand
        {
            readonly SmtpCommand _command;
            readonly IMailbox _address;
            readonly HashSet<string> _seen;

            public GreylistingRcptCommand(SmtpCommand command, IMailbox address, HashSet<string> seen) : base(command.Name)
            {
                _command = command;
                _address = address;
                _seen = seen;
            }

            public override async Task<bool> ExecuteAsync(SmtpCommandContext context, CancellationToken cancellationToken)
            {
                if (_seen.Add(_address.AsAddress()!))
                {
                    await context.WriteReplyAsync(new SmtpResponse(SmtpReplyCode.Unavailable, "try again later"), cancellationToken);

                    return false;
                }

                return await _command.ExecuteAsync(context, cancellationToken);
            }
        }

        [Fact]
        public void Parser_ReadsTheCommandsThatItIsGiven()
        {
            var parser = new SmtpParser(new SmtpCommandFactory(), [VrfyCommand.Definition]);

            var buffer = new ReadOnlySequence<byte>(Encoding.ASCII.GetBytes("VRFY user"));
            Assert.True(parser.TryMake(ref buffer, out var command, out _));
            Assert.Equal("user", Assert.IsType<VrfyCommand>(command).Mailbox);

            // the parameters are text in UTF-8, a client that announced SMTPUTF8 sends an internationalized address
            buffer = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes("vrfy \t J\u00f6rg M\u00fcller \t"));
            Assert.True(parser.TryMake(ref buffer, out command, out _));
            Assert.Equal("J\u00f6rg M\u00fcller", Assert.IsType<VrfyCommand>(command).Mailbox);

            buffer = new ReadOnlySequence<byte>(Encoding.ASCII.GetBytes("NOOP"));
            Assert.True(parser.TryMake(ref buffer, out command, out _));
            Assert.IsType<NoopCommand>(command);

            // the parser without the definition does not know the command
            buffer = new ReadOnlySequence<byte>(Encoding.ASCII.GetBytes("VRFY user"));
            Assert.False(new SmtpParser(new SmtpCommandFactory()).TryMake(ref buffer, out _, out var errorResponse));
            Assert.Equal(SmtpReplyCode.CommandNotImplemented, errorResponse.ReplyCode);
        }

        [Fact]
        public async Task Name_CanHaveDigitsAndHyphens()
        {
            await using var server = TestServer.Start(options: options => options.Command(Define("X-EXPS2", SmtpSessionStates.Any, ReplyOkAsync)));

            using var client = await server.ConnectAndReadGreetingAsync();

            Assert.Equal("250 Ok", await client.CommandAsync("x-exps2"));
            Assert.Equal("250 Ok", await client.CommandAsync("X-EXPS2 parameter"));
            Assert.StartsWith("502 ", await client.CommandAsync("X-EXPS"));
            Assert.StartsWith("502 ", await client.CommandAsync("X-EXPS22"));
            Assert.StartsWith("502 ", await client.CommandAsync("X_EXPS2"));
        }

        [Theory]
        [InlineData("")]
        [InlineData("1ABC")]
        [InlineData("-ABC")]
        [InlineData("AB C")]
        [InlineData("AB\r\nC")]
        [InlineData("VRF\u00dc")]
        [InlineData("A:B")]
        public void Definition_WithANameThatIsNotAName_IsRejected(string name)
        {
            Assert.Throws<ArgumentException>(() => new SmtpCommandDefinition(name, SmtpSessionStates.Any, _ => null));
        }

        [Fact]
        public void Definition_WithoutAState_IsRejected()
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new SmtpCommandDefinition("VRFY", SmtpSessionStates.None, _ => null));
            Assert.Throws<ArgumentOutOfRangeException>(() => new SmtpCommandDefinition("VRFY", (SmtpSessionStates)64, _ => null));
            Assert.Throws<ArgumentNullException>(() => new SmtpCommandDefinition(null!, SmtpSessionStates.Any, _ => null));
            Assert.Throws<ArgumentNullException>(() => new SmtpCommandDefinition("VRFY", SmtpSessionStates.Any, (Func<string, SmtpCommand?>)null!));
            Assert.Throws<ArgumentNullException>(() => new SmtpCommandDefinition("VRFY", SmtpSessionStates.Any, (SmtpCommandParser)null!));
        }

        [Theory]
        [InlineData(SmtpSessionStates.None)]
        [InlineData(SmtpSessionStates.Any)]
        [InlineData(SmtpSessionStates.Initialized | SmtpSessionStates.WaitingForMail)]
        [InlineData((SmtpSessionStates)64)]
        public void Definition_WithANextStateThatIsNotOneState_IsRejected(SmtpSessionStates nextState)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new SmtpCommandDefinition("VRFY", SmtpSessionStates.Any, _ => null) { NextState = nextState });
        }

        [Theory]
        [InlineData("")]
        [InlineData(" XTEST")]
        [InlineData("XTEST\r\n250 STARTTLS")]
        [InlineData("XTEST\n")]
        [InlineData("XT\u00c4ST")]
        public void Definition_WithAKeywordThatCannotBeAnnounced_IsRejected(string keyword)
        {
            // a line break in the keyword would add a line to the reply to EHLO
            Assert.Throws<ArgumentException>(() => new SmtpCommandDefinition("XTEST", SmtpSessionStates.Any, _ => null) { EhloKeyword = keyword });
        }

        [Theory]
        [InlineData("MAIL")]
        [InlineData("mail")]
        [InlineData("StartTls")]
        [InlineData("VRFY")]
        public void Options_WithACommandThatIsDefinedTwice_AreNotBuilt(string name)
        {
            var builder = new SmtpServerOptionsBuilder()
                .Command(VrfyCommand.Definition)
                .Command(new SmtpCommandDefinition(name, SmtpSessionStates.Any, _ => null));

            // the first definition would win silently, and a command of the server is replaced with a command factory
            var exception = Assert.Throws<ArgumentException>(() => builder.Build());
            Assert.Contains(name, exception.Message);
        }

        [Fact]
        public void Options_ListTheCommandsOfTheApplication()
        {
            Assert.Empty(new SmtpServerOptionsBuilder().Build().Commands);

            var options = new SmtpServerOptionsBuilder().Command(VrfyCommand.Definition).Build();

            Assert.Same(VrfyCommand.Definition, Assert.Single(options.Commands));
            Assert.Equal("VRFY", VrfyCommand.Definition.Name);
            Assert.Equal(SmtpSessionStates.WaitingForMail | SmtpSessionStates.WithinTransaction | SmtpSessionStates.CanAcceptData, VrfyCommand.Definition.States);
            Assert.Null(VrfyCommand.Definition.NextState);
            Assert.Null(VrfyCommand.Definition.CanExecute);
            Assert.Null(VrfyCommand.Definition.EhloKeyword);

            Assert.Throws<ArgumentNullException>(() => new SmtpServerOptionsBuilder().Command(null!));
        }
    }
}
