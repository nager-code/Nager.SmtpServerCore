using System;

namespace Nager.SmtpServerCore.Text
{
    /// <summary>
    /// Text of a client or of the application that has to stay on the line that it is written to. A line break in a reply would
    /// be the start of a second reply, a line break in a log entry the start of a second entry.
    /// </summary>
    internal static class SingleLine
    {
        /// <summary>
        /// Returns the text with a space in place of every control character, for a reply to the client.
        /// </summary>
        /// <param name="text">The text.</param>
        /// <returns>The text on one line.</returns>
        internal static string WithoutControlCharacters(string? text)
        {
            if (text == null)
            {
                return string.Empty;
            }

            var index = IndexOfControlCharacter(text);

            return index < 0
                ? text
                : string.Create(text.Length, (text, index), static (span, state) =>
                {
                    state.text.CopyTo(span);

                    for (var i = state.index; i < span.Length; i++)
                    {
                        if (IsControlCharacter(span[i]))
                        {
                            span[i] = ' ';
                        }
                    }
                });
        }

        /// <summary>
        /// Returns the text with every control character written as its code (<c>\u000D</c>), for a log entry: what a client
        /// sent stays readable, and it stays on its line.
        /// </summary>
        /// <param name="text">The text.</param>
        /// <returns>The text on one line.</returns>
        internal static string? Escape(string? text)
        {
            if (text == null)
            {
                return null;
            }

            var index = IndexOfControlCharacter(text);

            if (index < 0)
            {
                return text;
            }

            var builder = new System.Text.StringBuilder(text.Length + 16);
            builder.Append(text, 0, index);

            for (var i = index; i < text.Length; i++)
            {
                if (IsControlCharacter(text[i]))
                {
                    builder.Append("\\u").Append(((int)text[i]).ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
                }
                else
                {
                    builder.Append(text[i]);
                }
            }

            return builder.ToString();
        }

        /// <summary>
        /// Returns a value indicating whether the text contains a control character.
        /// </summary>
        /// <param name="text">The text.</param>
        /// <returns>true if the text contains a control character, false if not.</returns>
        internal static bool ContainsControlCharacter(ReadOnlySpan<char> text)
        {
            return IndexOfControlCharacter(text) >= 0;
        }

        static int IndexOfControlCharacter(ReadOnlySpan<char> text)
        {
            for (var i = 0; i < text.Length; i++)
            {
                if (IsControlCharacter(text[i]))
                {
                    return i;
                }
            }

            return -1;
        }

        static bool IsControlCharacter(char character)
        {
            // the line and the paragraph separator are no control characters for .NET, but a line break for whoever displays a log
            return char.IsControl(character) || character is '\u2028' or '\u2029';
        }
    }
}
