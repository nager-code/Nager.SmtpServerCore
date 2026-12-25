using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Tests.Mocks;
using Nager.SmtpServerCore.Text;
using Nager.SmtpServerCore.Tests.Helpers;
using System.Buffers;
using System.IO;
using System.IO.Pipelines;
using System.Text;
using System.Threading.Tasks;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    public sealed class PipeReaderExtensionTests
    {
        static PipeReader CreatePipeReader(string text)
        {
            var stream = new MemoryStream(Encoding.ASCII.GetBytes(text));

            return PipeReader.Create(stream);
        }

        [Fact]
        // ReSharper disable once InconsistentNaming
        public async Task CanReadLineAndRemoveTrailingCRLF()
        {
            // arrange
            var reader = CreatePipeReader("abcde\r\n");

            var maxMessageSizeOptions = new MaxMessageSizeOptions();

            // act
            var line = await reader.ReadLineAsync(Encoding.ASCII, maxMessageSizeOptions, SmtpServerOptionsBuilder.DefaultMaxLineLength, cancellationToken: TestContext.Current.CancellationToken);

            // assert
            Assert.Equal(5, line.Length);
            Assert.Equal("abcde", line);
        }

        [Fact]
        // ReSharper disable once InconsistentNaming
        public async Task CanReadLinesWithInconsistentCRLF()
        {
            // arrange
            var reader = CreatePipeReader("ab\rcd\ne\r\n");

            var maxMessageSizeOptions = new MaxMessageSizeOptions();

            // act
            var line = await reader.ReadLineAsync(Encoding.ASCII, maxMessageSizeOptions, SmtpServerOptionsBuilder.DefaultMaxLineLength, cancellationToken: TestContext.Current.CancellationToken);

            // assert
            Assert.Equal(7, line.Length);
            Assert.Equal("ab\rcd\ne", line);
        }

        [Fact]
        // ReSharper disable once InconsistentNaming
        public async Task CanReadMultipleLines()
        {
            // arrange
            var reader = CreatePipeReader("abcde\r\nfghij\r\nklmno\r\n");

            var maxMessageSizeOptions = new MaxMessageSizeOptions();

            // act
            var line1 = await reader.ReadLineAsync(Encoding.ASCII, maxMessageSizeOptions, SmtpServerOptionsBuilder.DefaultMaxLineLength, cancellationToken: TestContext.Current.CancellationToken);
            var line2 = await reader.ReadLineAsync(Encoding.ASCII, maxMessageSizeOptions, SmtpServerOptionsBuilder.DefaultMaxLineLength, cancellationToken: TestContext.Current.CancellationToken);
            var line3 = await reader.ReadLineAsync(Encoding.ASCII, maxMessageSizeOptions, SmtpServerOptionsBuilder.DefaultMaxLineLength, cancellationToken: TestContext.Current.CancellationToken);

            // assert
            Assert.Equal("abcde", line1);
            Assert.Equal("fghij", line2);
            Assert.Equal("klmno", line3);
        }

        [Fact]
        public async Task CanReadBlockWithDotStuffingRemoved()
        {
            // arrange
            var reader = CreatePipeReader("abcd\r\n..1234\r\n.\r\n");

            var maxMessageSizeOptions = new MaxMessageSizeOptions();

            // act
            var text = "";
            await reader.ReadDotBlockAsync(buffer =>
            {
                text = StringUtil.Create(buffer);

                return Task.CompletedTask;
            },
            maxMessageSizeOptions,
            cancellationToken: TestContext.Current.CancellationToken);

            // assert
            Assert.Equal("abcd\r\n.1234", text);
        }

        [Fact]
        public async Task DotBlock_IsFoundHoweverTheDataArrives()
        {
            // 16 bytes fit into one block of the receive buffer, so the end of the message is spread over two blocks for some of the lengths
            for (var length = 8; length <= 24; length++)
            {
                var content = new string('a', length);
                var data = Encoding.ASCII.GetBytes(content + "\r\n.\r\n");

                // the data arrives in three parts
                for (var first = 1; first < data.Length - 1; first++)
                {
                    for (var second = first + 1; second < data.Length; second++)
                    {
                        var stream = new ChunkedStream(data[..first], data[first..second], data[second..]);
                        var reader = PipeReader.Create(stream, new StreamPipeReaderOptions(bufferSize: 16, minimumReadSize: 1));

                        string? text = null;
                        await reader.ReadDotBlockAsync(
                            buffer =>
                            {
                                text = Encoding.ASCII.GetString(buffer.ToArray());

                                return Task.CompletedTask;
                            },
                            new MaxMessageSizeOptions(),
                            TestContext.Current.CancellationToken);

                        Assert.True(text == content, $"{length} bytes that arrive as {first} + {second - first} + {data.Length - second} bytes: the end of the message was {(text == null ? "not found" : "found at the wrong place")}");
                    }
                }
            }
        }
    }
}
