namespace Nager.SmtpServerCore.ComponentModel
{
    /// <summary>
    /// What the session manager reports about its sessions. It does not know who listens, the server passes the reports on as its events.
    /// </summary>
    internal interface ISmtpSessionEvents
    {
        /// <summary>
        /// A session has been created.
        /// </summary>
        /// <param name="args">The event data.</param>
        void SessionCreated(SessionEventArgs args);

        /// <summary>
        /// A session has completed.
        /// </summary>
        /// <param name="args">The event data.</param>
        void SessionCompleted(SessionEventArgs args);

        /// <summary>
        /// A session has failed.
        /// </summary>
        /// <param name="args">The event data.</param>
        void SessionFaulted(SessionFaultedEventArgs args);

        /// <summary>
        /// A session has been cancelled.
        /// </summary>
        /// <param name="args">The event data.</param>
        void SessionCancelled(SessionEventArgs args);
    }
}
