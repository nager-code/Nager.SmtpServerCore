using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Mail;
using Nager.SmtpServerCore.Protocol;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    public class SmtpParserTests
    {
        /// <summary>
        /// A rule of the syntax: it reads the line from the position and moves the position behind the text it has read.
        /// </summary>
        delegate bool Rule(ReadOnlySpan<byte> line, ref int position);

        static bool TryMake(string text, out SmtpCommand command, out SmtpResponse errorResponse)
        {
            var buffer = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(text));

            var successful = new SmtpParser(new SmtpCommandFactory()).TryMake(ref buffer, out var made, out var response);

            // the tests check which of the two is null
            command = made!;
            errorResponse = response!;

            return successful;
        }

        /// <summary>
        /// Applies the rule to the start of the text.
        /// </summary>
        /// <param name="rule">The rule to apply.</param>
        /// <param name="text">The text to read.</param>
        /// <param name="read">The part of the text that the rule has read.</param>
        /// <returns>true if the text starts with something that follows the rule, false if not.</returns>
        static bool TryRead(Rule rule, string text, out string read)
        {
            var line = Encoding.UTF8.GetBytes(text);
            var position = 0;

            var result = rule(line, ref position);

            read = Encoding.UTF8.GetString(line, 0, position);

            return result;
        }

        [Fact]
        public void CanMakeUnrecognized()
        {
            // act
            var result = TryMake("ABCDE FGHIJ KLMNO", out var command, out var errorResponse);

            // assert
            Assert.False(result);
            Assert.Null(command);
            Assert.Equal(SmtpReplyCode.CommandNotImplemented, errorResponse.ReplyCode);
        }

        [Fact]
        public void CanMakeQuit()
        {
            // act
            var result = TryMake("QUIT", out var command, out _);

            // assert
            Assert.True(result);
            Assert.True(command is QuitCommand);
        }

        [Fact]
        public void CanMakeNoop()
        {
            // act
            var result = TryMake("NOOP", out var command, out _);

            // assert
            Assert.True(result);
            Assert.True(command is NoopCommand);
        }

        [Theory]
        [InlineData("DATA", typeof(DataCommand))]
        [InlineData("RSET", typeof(RsetCommand))]
        [InlineData("STARTTLS", typeof(StartTlsCommand))]
        [InlineData("quit", typeof(QuitCommand))]
        [InlineData("Data ", typeof(DataCommand))]
        [InlineData("RSET\t", typeof(RsetCommand))]
        [InlineData("NOOP with a text that has no meaning", typeof(NoopCommand))]
        public void CanMakeCommandWithoutParameter(string input, Type type)
        {
            // act
            var result = TryMake(input, out var command, out var errorResponse);

            // assert
            Assert.True(result);
            Assert.IsType(type, command);
            Assert.Null(errorResponse);
        }

        [Theory]
        [InlineData("DATA now")]
        [InlineData("QUIT 1")]
        [InlineData("RSET all")]
        [InlineData("STARTTLS please")]
        public void CanNotMakeCommandWithoutParameter(string input)
        {
            // act
            var result = TryMake(input, out var command, out var errorResponse);

            // assert
            Assert.False(result);
            Assert.Null(command);
            Assert.Equal(SmtpReplyCode.SyntaxError, errorResponse.ReplyCode);
        }

        [Fact]
        public void CanMakeHelo()
        {
            // act
            var result = TryMake("HELO abc-1-def.mail.com", out var command, out _);

            // assert
            Assert.True(result);
            Assert.True(command is HeloCommand);
            Assert.Equal("abc-1-def.mail.com", ((HeloCommand)command).DomainOrAddress);
        }

        [Theory]
        [InlineData("HELO abc.")]
        [InlineData("HELO -abc.com")]
        [InlineData("HELO ////")]
        public void CanNotMakeHelo(string input)
        {
            // act
            var result = TryMake(input, out var command, out var errorResponse);

            // assert
            Assert.False(result);
            Assert.Null(command);
            Assert.NotNull(errorResponse);
        }

        [Theory]
        [InlineData("EHLO abc-1-def.mail.com", "abc-1-def.mail.com")]
        [InlineData("EHLO 192.168.1.200", "192.168.1.200")]
        [InlineData("EHLO [192.168.1.200]", "192.168.1.200")]
        [InlineData("EHLO [IPv6:ABCD:EF01:2345:6789:ABCD:EF01:2345:6789]", "IPv6:ABCD:EF01:2345:6789:ABCD:EF01:2345:6789")]
        public void CanMakeEhlo(string input, string domainOrAddress)
        {
            // act
            var result = TryMake(input, out var command, out _);

            // assert
            Assert.True(result);
            Assert.True(command is EhloCommand);
            Assert.Equal(domainOrAddress, ((EhloCommand)command).DomainOrAddress);
        }

        [Fact]
        public void CanMakeAuthPlain()
        {
            // act
            var result = TryMake("AUTH PLAIN Y2Fpbi5vc3VsbGl2YW5AZ21haWwuY29t", out var command, out _);

            // assert
            Assert.True(result);
            Assert.True(command is AuthCommand);
            Assert.Same(AuthenticationMechanism.Plain, ((AuthCommand)command).Mechanism);
            Assert.Equal("Y2Fpbi5vc3VsbGl2YW5AZ21haWwuY29t", ((AuthCommand)command).Parameter);
        }

        [Fact]
        public void CanMakeAuthLogin()
        {
            // act
            var result = TryMake("AUTH LOGIN Y2Fpbi5vc3VsbGl2YW5AZ21haWwuY29t", out var command, out _);

            // assert
            Assert.True(result);
            Assert.True(command is AuthCommand);
            Assert.Same(AuthenticationMechanism.Login, ((AuthCommand)command).Mechanism);
            Assert.Equal("Y2Fpbi5vc3VsbGl2YW5AZ21haWwuY29t", ((AuthCommand)command).Parameter);
        }

        [Theory]
        [InlineData("AUTH LOGIN", "LOGIN")]
        [InlineData("auth plain", "PLAIN")]
        [InlineData("AUTH LOGIN ", "LOGIN")]
        public void CanMakeAuthWithoutResponse(string input, string mechanism)
        {
            // act
            var result = TryMake(input, out var command, out _);

            // assert
            Assert.True(result);
            Assert.Equal(mechanism, ((AuthCommand)command).Mechanism.Name);
            Assert.Null(((AuthCommand)command).Parameter);
        }

        [Theory]
        [InlineData("AUTH", SmtpReplyCode.SyntaxError)]
        [InlineData("AUTH CRAM-MD5", SmtpReplyCode.CommandParameterNotImplemented)]
        [InlineData("AUTH PLAIN !", SmtpReplyCode.SyntaxError)]
        public void CanNotMakeAuth(string input, SmtpReplyCode replyCode)
        {
            // act
            var result = TryMake(input, out var command, out var errorResponse);

            // assert
            Assert.False(result);
            Assert.Null(command);
            Assert.Equal(replyCode, errorResponse.ReplyCode);
        }

        [Theory]
        [InlineData("MAIL FROM:<cain.osullivan@gmail.com>", "cain.osullivan", "gmail.com")]
        [InlineData(@"MAIL FROM:<""Abc@def""@example.com>", "Abc@def", "example.com")]
        [InlineData("MAIL FROM:<pelé@example.com> SMTPUTF8", "pelé", "example.com", "SMTPUTF8")]
        public void CanMakeMail(string input, string user, string host, string? extension = null)
        {
            // act
            var result = TryMake(input, out var command, out _);

            // assert
            Assert.True(result);
            Assert.True(command is MailCommand);
            Assert.Equal(user, ((MailCommand)command).Address.User);
            Assert.Equal(host, ((MailCommand)command).Address.Host);

            if (extension != null)
            {
                Assert.True(((MailCommand)command).Parameters.ContainsKey(extension));
            }
        }

        [Fact]
        public void CanMakeMailWithNoAddress()
        {
            // act
            var result = TryMake("MAIL FROM:<>", out var command, out _);

            // assert
            Assert.True(result);
            Assert.True(command is MailCommand);
            Assert.NotNull(((MailCommand)command).Address);
            Assert.Equal(string.Empty, ((MailCommand)command).Address.Host);
            Assert.Equal(string.Empty, ((MailCommand)command).Address.User);
        }

        [Fact]
        public void CanMakeMailWithBlankAddress()
        {
            // act
            var result = TryMake("MAIL FROM:<   >", out var command, out _);

            // assert
            Assert.True(result);
            Assert.True(command is MailCommand);
            Assert.NotNull(((MailCommand)command).Address);
            Assert.Equal(string.Empty, ((MailCommand)command).Address.Host);
            Assert.Equal(string.Empty, ((MailCommand)command).Address.User);
        }

        [Theory]
        [InlineData("MAIL FROM:cain")]
        public void CanNotMakeMail(string input)
        {
            // act
            var result = TryMake(input, out _, out var errorResponse);

            // assert
            Assert.False(result);
            Assert.NotNull(errorResponse);
        }

        [Theory]
        [InlineData("RCPT TO:<cain.osullivan@gmail.com>", "cain.osullivan", "gmail.com")]
        [InlineData(@"RCPT TO:<""Abc@def""@example.com>", "Abc@def", "example.com")]
        [InlineData("RCPT TO:<pelé@example.com>", "pelé", "example.com")]
        [InlineData("RCPT TO:<@example1.com:someone@example.com>", "someone", "example.com")]
        [InlineData("RCPT TO:<@example1.com,@example2.com:someone@example.com>", "someone", "example.com")]
        [InlineData("RCPT TO:<example/example@example.com>", "example/example", "example.com")]
        public void CanMakeRcpt(string input, string user, string host)
        {
            // act
            var result = TryMake(input, out var command, out _);

            // assert
            Assert.True(result);
            Assert.True(command is RcptCommand);
            Assert.Equal(user, ((RcptCommand)command).Address.User);
            Assert.Equal(host, ((RcptCommand)command).Address.Host);
        }

        [Theory]
        [InlineData("RCPT TO:<someone@@example.com>")]
        [InlineData("RCPT TO:<someone@example..com>")]
        [InlineData("RCPT TO:<someone@-examplecom>")]
        public void CanNotMakeRcpt(string input)
        {
            // act
            var result = TryMake(input, out _, out _);

            // assert
            Assert.False(result);
        }

        [Theory]
        [InlineData("EHLO example.com")]
        [InlineData("EHLO [IPv6:2001:db8::1]")]
        [InlineData("MAIL FROM:<@a.example,@b.example:\"quoted \\\" user\"@example.com> SIZE=100 BODY=8BITMIME SMTPUTF8")]
        [InlineData("RCPT TO:<jörg@exämple.com> NOTIFY=SUCCESS,FAILURE")]
        [InlineData("AUTH PLAIN dGVzdAB0ZXN0AHRlc3Q=")]
        [InlineData("RCPT TO:<someone@example..com>")]
        [InlineData("NOOP")]
        public void CommandInSeveralBlocks_IsReadLikeACommandInOneBlock(string input)
        {
            // arrange
            var line = Encoding.UTF8.GetBytes(input);
            var expected = Describe(new ReadOnlySequence<byte>(line));

            // act and assert: two blocks, split at every position
            for (var position = 1; position < line.Length; position++)
            {
                var segments = new ByteArraySegmentList();
                segments.Append(line.AsSpan(0, position).ToArray());
                segments.Append(line.AsSpan(position).ToArray());

                Assert.Equal(expected, Describe(segments.Build()));
            }

            // act and assert: a block for every byte
            var bytes = new ByteArraySegmentList();

            foreach (var value in line)
            {
                bytes.Append(new[] { value });
            }

            Assert.Equal(expected, Describe(bytes.Build()));

            static string Describe(ReadOnlySequence<byte> buffer)
            {
                var result = new SmtpParser(new SmtpCommandFactory()).TryMake(ref buffer, out var command, out var errorResponse);

                return command switch
                {
                    EhloCommand ehlo => $"EHLO {ehlo.DomainOrAddress}",
                    MailCommand mail => $"MAIL {mail.Address.User} {mail.Address.Host} {string.Join(",", mail.Parameters)}",
                    RcptCommand rcpt => $"RCPT {rcpt.Address.User} {rcpt.Address.Host}",
                    AuthCommand auth => $"AUTH {auth.Mechanism.Name} {auth.Parameter}",
                    _ => $"{result} {command?.Name} {errorResponse?.ReplyCode} {errorResponse?.Message}",
                };
            }
        }

        [Fact]
        public void CanMakeAtom()
        {
            // act
            var made = TryRead(SmtpAddressSyntax.TryReadAtom, "hello", out var atom);

            // assert
            Assert.True(made);
            Assert.Equal("hello", atom);
        }

        [Fact]
        public void CanMakeDotString()
        {
            // act
            var made = TryRead(SmtpAddressSyntax.TryReadDotString, "abc.def.hij", out var dotString);

            // assert
            Assert.True(made);
            Assert.Equal("abc.def.hij", dotString);
        }

        [Fact]
        public void CanMakeLocalPart()
        {
            // act
            var made = TryRead(SmtpAddressSyntax.TryReadLocalPart, "abc", out var localPart);

            // assert
            Assert.True(made);
            Assert.Equal("abc", localPart);
        }

        [Theory]
        [InlineData("abc")]
        [InlineData("123")]
        [InlineData("a1-b2")]
        [InlineData("a-1-b-2")]
        public void CanMakeSubdomain(string input)
        {
            // act
            var made = TryRead(SmtpAddressSyntax.TryReadSubdomain, input, out var subdomain);

            // assert
            Assert.True(made);
            Assert.Equal(input, subdomain);
        }

        [Fact]
        public void CanMakeDomain()
        {
            // act
            var made = TryRead(SmtpAddressSyntax.TryReadDomain, "123.abc.com", out var domain);

            // assert
            Assert.True(made);
            Assert.Equal("123.abc.com", domain);
        }

        [Theory]
        [InlineData("abc.")]
        [InlineData("-abc.com")]
        [InlineData(".abc")]
        [InlineData("abc..com")]
        [InlineData("")]
        public void CanNotMakeDomain(string input)
        {
            // act
            var made = TryRead(SmtpAddressSyntax.TryReadDomain, input, out var domain);

            // assert: nothing has been read
            Assert.False(made);
            Assert.Equal(string.Empty, domain);
        }

        [Theory]
        [InlineData("cain.osullivan@gmail.com", "cain.osullivan", "gmail.com")]
        [InlineData(@"""Abc@def""@example.com", "Abc@def", "example.com")]
        [InlineData(@"""Abc\@def""@example.com", "Abc@def", "example.com")]
        [InlineData(@"""Fred Bloggs""@example.com", "Fred Bloggs", "example.com")]
        [InlineData(@"""Joe\\Blow""@example.com", "Joe\\Blow", "example.com")]
        [InlineData(@"customer/department=shipping@example.com", "customer/department=shipping", "example.com")]
        [InlineData(@"$A12345@example.com", "$A12345", "example.com")]
        [InlineData(@"!def!xyz%abc@example.com", "!def!xyz%abc", "example.com")]
        [InlineData(@"_somename@example.com", "_somename", "example.com")]
        [InlineData(@"somename@127.0.0.1", "somename", "127.0.0.1")]
        public void CanMakeMailbox(string email, string user, string host)
        {
            // arrange
            var line = Encoding.UTF8.GetBytes(email);
            var position = 0;

            // act
            var made = SmtpAddressSyntax.TryReadMailbox(line, ref position, out var mailbox);

            // assert
            Assert.True(made);
            Assert.NotNull(mailbox);
            Assert.Equal(line.Length, position);
            Assert.Equal(user, mailbox.User);
            Assert.Equal(host, mailbox.Host);
        }

        [Fact]
        public void CanMakePlusAddressMailBox()
        {
            // arrange
            var line = Encoding.UTF8.GetBytes("cain.osullivan+plus@gmail.com");
            var position = 0;

            // act
            var made = SmtpAddressSyntax.TryReadMailbox(line, ref position, out var mailbox);

            // assert
            Assert.True(made);
            Assert.NotNull(mailbox);
            Assert.Equal("cain.osullivan+plus", mailbox.User);
            Assert.Equal("gmail.com", mailbox.Host);
        }

        [Fact]
        public void CanMakeAtDomain()
        {
            // act
            var made = TryRead(SmtpAddressSyntax.TryReadAtDomain, "@gmail.com", out var atDomain);

            // assert
            Assert.True(made);
            Assert.Equal("@gmail.com", atDomain);
        }

        [Fact]
        public void CanMakeAtDomainList()
        {
            // act
            var made = TryRead(SmtpAddressSyntax.TryReadAtDomainList, "@gmail.com,@hotmail.com", out var atDomainList);

            // assert
            Assert.True(made);
            Assert.Equal("@gmail.com,@hotmail.com", atDomainList);
        }

        [Fact]
        public void CanMakePath()
        {
            // arrange
            var line = Encoding.UTF8.GetBytes("<@gmail.com,@hotmail.com:cain.osullivan@gmail.com>");
            var position = 0;

            // act
            var made = SmtpAddressSyntax.TryReadPath(line, ref position, out var mailbox);

            // assert
            Assert.True(made);
            Assert.NotNull(mailbox);
            Assert.Equal(line.Length, position);
            Assert.Equal("cain.osullivan", mailbox.User);
            Assert.Equal("gmail.com", mailbox.Host);
        }

        [Fact]
        public void CanMakeReversePath()
        {
            // arrange
            var line = Encoding.UTF8.GetBytes("<@gmail.com,@hotmail.com:cain.osullivan@gmail.com>");
            var position = 0;

            // act
            var made = SmtpAddressSyntax.TryReadReversePath(line, ref position, out var mailbox);

            // assert
            Assert.True(made);
            Assert.NotNull(mailbox);
            Assert.Equal(line.Length, position);
            Assert.Equal("cain.osullivan", mailbox.User);
            Assert.Equal("gmail.com", mailbox.Host);
        }

        [Fact]
        public void CanMakeEmptyReversePath()
        {
            // arrange
            var line = Encoding.UTF8.GetBytes("<>");
            var position = 0;

            // act
            var made = SmtpAddressSyntax.TryReadReversePath(line, ref position, out var mailbox);

            // assert
            Assert.True(made);
            Assert.Equal(line.Length, position);
            Assert.Same(Mailbox.Empty, mailbox);
        }

        [Fact]
        public void CanMakeAddressLiteral()
        {
            // act
            var made = TryRead(SmtpAddressSyntax.TryReadAddressLiteral, "[ 127.0.0.1 ]", out var address);

            // assert
            Assert.True(made);
            Assert.Equal("[ 127.0.0.1 ]", address);
        }

        [Fact]
        public void CanMakeMailParameters()
        {
            // arrange
            var line = Encoding.UTF8.GetBytes("SIZE=123 ABC=DEF ABCDE ZZZ=123");
            var position = 0;

            // act
            var made = SmtpParameterSyntax.TryReadParameters(line, ref position, out var parameters);

            // assert
            Assert.True(made);
            Assert.NotNull(parameters);
            Assert.Equal(line.Length, position);
            Assert.Equal(4, parameters.Count);
            Assert.True(parameters.ContainsKey("SIZE"));
            Assert.Equal("123", parameters["SIZE"]);
            Assert.True(parameters.ContainsKey("ABC"));
            Assert.Equal("DEF", parameters["ABC"]);
            Assert.True(parameters.ContainsKey("ZZZ"));
            Assert.Equal("123", parameters["ZZZ"]);
            Assert.True(parameters.ContainsKey("ABCDE"));
            Assert.Null(parameters["ABCDE"]);
        }

        [Theory]
        [InlineData("SIZE=1 SIZE=2")]
        [InlineData("SIZE=1 size=2")]
        [InlineData("SIZE=")]
        [InlineData("=1")]
        [InlineData("SIZE=1=2")]
        [InlineData("-SIZE=1")]
        public void CanNotMakeMailParameters(string input)
        {
            // arrange
            var line = Encoding.UTF8.GetBytes(input);
            var position = 0;

            // act
            var made = SmtpParameterSyntax.TryReadParameters(line, ref position, out var parameters);

            // assert
            Assert.False(made);
            Assert.Null(parameters);
            Assert.Equal(0, position);
        }

        [Theory]
        [InlineData("bWF0dGVvQHBoYXNjb2RlLm9yZw==")]
        [InlineData("AHVzZXIAcGFzc3dvcmQ=")]
        [InlineData("Y2Fpbi5vc3VsbGl2YW5AZ21haWwuY29t")]
        public void CanMakeBase64(string input)
        {
            // act
            var made = TryRead(SmtpSyntax.TryReadBase64, input, out var base64);

            // assert
            Assert.True(made);
            Assert.Equal(input, base64);
        }

        [Theory]
        [InlineData("0")]
        [InlineData("A9")]
        [InlineData("ABC")]
        [InlineData("ABCD")]
        [InlineData("1BCD")]
        [InlineData("1BC2")]
        [InlineData("1B2D")]
        [InlineData("1B23")]
        [InlineData("AB23")]
        public void CanMake16BitHexNumber(string input)
        {
            // act
            var result = TryRead(SmtpAddressSyntax.TryReadHex16, input, out var hexNumber);

            // assert
            Assert.True(result);
            Assert.Equal(input, hexNumber);
        }

        [Theory]
        [InlineData("!")]
        [InlineData("G")]
        [InlineData("Z321")]
        [InlineData("12345")]
        [InlineData("ABCDE")]
        [InlineData("1G")]
        [InlineData("")]
        public void CanNotMake16BitHex(string input)
        {
            // act
            var result = TryRead(SmtpAddressSyntax.TryReadHex16, input, out _);

            // assert
            Assert.False(result);
        }

        [Theory]
        [InlineData("127.0.0.1")]
        public void CanMakeIPv4AddressLiteral(string input)
        {
            // act
            var made = TryRead(SmtpAddressSyntax.TryReadIPv4Address, input, out var address);

            // assert
            Assert.True(made);
            Assert.Equal(input, address);
        }

        [Theory]
        [InlineData("0")]
        [InlineData("0.0")]
        [InlineData("0.0.0")]
        [InlineData("999.999.999.999")]
        public void CanNotMakeIPv4AddressLiteral(string input)
        {
            // act
            var made = TryRead(SmtpAddressSyntax.TryReadIPv4Address, input, out _);

            // assert
            Assert.False(made);
        }

        [Theory]
        [InlineData("IPv6:ABCD:EF01:2345:6789:ABCD:EF01:2345:6789")]
        [InlineData("IPv6:::1")]
        public void CanMakeIPv6AddressLiteral(string input)
        {
            // act
            var result = TryRead(SmtpAddressSyntax.TryReadIPv6AddressLiteral, input, out var address);

            // assert
            Assert.True(result);
            Assert.Equal(input, address);
        }

        [Theory]
        [InlineData("ABCD:EF01:2345:6789:ABCD:EF01:2345:6789")]
        [InlineData("2001:DB8::8:800:200C:417A")]
        [InlineData("FF01::101")]
        [InlineData("::1")]
        [InlineData("::")]
        [InlineData("0:0:0:0:0:0:13.1.68.3")]
        [InlineData("0:0:0:0:0:FFFF:129.144.52.38")]
        [InlineData("::13.1.68.3")]
        [InlineData("::FFFF:129.144.52.38")]
        public void CanMakeIPv6Address(string input)
        {
            // act
            var result = TryRead(SmtpAddressSyntax.TryReadIPv6Address, input, out var address);

            // assert
            Assert.True(result);
            Assert.Equal(input, address);
        }

        [Theory]
        [InlineData("ABCD:EF01:2345:6789:ABCD:EF01:2345")]
        [InlineData("ABCD:EF01:ZZZZ:6789:ABCD:EF01:2345:6789")]
        public void CanNotMakeIPv6AddressLiteral(string input)
        {
            // act
            var result = TryRead(SmtpAddressSyntax.TryReadIPv6AddressLiteral, "IPv6:" + input, out _);

            // assert
            Assert.False(result);
        }
    }
}
