using Nager.SmtpServerCore.Mail;
using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Nager.SmtpServerCore.Protocol
{
    /// <summary>
    /// The rules for the parts of a command (RFC 5321 section 4.1.2 and 4.1.3).
    /// A rule reads the line from a position. When the text at the position follows the rule, the position is moved behind this text,
    /// otherwise the rule returns false and the position stays where it is.
    /// </summary>
    internal static class SmtpSyntax
    {
        /// <summary>
        /// The longest part of an address the server accepts.
        /// </summary>
        const int MaxAddressPartLength = short.MaxValue;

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
        /// Reads a domain: sub-domain *("." sub-domain)
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <returns>true if a domain has been read, false if not.</returns>
        internal static bool TryReadDomain(ReadOnlySpan<byte> line, ref int position)
        {
            var current = position;

            if (TryReadSubdomain(line, ref current) == false)
            {
                return false;
            }

            while (current < line.Length && line[current] == '.')
            {
                current++;

                if (TryReadSubdomain(line, ref current) == false)
                {
                    return false;
                }
            }

            position = current;

            return true;
        }

        /// <summary>
        /// Reads a part of a domain: a letter or a digit that can be followed by letters, digits and hyphens.
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <returns>true if a part of a domain has been read, false if not.</returns>
        internal static bool TryReadSubdomain(ReadOnlySpan<byte> line, ref int position)
        {
            if (position >= line.Length || IsLetterOrDigit(line[position]) == false)
            {
                return false;
            }

            position++;

            while (position < line.Length && (IsLetterOrDigit(line[position]) || line[position] == '-'))
            {
                position++;
            }

            return true;
        }

        /// <summary>
        /// Reads an address in brackets: "[" ( IPv4-address-literal / IPv6-address-literal ) "]"
        /// Whitespace between the brackets and the address is tolerated.
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <returns>true if an address literal has been read, false if not.</returns>
        internal static bool TryReadAddressLiteral(ReadOnlySpan<byte> line, ref int position)
        {
            var current = position;

            if (current >= line.Length || line[current] != '[')
            {
                return false;
            }

            current++;

            SkipWhiteSpace(line, ref current);

            if (TryReadIPv4Address(line, ref current) == false && TryReadIPv6AddressLiteral(line, ref current) == false)
            {
                return false;
            }

            SkipWhiteSpace(line, ref current);

            if (current >= line.Length || line[current] != ']')
            {
                return false;
            }

            position = current + 1;

            return true;
        }

        /// <summary>
        /// Reads an IPv4 address: Snum 3("." Snum)
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <returns>true if an IPv4 address has been read, false if not.</returns>
        internal static bool TryReadIPv4Address(ReadOnlySpan<byte> line, ref int position)
        {
            var current = position;

            for (var i = 0; i < 4; i++)
            {
                if (i > 0)
                {
                    if (current >= line.Length || line[current] != '.')
                    {
                        return false;
                    }

                    current++;
                }

                if (TryReadSnum(line, ref current) == false)
                {
                    return false;
                }
            }

            position = current;

            return true;
        }

        /// <summary>
        /// Reads a number from 0 to 255.
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <returns>true if the number has been read, false if not.</returns>
        static bool TryReadSnum(ReadOnlySpan<byte> line, ref int position)
        {
            var current = position;
            var value = 0;

            while (current < line.Length && IsDigit(line[current]))
            {
                value = (value * 10) + (line[current] - '0');

                if (value > 255)
                {
                    return false;
                }

                current++;
            }

            if (current == position)
            {
                return false;
            }

            position = current;

            return true;
        }

        /// <summary>
        /// Reads an IPv6 address with its tag: "IPv6:" IPv6-addr
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <returns>true if an IPv6 address literal has been read, false if not.</returns>
        internal static bool TryReadIPv6AddressLiteral(ReadOnlySpan<byte> line, ref int position)
        {
            var current = position;

            if (TryReadWord(line, ref current, "IPv"u8) == false || line.Length - current < 2 || line[current] != '6' || line[current + 1] != ':')
            {
                return false;
            }

            current += 2;

            if (TryReadIPv6Address(line, ref current) == false)
            {
                return false;
            }

            position = current;

            return true;
        }

        /// <summary>
        /// Reads an IPv6 address by the rules of RFC 3986 section 3.2.2, the first rule that fits is used.
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <returns>true if an IPv6 address has been read, false if not.</returns>
        internal static bool TryReadIPv6Address(ReadOnlySpan<byte> line, ref int position)
        {
            // 6( h16 ":" ) ls32
            var current = position;

            if (TryReadGroups(line, ref current, 6) && TryReadLeastSignificant32(line, ref current))
            {
                position = current;

                return true;
            }

            // [ *n( h16 ":" ) h16 ] "::" (5 - n)( h16 ":" ) ls32
            for (var leading = 0; leading <= 5; leading++)
            {
                current = position;

                if (TryReadCompression(line, ref current, leading) && TryReadGroups(line, ref current, 5 - leading) && TryReadLeastSignificant32(line, ref current))
                {
                    position = current;

                    return true;
                }
            }

            // [ *5( h16 ":" ) h16 ] "::" h16
            current = position;

            if (TryReadCompression(line, ref current, 6) && TryReadHex16(line, ref current))
            {
                position = current;

                return true;
            }

            // [ *6( h16 ":" ) h16 ] "::"
            return TryReadCompression(line, ref position, 7);
        }

        /// <summary>
        /// Reads the groups in front of the compressed zeros and the "::" that stands for the zeros: [ *( h16 ":" ) h16 ] "::"
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <param name="maximum">The maximum number of groups in front of the "::".</param>
        /// <returns>true if the "::" has been read, false if not.</returns>
        static bool TryReadCompression(ReadOnlySpan<byte> line, ref int position, int maximum)
        {
            var current = position;

            for (var i = 0; i < maximum && IsCompression(line, current) == false; i++)
            {
                if (i > 0)
                {
                    if (current >= line.Length || line[current] != ':')
                    {
                        return false;
                    }

                    current++;
                }

                if (TryReadHex16(line, ref current) == false)
                {
                    return false;
                }
            }

            if (IsCompression(line, current) == false)
            {
                return false;
            }

            position = current + 2;

            return true;

            static bool IsCompression(ReadOnlySpan<byte> line, int position)
            {
                return line.Length - position >= 2 && line[position] == ':' && line[position + 1] == ':';
            }
        }

        /// <summary>
        /// Reads groups that are followed by a colon: count( h16 ":" )
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <param name="count">The number of groups.</param>
        /// <returns>true if the groups have been read, false if not.</returns>
        static bool TryReadGroups(ReadOnlySpan<byte> line, ref int position, int count)
        {
            var current = position;

            for (var i = 0; i < count; i++)
            {
                if (TryReadHex16(line, ref current) == false || current >= line.Length || line[current] != ':')
                {
                    return false;
                }

                current++;
            }

            position = current;

            return true;
        }

        /// <summary>
        /// Reads the last 32 bits of an IPv6 address: ( h16 ":" h16 ) / IPv4address
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <returns>true if the 32 bits have been read, false if not.</returns>
        static bool TryReadLeastSignificant32(ReadOnlySpan<byte> line, ref int position)
        {
            if (TryReadIPv4Address(line, ref position))
            {
                return true;
            }

            var current = position;

            if (TryReadGroups(line, ref current, 1) == false || TryReadHex16(line, ref current) == false)
            {
                return false;
            }

            position = current;

            return true;
        }

        /// <summary>
        /// Reads a group of an IPv6 address: one to four hexadecimal digits.
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <returns>true if a group has been read, false if not.</returns>
        internal static bool TryReadHex16(ReadOnlySpan<byte> line, ref int position)
        {
            var current = position;

            while (current < line.Length && IsHexDigit(line[current]))
            {
                current++;
            }

            var length = current - position;

            // a letter or a digit that follows is part of the group and makes it invalid
            if (length == 0 || length > 4 || (current < line.Length && IsLetterOrDigit(line[current])))
            {
                return false;
            }

            position = current;

            return true;

            static bool IsHexDigit(byte value)
            {
                return IsDigit(value) || (uint)((value | 0x20) - 'a') <= 'f' - 'a';
            }
        }

        /// <summary>
        /// Reads the part of an address in front of the @: Dot-string / Quoted-string
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <returns>true if a local-part has been read, false if not.</returns>
        internal static bool TryReadLocalPart(ReadOnlySpan<byte> line, ref int position)
        {
            return TryReadDotString(line, ref position) || TryReadQuotedString(line, ref position);
        }

        /// <summary>
        /// Reads atoms that are separated by a dot: Atom *("." Atom)
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <returns>true if a dot-string has been read, false if not.</returns>
        internal static bool TryReadDotString(ReadOnlySpan<byte> line, ref int position)
        {
            var current = position;

            if (TryReadAtom(line, ref current) == false)
            {
                return false;
            }

            while (current < line.Length && line[current] == '.')
            {
                current++;

                if (TryReadAtom(line, ref current) == false)
                {
                    return false;
                }
            }

            position = current;

            return true;
        }

        /// <summary>
        /// Reads an atom: the characters that have no special meaning in an address.
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <returns>true if an atom has been read, false if not.</returns>
        internal static bool TryReadAtom(ReadOnlySpan<byte> line, ref int position)
        {
            var current = position;

            while (current < line.Length && IsAtomText(line[current]))
            {
                current++;
            }

            if (current == position)
            {
                return false;
            }

            position = current;

            return true;

            static bool IsAtomText(byte value)
            {
                return IsLetterOrDigit(value) || "!#$%&'*+-/=?^_`{|}~"u8.IndexOf(value) >= 0;
            }
        }

        /// <summary>
        /// Reads a text in quotes: DQUOTE *QcontentSMTP DQUOTE
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <returns>true if a quoted string has been read, false if not.</returns>
        internal static bool TryReadQuotedString(ReadOnlySpan<byte> line, ref int position)
        {
            var current = position;

            if (current >= line.Length || line[current] != '"')
            {
                return false;
            }

            current++;

            while (current < line.Length && line[current] != '"')
            {
                if (line[current] == '\\')
                {
                    // a backslash quotes the printable character that follows it
                    current++;

                    if (current >= line.Length || line[current] < 32 || line[current] > 126)
                    {
                        return false;
                    }
                }
                else if (line[current] < 32 || line[current] == 127)
                {
                    return false;
                }

                current++;
            }

            if (current >= line.Length)
            {
                return false;
            }

            position = current + 1;

            return true;
        }

        /// <summary>
        /// Reads a mailbox: Local-part "@" ( Domain / address-literal )
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <param name="mailbox">The mailbox that has been read.</param>
        /// <returns>true if a mailbox has been read, false if not.</returns>
        internal static bool TryReadMailbox(ReadOnlySpan<byte> line, ref int position, [NotNullWhen(true)] out IMailbox? mailbox)
        {
            mailbox = null;

            var current = position;

            if (TryReadLocalPart(line, ref current) == false || current >= line.Length || line[current] != '@')
            {
                return false;
            }

            var localPart = line.Slice(position, current - position);

            current++;

            var start = current;

            if (TryReadDomain(line, ref current) == false && TryReadAddressLiteral(line, ref current) == false)
            {
                return false;
            }

            var domainOrAddress = line.Slice(start, current - start);

            if (localPart.Length > MaxAddressPartLength || domainOrAddress.Length > MaxAddressPartLength)
            {
                throw new SmtpResponseException(SmtpResponse.MailboxNameNotAllowed);
            }

            // an internationalized address is not limited to ASCII (SMTPUTF8)
            mailbox = new Mailbox(LocalPart.Unquote(Encoding.UTF8.GetString(localPart)), Encoding.UTF8.GetString(domainOrAddress));
            position = current;

            return true;
        }

        /// <summary>
        /// Reads the route to a mailbox: At-domain *( "," At-domain )
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <returns>true if a list of domains has been read, false if not.</returns>
        internal static bool TryReadAtDomainList(ReadOnlySpan<byte> line, ref int position)
        {
            var current = position;

            if (TryReadAtDomain(line, ref current) == false)
            {
                return false;
            }

            while (current < line.Length && line[current] == ',')
            {
                current++;

                if (TryReadAtDomain(line, ref current) == false)
                {
                    return false;
                }
            }

            position = current;

            return true;
        }

        /// <summary>
        /// Reads a domain of a route: "@" Domain
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <returns>true if the domain has been read, false if not.</returns>
        internal static bool TryReadAtDomain(ReadOnlySpan<byte> line, ref int position)
        {
            var current = position;

            if (current >= line.Length || line[current] != '@')
            {
                return false;
            }

            current++;

            if (TryReadDomain(line, ref current) == false)
            {
                return false;
            }

            position = current;

            return true;
        }

        /// <summary>
        /// Reads a path: "&lt;" [ A-d-l ":" ] Mailbox "&gt;"
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <param name="mailbox">The mailbox of the path.</param>
        /// <returns>true if a path has been read, false if not.</returns>
        internal static bool TryReadPath(ReadOnlySpan<byte> line, ref int position, [NotNullWhen(true)] out IMailbox? mailbox)
        {
            mailbox = null;

            var current = position;

            if (current >= line.Length || line[current] != '<')
            {
                return false;
            }

            current++;

            // the route to the mailbox has to be valid but it is not used (RFC 5321 appendix C)
            if (TryReadAtDomainList(line, ref current))
            {
                if (current >= line.Length || line[current] != ':')
                {
                    return false;
                }

                current++;
            }

            if (TryReadMailbox(line, ref current, out var found) == false || current >= line.Length || line[current] != '>')
            {
                return false;
            }

            mailbox = found;
            position = current + 1;

            return true;
        }

        /// <summary>
        /// Reads the path to the postmaster, the only mailbox that is addressed without a domain: "&lt;Postmaster&gt;" (RFC 5321 section 4.1.1.3)
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <param name="mailbox">The mailbox of the postmaster, its user is written the way the client wrote it and it has no host.</param>
        /// <returns>true if the path has been read, false if not.</returns>
        internal static bool TryReadPostmasterPath(ReadOnlySpan<byte> line, ref int position, [NotNullWhen(true)] out IMailbox? mailbox)
        {
            mailbox = null;

            var current = position;

            if (current >= line.Length || line[current] != '<')
            {
                return false;
            }

            current++;

            var start = current;

            if (TryReadWord(line, ref current, "postmaster"u8) == false || current >= line.Length || line[current] != '>')
            {
                return false;
            }

            mailbox = new Mailbox(Encoding.ASCII.GetString(line.Slice(start, current - start)), string.Empty);
            position = current + 1;

            return true;
        }

        /// <summary>
        /// Reads the path of a sender: Path / "&lt;&gt;"
        /// </summary>
        /// <param name="line">The line to read.</param>
        /// <param name="position">The position to read from.</param>
        /// <param name="mailbox">The mailbox of the path, the empty mailbox for an empty path.</param>
        /// <returns>true if a path has been read, false if not.</returns>
        internal static bool TryReadReversePath(ReadOnlySpan<byte> line, ref int position, [NotNullWhen(true)] out IMailbox? mailbox)
        {
            if (TryReadPath(line, ref position, out mailbox))
            {
                return true;
            }

            var current = position;

            if (current >= line.Length || line[current] != '<')
            {
                return false;
            }

            current++;

            // not valid according to the spec but some senders put whitespace between the brackets
            SkipWhiteSpace(line, ref current);

            if (current >= line.Length || line[current] != '>')
            {
                return false;
            }

            mailbox = Mailbox.Empty;
            position = current + 1;

            return true;
        }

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

            SkipWhiteSpace(line, ref current);

            while (current < line.Length)
            {
                var start = current;

                if (TryReadKeyword(line, ref current) == false)
                {
                    return false;
                }

                var keyword = Encoding.ASCII.GetString(line.Slice(start, current - start));
                string? value = null;

                if (current < line.Length && IsWhiteSpace(line[current]) == false)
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

                SkipWhiteSpace(line, ref current);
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
            return TryReadSubdomain(line, ref position);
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

        static bool IsLetterOrDigit(byte value)
        {
            return IsLetter(value) || IsDigit(value);
        }
    }
}
