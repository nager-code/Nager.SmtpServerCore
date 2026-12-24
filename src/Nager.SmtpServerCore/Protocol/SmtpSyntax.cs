using System;

namespace Nager.SmtpServerCore.Protocol
{
    /// <summary>
    /// The rules that every command shares: characters, whitespace and words. The rules for an address are in <see cref="SmtpAddressSyntax"/>,
    /// the rules for the parameters of an extension in <see cref="SmtpParameterSyntax"/>.
    /// A rule reads the line from a position. When the text at the position follows the rule, the position is moved behind this text,
    /// otherwise the rule returns false and the position stays where it is.
    /// </summary>
    internal static class SmtpSyntax
    {
        /// <summary>
        /// Returns a value indicating whether the byte is a letter.
        /// The bytes of a character outside of ASCII are letters as well, an internationalized address is not limited to ASCII (RFC 6531).
        /// </summary>
        /// <param name="value">The byte to test.</param>
        /// <returns>true if the byte is a letter, false if not.</returns>
        internal static bool IsLetter(byte value)
        {
            return (uint)((value | 0x20) - 'a') <= 'z' - 'a' || value >= 0x80;
        }

        /// <summary>
        /// Returns a value indicating whether the byte is a digit.
        /// </summary>
        /// <param name="value">The byte to test.</param>
        /// <returns>true if the byte is a digit, false if not.</returns>
        internal static bool IsDigit(byte value)
        {
            return (uint)(value - '0') <= 9;
        }

        /// <summary>
        /// Returns a value indicating whether the byte separates the parts of a command.
        /// </summary>
        /// <param name="value">The byte to test.</param>
        /// <returns>true if the byte is a space or a tab, false if not.</returns>
        internal static bool IsWhiteSpace(byte value)
        {
            return value == ' ' || value == '\t';
        }

        /// <summary>
        /// Moves the position behind the whitespace.
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        internal static void SkipWhiteSpace(ReadOnlySpan<byte> line, ref int position)
        {
            while (position < line.Length && IsWhiteSpace(line[position]))
            {
                position++;
            }
        }

        /// <summary>
        /// Reads the text up to the next whitespace, or up to the end of the line.
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <returns>The text that has been read, it is empty when the position is at whitespace or at the end of the line.</returns>
        internal static ReadOnlySpan<byte> ReadToWhiteSpace(ReadOnlySpan<byte> line, ref int position)
        {
            var start = position;

            while (position < line.Length && IsWhiteSpace(line[position]) == false)
            {
                position++;
            }

            return line.Slice(start, position - start);
        }

        /// <summary>
        /// Returns a value indicating whether nothing but whitespace follows.
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <returns>true if the line ends at the position, false if not.</returns>
        internal static bool IsEnd(ReadOnlySpan<byte> line, int position)
        {
            SkipWhiteSpace(line, ref position);

            return position == line.Length;
        }

        /// <summary>
        /// Removes the whitespace at the start and at the end of the text.
        /// </summary>
        /// <param name="text">The text to trim.</param>
        /// <returns>The text without the whitespace around it.</returns>
        internal static ReadOnlySpan<byte> Trim(ReadOnlySpan<byte> text)
        {
            var start = 0;
            var end = text.Length;

            while (start < end && IsWhiteSpace(text[start]))
            {
                start++;
            }

            while (end > start && IsWhiteSpace(text[end - 1]))
            {
                end--;
            }

            return text.Slice(start, end - start);
        }

        /// <summary>
        /// Returns a value indicating whether the text is the word, the case of the letters is not significant.
        /// </summary>
        /// <param name="text">The text to compare.</param>
        /// <param name="word">The word, it consists of letters only.</param>
        /// <returns>true if the text is the word, false if not.</returns>
        internal static bool IsWord(ReadOnlySpan<byte> text, ReadOnlySpan<byte> word)
        {
            var position = 0;

            return text.Length == word.Length && TryReadWord(text, ref position, word);
        }

        /// <summary>
        /// Reads a word, the case of the letters is not significant.
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <param name="word">The word, it consists of letters only.</param>
        /// <returns>true if the word has been read, false if not.</returns>
        internal static bool TryReadWord(ReadOnlySpan<byte> line, ref int position, ReadOnlySpan<byte> word)
        {
            if (line.Length - position < word.Length)
            {
                return false;
            }

            for (var i = 0; i < word.Length; i++)
            {
                // the two cases of a letter differ in a single bit, no other byte becomes a letter when this bit is set
                if ((line[position + i] | 0x20) != (word[i] | 0x20))
                {
                    return false;
                }
            }

            position += word.Length;

            return true;
        }

        /// <summary>
        /// Reads a text that is encoded with base64, with up to two equal signs at its end.
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <returns>true if a base64 text has been read, false if not.</returns>
        internal static bool TryReadBase64(ReadOnlySpan<byte> line, ref int position)
        {
            var current = position;

            while (current < line.Length && (IsLetterOrDigit(line[current]) || line[current] == '/' || line[current] == '+'))
            {
                current++;
            }

            if (current == position)
            {
                return false;
            }

            for (var padding = 0; padding < 2 && current < line.Length && line[current] == '='; padding++)
            {
                current++;
            }

            position = current;

            return true;
        }

        internal static bool IsLetterOrDigit(byte value)
        {
            return IsLetter(value) || IsDigit(value);
        }
    }
}
