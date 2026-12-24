using System;
using System.Buffers;

namespace Nager.SmtpServerCore.IO
{
    /// <summary>
    /// Buffers Extension
    /// </summary>
    public static class BuffersExtension
    {
        /// <summary>
        /// Try to find the first occurrence of a sequence in the given buffer.
        /// </summary>
        /// <param name="source">The source to find the sequence in.</param>
        /// <param name="sequence">The sequence to find in the source.</param>
        /// <param name="head">The position to start at. It is set to the position that the sequence was found at, or when the sequence
        /// could not be found, to the position to continue at when more data has been added to the source.</param>
        /// <param name="tail">The position that the sequence ended.</param>
        /// <returns>Returns true if the sequence could be found, false if not.</returns>
        public static bool TryFind(this ReadOnlySequence<byte> source, ReadOnlySpan<byte> sequence, ref SequencePosition head, out SequencePosition tail)
        {
            tail = default;

            var position = head;
            var segment = position;

            while (source.TryGet(ref position, out var memory, advance: true))
            {
                var span = memory.Span;

                // the sequence is completely within this segment
                var index = span.IndexOf(sequence);

                if (index == -1)
                {
                    // the sequence begins at the end of this segment and continues in the segments that follow
                    index = IndexOfAcrossSegments(in source, segment, span, sequence);
                }

                if (index != -1)
                {
                    head = source.GetPosition(index, segment);
                    tail = source.GetPosition(sequence.Length, head);

                    return true;
                }

                segment = position;
            }

            if (head.GetObject() != null)
            {
                // The end of the source can be the beginning of the sequence, the remainder of it has not been received yet. The search
                // has to continue in front of these bytes, wherever the boundaries of the segments are and however many bytes arrive next.
                var remaining = source.Slice(head);
                var incomplete = Math.Min(remaining.Length, Math.Max(sequence.Length - 1, 0));

                head = remaining.GetPosition(remaining.Length - incomplete);
            }

            return false;
        }

        static int IndexOfAcrossSegments(in ReadOnlySequence<byte> source, SequencePosition segment, ReadOnlySpan<byte> span, ReadOnlySpan<byte> sequence)
        {
            for (var index = Math.Max(span.Length - sequence.Length + 1, 0); index < span.Length; index++)
            {
                if (sequence.StartsWith(span.Slice(index)) && StartsWith(source.Slice(source.GetPosition(index, segment)), sequence))
                {
                    return index;
                }
            }

            return -1;
        }

        static bool StartsWith(ReadOnlySequence<byte> source, ReadOnlySpan<byte> value)
        {
            if (source.Length < value.Length)
            {
                return false;
            }

            foreach (var memory in source)
            {
                var span = memory.Span;

                if (span.Length >= value.Length)
                {
                    return span.StartsWith(value);
                }

                if (value.StartsWith(span) == false)
                {
                    return false;
                }

                value = value.Slice(span.Length);
            }

            return value.IsEmpty;
        }

        /// <summary>
        /// Returns a value indicating whether the buffer contains a CR that is not followed by a LF, or a LF that is not preceded by a CR.
        /// </summary>
        /// <param name="buffer">The buffer to search.</param>
        /// <returns>true if the buffer contains a bare CR or LF, false if every CR and LF is part of a CRLF.</returns>
        internal static bool ContainsBareNewline(this ReadOnlySequence<byte> buffer)
        {
            // a CRLF can be split between two segments
            var carriageReturn = false;

            foreach (var memory in buffer)
            {
                var span = memory.Span;

                while (span.IsEmpty == false)
                {
                    if (carriageReturn)
                    {
                        if (span[0] != 10)
                        {
                            return true;
                        }

                        carriageReturn = false;
                        span = span.Slice(1);

                        continue;
                    }

                    var index = span.IndexOfAny((byte)13, (byte)10);

                    if (index < 0)
                    {
                        break;
                    }

                    if (span[index] == 10)
                    {
                        return true;
                    }

                    carriageReturn = true;
                    span = span.Slice(index + 1);
                }
            }

            return carriageReturn;
        }

        internal static bool CaseInsensitiveStringEquals(this ReadOnlySequence<byte> buffer, ref Span<char> text)
        {
            if (buffer.Length != text.Length)
            {
                return false;
            }

            if (buffer.IsSingleSegment)
            {
                var span = buffer.First.Span;

                return CaseInsensitiveStringEquals(span, text, 0);
            }

            var i = 0;
            var position = buffer.GetPosition(0);

            while (buffer.TryGet(ref position, out var memory, advance: true))
            {
                var span = memory.Span;

                if (CaseInsensitiveStringEquals(span, text, i) == false)
                {
                    return false;
                }

                i += span.Length;
            }

            return true;
        }

        static bool CaseInsensitiveStringEquals(ReadOnlySpan<byte> span, ReadOnlySpan<char> text, int offset)
        {
            for (var i = 0; i < span.Length; i++)
            {
                var ch = (char)span[i];

                // the commands are ASCII, the comparison must not depend on the culture of the thread (e.g. the Turkish i)
                if (char.ToUpperInvariant(ch) != char.ToUpperInvariant(text[i + offset]))
                {
                    return false;
                }
            }

            return true;
        }

        internal static bool IsHex(this ReadOnlySpan<byte> buffer)
        {
            for (var i = 0; i < buffer.Length; i++)
            {
                if ((buffer[i] < 'a' || buffer[i] > 'f') && (buffer[i] < 'A' || buffer[i] > 'F'))
                {
                    return false;
                }
            }

            return true;
        }
    }
}
