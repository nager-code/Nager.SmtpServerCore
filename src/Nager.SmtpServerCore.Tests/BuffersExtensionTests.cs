using Nager.SmtpServerCore.IO;
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Text;
using Xunit;

namespace Nager.SmtpServerCore.Tests
{
    /// <summary>
    /// Verifies that the end of a message is found wherever the received data is split.
    /// The data is received in segments, their boundaries depend on how the data arrives from the network.
    /// </summary>
    public sealed class BuffersExtensionTests
    {
        const string EndOfMessage = "\r\n.\r\n";

        public static TheoryData<string> Data => new()
        {
            "ab\r\n.\r\ncd",
            "\r\n.\r\n",
            "a\r\n.\r",
            "\r\n\r\n.\r\n",
            "\r\r\n.\r\n",
            "\r\n.\r\n.\r\n",
            "\r\n.\r\r\n.\r\n",
            "\r\n.\r\n\r\n.\r\n",
            "abcdef",
        };

        /// <summary>
        /// Returns the data in segments, a bit that is set in the mask ends a segment after the byte with the index of the bit.
        /// </summary>
        static List<ByteArraySegment> Split(byte[] data, int mask)
        {
            var segments = new List<ByteArraySegment>();
            var start = 0;

            for (var i = 0; i < data.Length; i++)
            {
                if (i == data.Length - 1 || (mask & (1 << i)) != 0)
                {
                    var memory = new ReadOnlyMemory<byte>(data, start, i + 1 - start);

                    segments.Add(segments.Count == 0 ? new ByteArraySegment(memory) : segments[^1].Append(memory));
                    start = i + 1;
                }
            }

            return segments;
        }

        static ReadOnlySequence<byte> UpTo(List<ByteArraySegment> segments, int last)
        {
            return new ReadOnlySequence<byte>(segments[0], 0, segments[last], segments[last].Memory.Length);
        }

        static string Describe(List<ByteArraySegment> segments)
        {
            return string.Join(" | ", segments.ConvertAll(segment => Encoding.ASCII.GetString(segment.Memory.Span).Replace("\r", "\\r").Replace("\n", "\\n")));
        }

        [Theory]
        [MemberData(nameof(Data))]
        public void TryFind_FindsTheSequenceWhereverTheSegmentsEnd(string text)
        {
            var data = Encoding.ASCII.GetBytes(text);
            var expected = text.IndexOf(EndOfMessage, StringComparison.Ordinal);

            // every way to split the data into segments
            for (var mask = 0; mask < 1 << (data.Length - 1); mask++)
            {
                var segments = Split(data, mask);
                var buffer = UpTo(segments, segments.Count - 1);

                var head = buffer.Start;
                var found = buffer.TryFind(Encoding.ASCII.GetBytes(EndOfMessage), ref head, out var tail);

                Assert.True(found == (expected != -1), $"{Describe(segments)}: the sequence was {(found ? "found" : "not found")}");

                if (found)
                {
                    Assert.Equal(expected, buffer.Slice(buffer.Start, head).Length);
                    Assert.Equal(expected + EndOfMessage.Length, buffer.Slice(buffer.Start, tail).Length);
                }
            }
        }

        [Theory]
        [MemberData(nameof(Data))]
        public void TryFind_ContinuesWhenMoreDataHasArrived(string text)
        {
            var data = Encoding.ASCII.GetBytes(text);
            var expected = text.IndexOf(EndOfMessage, StringComparison.Ordinal);

            for (var mask = 0; mask < 1 << (data.Length - 1); mask++)
            {
                var segments = Split(data, mask);

                // the segments arrive one after the other, the search continues at the position that the search before has returned
                var head = UpTo(segments, 0).Start;

                for (var last = 0; last < segments.Count; last++)
                {
                    var buffer = UpTo(segments, last);
                    var complete = expected != -1 && expected + EndOfMessage.Length <= buffer.Length;

                    var found = buffer.TryFind(Encoding.ASCII.GetBytes(EndOfMessage), ref head, out var tail);

                    Assert.True(found == complete, $"{Describe(segments)}: after {last + 1} segment(s) the sequence was {(found ? "found" : "not found")}");

                    if (found)
                    {
                        Assert.Equal(expected, buffer.Slice(buffer.Start, head).Length);
                        Assert.Equal(expected + EndOfMessage.Length, buffer.Slice(buffer.Start, tail).Length);
                        break;
                    }
                }
            }
        }

        [Fact]
        public void TryFind_ContinuesAtTheGivenPosition()
        {
            var buffer = new ReadOnlySequence<byte>(Encoding.ASCII.GetBytes("a\r\n..b\r\n..c"));
            var stuffing = Encoding.ASCII.GetBytes("\r\n..");

            var head = buffer.Start;
            Assert.True(buffer.TryFind(stuffing, ref head, out var tail));
            Assert.Equal(1, buffer.Slice(buffer.Start, head).Length);

            head = tail;
            Assert.True(buffer.TryFind(stuffing, ref head, out tail));
            Assert.Equal(6, buffer.Slice(buffer.Start, head).Length);

            head = tail;
            Assert.False(buffer.TryFind(stuffing, ref head, out _));
        }

        [Fact]
        public void TryFind_InAnEmptyBuffer_FindsNothing()
        {
            var buffer = ReadOnlySequence<byte>.Empty;
            var head = buffer.Start;

            Assert.False(buffer.TryFind(Encoding.ASCII.GetBytes(EndOfMessage), ref head, out _));

            head = default;
            Assert.False(default(ReadOnlySequence<byte>).TryFind(Encoding.ASCII.GetBytes(EndOfMessage), ref head, out _));
        }
    }
}
