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
    }
}

