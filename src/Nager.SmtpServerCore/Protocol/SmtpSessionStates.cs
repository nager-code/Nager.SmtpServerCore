using System;

namespace Nager.SmtpServerCore.Protocol
{
    /// <summary>
    /// The states of a session. A command is accepted in one or in several of them.
    /// </summary>
    [Flags]
    public enum SmtpSessionStates
    {
        /// <summary>
        /// No state.
        /// </summary>
        None = 0,

        /// <summary>
        /// The client has connected and has not introduced itself with HELO or EHLO yet.
        /// </summary>
        Initialized = 1,

        /// <summary>
        /// The client has introduced itself, the server waits for the MAIL command that starts a transaction.
        /// </summary>
        WaitingForMail = 2,

        /// <summary>
        /// The sender of a message has been accepted, the server waits for the recipients.
        /// </summary>
        WithinTransaction = 4,

        /// <summary>
        /// At least one recipient has been accepted, the content of the message can follow.
        /// </summary>
        CanAcceptData = 8,

        /// <summary>
        /// Every state of a session.
        /// </summary>
        Any = Initialized | WaitingForMail | WithinTransaction | CanAcceptData,
    }
}
