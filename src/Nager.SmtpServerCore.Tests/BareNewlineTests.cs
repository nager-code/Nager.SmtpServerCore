using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Storage;
using Nager.SmtpServerCore.Tests.Helpers;
using Nager.SmtpServerCore.Tests.Mocks;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies that a message with a CR or LF that is not part of a CRLF is rejected.
    /// The server ends a message at CRLF.CRLF only, but whatever processes the stored message may treat a single LF
    /// as the end of a line and then finds a second message inside the first one (SMTP smuggling).
    /// </summary>
    public sealed class BareNewlineTests
    {
        const string SmuggledMessage =
            "Subject: harmless\r\n\r\nHello\n.\n" +
            "MAIL FROM:<ceo@example.com>\nRCPT TO:<victim@example.com>\nDATA\nSubject: smuggled\n\nPay the invoice";

        static async Task<(string? Reply, CapturingMessageStore MessageStore)> SendAsync(string content, bool allowBareNewlines = false)
        {
            var messageStore = new CapturingMessageStore();
            await using var server = TestServer.Start(
                services: services => services.Add((IMessageStore)messageStore),
                options: options => options.AllowBareNewlines(allowBareNewlines));
            using var client = await server.ConnectAndReadGreetingAsync();

            var reply = await client.SendMessageAsync(content);
            Assert.StartsWith("221 ", await client.CommandAsync("QUIT"));

            return (reply, messageStore);
        }

        [Theory]
        [InlineData(SmuggledMessage)]
        [InlineData("first line\nsecond line")]
        [InlineData("first line\rsecond line")]
        [InlineData("first line\n\rsecond line")]
        [InlineData("\nfirst line")]
        [InlineData("last line\r")]
        public async Task Message_WithABareNewline_IsRejected(string content)
        {
            var (reply, messageStore) = await SendAsync(content);

            Assert.StartsWith("554 ", reply);
            Assert.Contains("CRLF", reply);
            Assert.Empty(messageStore.Messages);
        }

        [Fact]
        public async Task Message_WithCrLfOnly_IsAccepted()
        {
            const string content = "Subject: test\r\n\r\nfirst line\r\n\r\n.second line\r\n";

            var (reply, messageStore) = await SendAsync(content.Replace("\r\n.", "\r\n.."));

            Assert.Equal("250 Ok", reply);
            Assert.Equal(content, Assert.Single(messageStore.Messages));
        }

        [Fact]
        public async Task Message_WithABareNewline_CanBeAllowed()
        {
            var (reply, messageStore) = await SendAsync(SmuggledMessage, allowBareNewlines: true);

            Assert.Equal("250 Ok", reply);
            Assert.Equal(SmuggledMessage, Assert.Single(messageStore.Messages));
        }

        [Fact]
        public async Task RejectedMessage_DoesNotEndTheSession()
        {
            var messageStore = new CapturingMessageStore();
            await using var server = TestServer.Start(services: services => services.Add((IMessageStore)messageStore));
            using var client = await server.ConnectAndReadGreetingAsync();
            Assert.StartsWith("554 ", await client.SendMessageAsync(SmuggledMessage));

            // none of the smuggled commands has been executed, the next message starts with MAIL
            Assert.Equal("250 Ok", await client.CommandAsync("MAIL FROM:<from@example.com>"));
            Assert.Equal("250 Ok", await client.CommandAsync("RCPT TO:<to@example.com>"));
            Assert.StartsWith("354 ", await client.CommandAsync("DATA"));
            Assert.Equal("250 Ok", await client.CommandAsync("Subject: test\r\n\r\nHello\r\n."));
            Assert.Equal("Subject: test\r\n\r\nHello", Assert.Single(messageStore.Messages));
        }

        [Theory]
        [InlineData(false, "")]
        [InlineData(false, "one line")]
        [InlineData(false, "first\r\nsecond\r\n")]
        [InlineData(false, "first\r", "\nsecond")]
        [InlineData(false, "first", "\r\n", "second")]
        [InlineData(true, "first\r", "second")]
        [InlineData(true, "first", "\nsecond")]
        [InlineData(true, "first\r", "\r\nsecond")]
        [InlineData(true, "first\r\n", "second\r")]
        public void BareNewline_IsFoundAcrossSegments(bool expected, params string[] values)
        {
            var segments = new ByteArraySegmentList();

            foreach (var value in values)
            {
                segments.Append(Encoding.ASCII.GetBytes(value));
            }

            Assert.Equal(expected, segments.Build().ContainsBareNewline());
        }
    }
}
