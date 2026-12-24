using System;
using System.Buffers;
using System.Runtime.CompilerServices;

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
        /// <param name="head">The position that the sequence was found.</param>
        /// <param name="tail">The position that the sequence ended.</param>
        /// <returns>Returns true if the sequence could be found, false if not.</returns>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool TryFind(this ReadOnlySequence<byte> source, ReadOnlySpan<byte> sequence, ref SequencePosition head, out SequencePosition tail)
        {
            tail = default;

            // move to the first span
            var position = head;

            if (TryMoveNext(ref source, ref position, out var span) == false)
            {
                return false;
            }

            var index = span.IndexOf(sequence);

            if (index != -1)
            {
                head = source.GetPosition(index, head);
                tail = source.GetPosition(sequence.Length, head);

                return true;
            }

            if (source.IsSingleSegment)
            {
                // nothing else can be done here
                return false;
            }

            while (true)
            {
                tail = position;

                // move to the next span
                if (TryMoveNext(ref source, ref position, out var next) == false)
                {
                    return false;
                }

                if (TryMatchAcrossBoundary(span, next, sequence, out index))
                {
                    head = source.GetPosition(index, head);
                    tail = source.GetPosition(sequence.Length - (span.Length - index), tail);

                    return true;
                }

                span = next;
                head = tail;

                index = span.IndexOf(sequence);

                if (index != -1)
                {
                    head = source.GetPosition(index, head);
                    tail = source.GetPosition(sequence.Length, head);

                    return true;
                }
            }
        }

        static bool TryMatchAcrossBoundary(ReadOnlySpan<byte> previous, ReadOnlySpan<byte> next, ReadOnlySpan<byte> sequence, out int index)
        {
            // we will only call this if a complete match in the previous span isnt found 
            // so we only need to start matching from one byte short of the full sequence
            var partial = sequence.Slice(0, sequence.Length - 1);

            if (TryMatchEnd(previous, partial, out index))
            {
                partial = sequence.Slice(index);

                if (next.StartsWith(partial))
                {
                    // adjust the index to the position it was found in the previous span
                    index = previous.Length - index;
                    return true;
                }
            }

            return false;
        }

        static bool TryMatchEnd(ReadOnlySpan<byte> span, ReadOnlySpan<byte> sequence, out int index)
        {
            var partial = sequence;

            while (partial.Length > 0)
            {
                if (span.EndsWith(partial))
                {
                    index = partial.Length;
                    return true;
                }

                partial = partial.Slice(0, partial.Length - 1);
            }

            index = default;
            return false;
        }

        static bool TryMoveNext(ref ReadOnlySequence<byte> source, ref SequencePosition position, out ReadOnlySpan<byte> span)
        {
            while (source.TryGet(ref position, out var memory, advance: true))
            {
                if (memory.Length > 0)
                {
                    span = memory.Span;
                    return true;
                }
            }

            span = default;
            return false;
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
