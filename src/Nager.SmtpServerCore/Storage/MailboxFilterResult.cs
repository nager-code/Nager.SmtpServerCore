using Nager.SmtpServerCore.Protocol;
using System;

namespace Nager.SmtpServerCore.Storage
{
    /// <summary>
    /// What a mailbox filter decided about a sender or a recipient: it is accepted, or it is rejected with a reply for the client.
    /// </summary>
    public sealed class MailboxFilterResult
    {
        MailboxFilterResult(SmtpResponse? response)
        {
            Response = response;
        }

        /// <summary>
        /// The mailbox is accepted.
        /// </summary>
        public static MailboxFilterResult Accepted { get; } = new MailboxFilterResult(null);

        /// <summary>
        /// The mailbox is rejected with <c>550 mailbox unavailable</c>.
        /// </summary>
        public static MailboxFilterResult Rejected { get; } = new MailboxFilterResult(SmtpResponse.MailboxUnavailable);

        /// <summary>
        /// Gets a value indicating whether the mailbox is accepted.
        /// </summary>
        public bool IsAccepted => Response == null;

        /// <summary>
        /// Gets the reply for the client when the mailbox is rejected, null when it is accepted.
        /// </summary>
        public SmtpResponse? Response { get; }

        /// <summary>
        /// The mailbox is rejected with the given reply, e.g. <c>450</c> when the client should try again later (greylisting)
        /// or <c>552</c> when the mailbox is full.
        /// </summary>
        /// <param name="response">The reply for the client, its code has to be a failure (4xx or 5xx).</param>
        /// <returns>The result that rejects the mailbox.</returns>
        /// <exception cref="ArgumentException">The reply is not a failure, the client would take the mailbox as accepted.</exception>
        public static MailboxFilterResult Reject(SmtpResponse response)
        {
            ArgumentNullException.ThrowIfNull(response);

            if ((int)response.ReplyCode is < 400 or > 599)
            {
                throw new ArgumentException($"A mailbox cannot be rejected with the reply code {(int)response.ReplyCode}, the client would take it as accepted.", nameof(response));
            }

            return new MailboxFilterResult(response);
        }

        /// <summary>
        /// Converts the answer of a filter that only says yes or no: true is <see cref="Accepted"/>, false is <see cref="Rejected"/>.
        /// </summary>
        /// <param name="accepted">true if the mailbox is accepted, false if not.</param>
        /// <returns>The result for the answer.</returns>
        public static MailboxFilterResult FromBoolean(bool accepted) => accepted ? Accepted : Rejected;

        /// <summary>
        /// Lets a filter return true or false: true is <see cref="Accepted"/>, false is <see cref="Rejected"/>.
        /// </summary>
        /// <param name="accepted">true if the mailbox is accepted, false if not.</param>
        public static implicit operator MailboxFilterResult(bool accepted) => FromBoolean(accepted);
    }
}
