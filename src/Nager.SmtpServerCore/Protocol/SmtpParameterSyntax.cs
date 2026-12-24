using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Nager.SmtpServerCore.Protocol
{
    /// <summary>
    /// The rules for the parameters that an extension adds to MAIL and RCPT (RFC 5321 section 4.1.2).
    /// A rule reads the line from a position. When the text at the position follows the rule, the position is moved behind this text,
    /// otherwise the rule returns false and the position stays where it is.
    /// </summary>
    internal static class SmtpParameterSyntax
    {
        /// <summary>
        /// Reads the parameters to the end of the line: esmtp-param *(SP esmtp-param)
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <param name="parameters">The parameters that have been read, the value of a parameter without a value is null.</param>
        /// <returns>true if nothing but valid parameters follow, false if not.</returns>
        internal static bool TryReadParameters(ReadOnlySpan<byte> line, ref int position, [NotNullWhen(true)] out IReadOnlyDictionary<string, string?>? parameters)
        {
            parameters = null;

            var dictionary = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            var current = position;

            SmtpSyntax.SkipWhiteSpace(line, ref current);

            while (current < line.Length)
            {
                var start = current;

                if (TryReadKeyword(line, ref current) == false)
                {
                    return false;
                }

                var keyword = Encoding.ASCII.GetString(line.Slice(start, current - start));
                string? value = null;

                if (current < line.Length && SmtpSyntax.IsWhiteSpace(line[current]) == false)
                {
                    if (line[current] != '=')
                    {
                        return false;
                    }

                    start = current + 1;

                    if (TryReadParameterValue(line, ref start, out value) == false)
                    {
                        return false;
                    }

                    current = start;
                }

                // a parameter can only be given once
                if (dictionary.TryAdd(keyword, value) == false)
                {
                    return false;
                }

                SmtpSyntax.SkipWhiteSpace(line, ref current);
            }

            parameters = dictionary;
            position = current;

            return true;
        }

        /// <summary>
        /// Reads the name of a parameter: a letter or a digit that can be followed by letters, digits and hyphens.
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <returns>true if a name has been read, false if not.</returns>
        static bool TryReadKeyword(ReadOnlySpan<byte> line, ref int position)
        {
            // the rule is the same
            return SmtpAddressSyntax.TryReadSubdomain(line, ref position);
        }

        /// <summary>
        /// Reads the value of a parameter: every character but whitespace, control characters and the equal sign.
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <param name="value">The value that has been read.</param>
        /// <returns>true if a value has been read, false if not.</returns>
        static bool TryReadParameterValue(ReadOnlySpan<byte> line, ref int position, [NotNullWhen(true)] out string? value)
        {
            var current = position;

            // the characters outside of ASCII are allowed in the value of an internationalized message (RFC 6531 section 3.3)
            while (current < line.Length && line[current] > 32 && line[current] != '=')
            {
                current++;
            }

            if (current == position)
            {
                value = null;

                return false;
            }

            value = Encoding.UTF8.GetString(line.Slice(position, current - position));
            position = current;

            return true;
        }
    }
}
