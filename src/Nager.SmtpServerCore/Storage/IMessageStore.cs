using Nager.SmtpServerCore.Protocol;
using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Storage
{
    /// <summary>
    /// Message Store Interface
    /// </summary>
    /// <remarks>
    /// The store reads the message while the client sends it, the server does not keep a message in memory. A store that wants the
    /// complete message in memory derives from <see cref="MessageStore"/>.
    /// </remarks>
    public interface IMessageStore
    {
        /// <summary>
        /// Save the given message to the underlying storage system.
        /// </summary>
        /// <param name="context">The session level context.</param>
        /// <param name="transaction">The SMTP message transaction to store.</param>
        /// <param name="message">The content of the message as the client sends it, without the line break that precedes the terminating dot.
        /// The stream ends when the client has ended the message. Reading fails when the message is not accepted (it is larger than
        /// allowed, or a line of it does not end with CRLF), when the connection ends before the message does and when the client
        /// sends nothing for as long as the server waits for a command: let that exception pass and store nothing. A read that waits
        /// for the client ends with an <see cref="OperationCanceledException"/> when the session is cancelled, whatever token it has
        /// been given. The stream can only be read during the call and by one reader at a time, asynchronously if possible: a read
        /// that is still waiting when the call returns is ended. The stream belongs to the server, the store does not have to
        /// release it. A store that does may do so whenever it gets to it, also after the call has returned.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The response code to return that indicates the result of the message being saved.</returns>
        /// <remarks>
        /// The client gets the response when it has sent the complete message. A store that answers before it has read the message to
        /// its end answers for a message that it has not seen completely: the server reads the rest, and if that is not accepted the
        /// client is told so instead.
        /// </remarks>
        Task<SmtpResponse> SaveAsync(ISessionContext context, IMessageTransaction transaction, Stream message, CancellationToken cancellationToken);
    }
}
