using System.Text;

namespace Nager.SmtpServerCore.Mail
{
    /// <summary>
    /// Converts the local-part of an address (the part in front of the @) between its value and the way it is written in an address.
    /// </summary>
    internal static class LocalPart
    {
        /// <summary>
        /// Returns the value of a local-part: the quotes and the backslashes of a quoted string are removed.
        /// </summary>
        /// <param name="localPart">The local-part as it is written in an address, e.g. "John Doe" (with the quotes).</param>
        /// <returns>The value of the local-part, e.g. John Doe.</returns>
        internal static string Unquote(string localPart)
        {
            if (IsQuoted(localPart) == false)
            {
                return localPart;
            }

            var value = new StringBuilder(localPart.Length - 2);

            for (var i = 1; i < localPart.Length - 1; i++)
            {
                // a backslash only quotes the character that follows it, it has no meaning of its own
                if (localPart[i] == '\\' && i < localPart.Length - 2)
                {
                    i++;
                }

                value.Append(localPart[i]);
            }

            return value.ToString();
        }

        /// <summary>
        /// Returns the local-part as it has to be written in an address: it is quoted when it contains characters
        /// that would otherwise change the meaning of the address, e.g. an @ or a space.
        /// </summary>
        /// <param name="value">The value of the local-part.</param>
        /// <returns>The local-part to use in an address.</returns>
        internal static string Quote(string value)
        {
            if (string.IsNullOrEmpty(value))
            {
                // without the quotes there would be nothing in front of the @
                return "\"\"";
            }

            if (IsDotString(value))
            {
                return value;
            }

            var localPart = new StringBuilder(value.Length + 2);
            localPart.Append('"');

            foreach (var ch in value)
            {
                if (ch == '"' || ch == '\\')
                {
                    localPart.Append('\\');
                }

                localPart.Append(ch);
            }

            localPart.Append('"');

            return localPart.ToString();
        }

        /// <summary>
        /// Returns a value indicating whether the local-part is written as a quoted string.
        /// </summary>
        /// <param name="localPart">The local-part as it is written in an address.</param>
        /// <returns>true if the local-part is enclosed in quotes, false if not.</returns>
        internal static bool IsQuoted(string localPart)
        {
            return localPart.Length >= 2 && localPart[0] == '"' && localPart[localPart.Length - 1] == '"';
        }

        /// <summary>
        /// Returns a value indicating whether the value can be written without quotes (RFC 5321 Dot-string).
        /// </summary>
        static bool IsDotString(string value)
        {
            // a dot must be surrounded by other characters
            var previous = '.';

            foreach (var ch in value)
            {
                if (ch == '.' ? previous == '.' : IsAtomText(ch) == false)
                {
                    return false;
                }

                previous = ch;
            }

            return previous != '.';
        }

        static bool IsAtomText(char ch)
        {
            // all characters outside of ASCII are allowed in an internationalized address (RFC 6531)
            return ch > 127
                || (ch >= 'a' && ch <= 'z')
                || (ch >= 'A' && ch <= 'Z')
                || (ch >= '0' && ch <= '9')
                || "!#$%&'*+-/=?^_`{|}~".IndexOf(ch) >= 0;
        }
    }
}
