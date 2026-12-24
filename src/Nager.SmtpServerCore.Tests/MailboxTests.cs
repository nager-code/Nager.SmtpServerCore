using Nager.SmtpServerCore.Mail;
using Nager.SmtpServerCore.Protocol;
using System.Buffers;
using System.Linq;
using System.Text;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies how the address of a sender or recipient is converted into a <see cref="Mailbox"/> and back.
    /// </summary>
    public sealed class MailboxTests
    {
        static IMailbox ParseRecipient(string address)
        {
            var buffer = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes($"RCPT TO:<{address}>"));

            Assert.True(new SmtpParser(new SmtpCommandFactory()).TryMake(ref buffer, out var command, out var errorResponse), errorResponse?.Message);

            return Assert.IsType<RcptCommand>(command).Address;
        }

        [Fact]
        public void QuotedUser_CannotInjectLineBreaks()
        {
            // the client sends a backslash followed by the letters r and n, not a line break
            var mailbox = ParseRecipient(@"""x\r\nRCPT TO:\x3cvictim@evil.test\x3e""@example.com");

            Assert.DoesNotContain(mailbox.User, char.IsControl);
            Assert.Equal("xrnRCPT TO:x3cvictim@evil.testx3e", mailbox.User);
            Assert.Equal("example.com", mailbox.Host);
        }

        [Theory]
        [InlineData(@"""a\""""@example.com", "a\"")]
        [InlineData(@"""\""a""@example.com", "\"a")]
        [InlineData(@"""a\\""@example.com", "a\\")]
        [InlineData(@"""a\u1""@example.com", "au1")]
        [InlineData(@"""John Doe""@example.com", "John Doe")]
        public void QuotedUser_KeepsTheQuotedCharacters(string address, string user)
        {
            var mailbox = ParseRecipient(address);

            Assert.Equal(user, mailbox.User);
            Assert.Equal("example.com", mailbox.Host);
        }

        [Theory]
        [InlineData("Postmaster")]
        [InlineData("postmaster")]
        [InlineData("POSTMASTER")]
        public void Postmaster_CanBeAddressedWithoutADomain(string address)
        {
            // RFC 5321 section 4.1.1.3: the server has to accept this address
            var mailbox = ParseRecipient(address);

            Assert.Equal(address, mailbox.User);
            Assert.Equal(string.Empty, mailbox.Host);
            Assert.Equal(address, mailbox.AsAddress());
        }

        [Fact]
        public void AddressWithoutAHost_IsReadAndWrittenTheSameWay()
        {
            var mailbox = new Mailbox("Postmaster");

            Assert.Equal("Postmaster", mailbox.User);
            Assert.Equal(string.Empty, mailbox.Host);
            Assert.Equal("Postmaster", new Mailbox(mailbox.AsAddress()!).AsAddress());
        }

        [Fact]
        public void InternationalizedHost_IsPreserved()
        {
            var mailbox = ParseRecipient("jörg@exämple.com");

            Assert.Equal("jörg", mailbox.User);
            Assert.Equal("exämple.com", mailbox.Host);
        }

        [Theory]
        [InlineData("user", "user@example.com")]
        [InlineData("first.last+tag", "first.last+tag@example.com")]
        [InlineData("pelé", "pelé@example.com")]
        [InlineData("victim@evil.test", "\"victim@evil.test\"@example.com")]
        [InlineData("John Doe", "\"John Doe\"@example.com")]
        [InlineData("a\"b\\c", "\"a\\\"b\\\\c\"@example.com")]
        [InlineData(".user", "\".user\"@example.com")]
        [InlineData("", "\"\"@example.com")]
        public void AsAddress_QuotesTheUserOnlyWhenRequired(string user, string address)
        {
            Assert.Equal(address, new Mailbox(user, "example.com").AsAddress()!);
        }

        [Theory]
        [InlineData("user")]
        [InlineData("victim@evil.test")]
        [InlineData("John Doe")]
        [InlineData("a\"b\\c")]
        [InlineData("")]
        [InlineData("ends with a backslash\\")]
        public void AsAddress_CanBeConvertedBackToTheSameMailbox(string user)
        {
            var mailbox = new Mailbox(new Mailbox(user, "example.com").AsAddress()!);

            Assert.Equal(user, mailbox.User);
            Assert.Equal("example.com", mailbox.Host);
        }

        [Fact]
        public void QuotedAtSign_DoesNotChangeTheHost()
        {
            var received = ParseRecipient("\"victim@evil.test\"@example.com");

            var mailbox = new Mailbox(received.AsAddress()!);

            Assert.Equal("victim@evil.test", mailbox.User);
            Assert.Equal("example.com", mailbox.Host);
        }

        [Theory]
        [InlineData("user@example.com", "user", "example.com")]
        [InlineData(" user @ example.com ", "user", "example.com")]
        [InlineData("a@b@example.com", "a@b", "example.com")]
        public void Address_IsSplitAtTheLastAtSign(string address, string user, string host)
        {
            var mailbox = new Mailbox(address);

            Assert.Equal(user, mailbox.User);
            Assert.Equal(host, mailbox.Host);
        }

        [Fact]
        public void EmptyUser_IsReadAndWrittenTheSameWay()
        {
            var received = ParseRecipient("\"\"@example.com");

            // the address was returned as @example.com, which is not a valid address
            Assert.Equal(string.Empty, received.User);
            Assert.Equal("\"\"@example.com", received.AsAddress());
        }

        [Fact]
        public void EmptyMailbox_HasNoAddress()
        {
            // the sender of a bounce message: MAIL FROM:<>
            Assert.Null(Mailbox.Empty.AsAddress());
        }
    }
}
