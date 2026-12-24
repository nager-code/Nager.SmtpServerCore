using Nager.SmtpServerCore.Mail;
using System.Collections.Generic;
using System.Collections.ObjectModel;

namespace Nager.SmtpServerCore
{
    /// <summary>
    /// Smtp Message Transaction
    /// </summary>
    internal sealed class SmtpMessageTransaction : IMessageTransaction
    {
        /// <summary>
        /// Reset the current transaction.
        /// </summary>
        public void Reset()
        {
            From = null;
            To = new List<IMailbox>();
            Parameters = new ReadOnlyDictionary<string, string?>(new Dictionary<string, string?>());
        }

        /// <summary>
        /// Gets or sets the mailbox that is sending the message, null as long as no sender has been accepted.
        /// </summary>
        public IMailbox? From { get; set; }

        /// <inheritdoc />
        // a message store is called after the sender has been accepted
        IMailbox IMessageTransaction.From
        {
            get => From!;
            set => From = value;
        }

        /// <inheritdoc />
        public IList<IMailbox> To { get; private set; } = new List<IMailbox>();

        /// <inheritdoc />
        public IReadOnlyDictionary<string, string?> Parameters { get; set; } = new ReadOnlyDictionary<string, string?>(new Dictionary<string, string?>());
    }
}
