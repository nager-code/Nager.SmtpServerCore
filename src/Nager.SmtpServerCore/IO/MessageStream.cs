using Nager.SmtpServerCore.Protocol;
using System;
using System.Buffers;
using System.IO;
using System.IO.Pipelines;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.IO
{
    /// <summary>
    /// The content of a message while the client sends it (RFC 5321 section 4.5.2): what follows the DATA command up to the line
    /// that consists of a dot, without the dots that the client added to lines that start with one.
    /// </summary>
    /// <remarks>
    /// The stream ends when the client has ended the message. Reading fails when the message can not be accepted (it is larger than
    /// allowed, or a line does not end with CRLF) and when the connection ends before the message does. Nothing is read beyond the end
    /// of the message, what the client sent after it is its next command.
    /// <para>
    /// A read that waits for the client ends when the session is cancelled, whatever token it has been given, and when the client
    /// sends nothing for as long as the server waits for a command. A read is ended by asking the reader of the connection
    /// (<see cref="PipeReader.CancelPendingRead"/>) and not through its token: one request serves the session, whoever reads, the
    /// timeout and the end of the store, and it leaves the connection as it was.
    /// </para>
    /// </remarks>
    internal sealed class MessageStream : Stream
    {
        internal static readonly SmtpResponse BareNewlineNotAllowed = new SmtpResponse(SmtpReplyCode.TransactionFailed, "a line of the message must end with CRLF, a bare CR or LF is not allowed");

        const byte CR = 13;
        const byte LF = 10;
        const byte Dot = 46;

        /// <summary>
        /// What has been read and may be the start of the end of the message. It is only content when it turns out not to be.
        /// </summary>
        enum Pending
        {
            Nothing = 0,
            CR = 1,
            CRLF = 2,
            CRLFDot = 3,
            CRLFDotCR = 4,
        }

        readonly PipeReader _reader;
        readonly long _maxSize;
        readonly bool _rejectBareNewlines;
        readonly TimeSpan _idleTimeout;
        readonly TimeProvider _timeProvider;
        readonly CancellationToken _sessionToken;

        // one read at a time, and the session has to know when the store has left the connection
        readonly Lock _gate = new Lock();
        bool _reading;
        bool _readingForTheSession;
        TaskCompletionSource? _readEnded;

        // The timer belongs to whoever reads. It is released by the session alone, between two reads: when it has taken the message
        // away from the store and when it has read what was left of it.
        ITimer? _idleTimer;

        // the content starts at the beginning of a line, as if a line break preceded it: a dot and a line break end it right away
        Pending _pending = Pending.CRLF;
        bool _lineBreakIsNotContent = true;

        // content that did not fit into the buffer of the caller, at most the four bytes that were pending
        readonly byte[] _overflow = new byte[4];
        int _overflowStart;
        int _overflowCount;

        volatile bool _closed;

        /// <summary>
        /// Constructor for a message that is read without a session: nothing ends a read but its token.
        /// </summary>
        /// <param name="reader">The reader of the connection, it is positioned at the first byte that follows the DATA command.</param>
        /// <param name="maxMessageSizeOptions">The size that a message is allowed to have.</param>
        /// <param name="rejectBareNewlines">true if a message with a CR or LF that is not part of a CRLF is not accepted.</param>
        internal MessageStream(PipeReader reader, MaxMessageSizeOptions maxMessageSizeOptions, bool rejectBareNewlines)
            : this(reader, maxMessageSizeOptions, rejectBareNewlines, Timeout.InfiniteTimeSpan, TimeProvider.System, CancellationToken.None)
        {
        }

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="reader">The reader of the connection, it is positioned at the first byte that follows the DATA command.</param>
        /// <param name="maxMessageSizeOptions">The size that a message is allowed to have.</param>
        /// <param name="rejectBareNewlines">true if a message with a CR or LF that is not part of a CRLF is not accepted.</param>
        /// <param name="idleTimeout">How long a read waits for the client to send something, <see cref="Timeout.InfiniteTimeSpan"/> for no limit.</param>
        /// <param name="timeProvider">The clock of the timeout.</param>
        /// <param name="sessionToken">The token of the session. It ends every read, also one that has been given no token or another one.</param>
        internal MessageStream(PipeReader reader, MaxMessageSizeOptions maxMessageSizeOptions, bool rejectBareNewlines, TimeSpan idleTimeout, TimeProvider timeProvider, CancellationToken sessionToken)
        {
            _reader = reader;
            _maxSize = maxMessageSizeOptions.Handling == MaxMessageSizeHandling.Strict ? maxMessageSizeOptions.Length : 0;
            _rejectBareNewlines = rejectBareNewlines;
            _idleTimeout = idleTimeout;
            _timeProvider = timeProvider;
            _sessionToken = sessionToken;
        }

        /// <summary>
        /// The number of bytes of the content that have been read. The size of the message once it <see cref="IsCompleted"/>.
        /// </summary>
        internal long Size { get; private set; }

        /// <summary>
        /// true when the end of the message has been read.
        /// </summary>
        internal bool IsCompleted { get; private set; }

        /// <summary>
        /// true when the connection ended before the message did.
        /// </summary>
        internal bool IsConnectionClosed { get; private set; }

        /// <summary>
        /// Why nothing more can be read from the connection: the message is too large or the client stopped sending it (the session
        /// ends), the connection has been closed, or reading from it failed.
        /// </summary>
        internal Exception? Fault { get; private set; }

        /// <summary>
        /// Why the message is not accepted although it can be read to its end: a line of it does not end with CRLF.
        /// </summary>
        internal SmtpResponseException? Rejection { get; private set; }

        /// <inheritdoc />
        public override bool CanRead => _closed == false;

        /// <inheritdoc />
        public override bool CanSeek => false;

        /// <inheritdoc />
        public override bool CanWrite => false;

        /// <inheritdoc />
        public override long Length => throw new NotSupportedException();

        /// <inheritdoc />
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        /// <inheritdoc />
        public override void Flush()
        {
        }

        /// <inheritdoc />
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        /// <inheritdoc />
        public override void SetLength(long value) => throw new NotSupportedException();

        /// <inheritdoc />
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        /// <inheritdoc />
        public override int Read(byte[] buffer, int offset, int count)
        {
            ValidateBufferArguments(buffer, offset, count);

            // The connection is read asynchronously, a store that reads synchronously blocks its thread until the client has sent something.
            // No token can be passed here, the session ends the read all the same.
            return ReadAsync(buffer.AsMemory(offset, count), CancellationToken.None).AsTask().GetAwaiter().GetResult();
        }

        /// <inheritdoc />
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            ValidateBufferArguments(buffer, offset, count);

            return ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        /// <inheritdoc />
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_closed, this);

            // a message that is not accepted has no end that a store could read up to, it is told so again
            var failure = Fault ?? Rejection;

            if (failure != null)
            {
                return ValueTask.FromException<int>(failure);
            }

            if (buffer.IsEmpty || IsCompleted && _overflowCount == 0)
            {
                return new ValueTask<int>(0);
            }

            if (_overflowCount > 0)
            {
                var count = Math.Min(_overflowCount, buffer.Length);

                _overflow.AsSpan(_overflowStart, count).CopyTo(buffer.Span);
                _overflowStart += count;
                _overflowCount -= count;

                return new ValueTask<int>(count);
            }

            return ReadAsync(buffer, false, cancellationToken);
        }

        /// <summary>
        /// Reads what is left of the message without keeping it, so that the next command of the client can be read.
        /// The message is still checked: it must not be too large and, unless one has been found already, must not contain a bare newline.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that ends when the end of the message has been read or nothing more can be read,
        /// <see cref="Fault"/> and <see cref="Rejection"/> say how it went.</returns>
        internal async ValueTask DrainAsync(CancellationToken cancellationToken)
        {
            _overflowCount = 0;

            try
            {
                while (IsCompleted == false && Fault == null)
                {
                    await ReadAsync(Memory<byte>.Empty, true, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (Exception exception) when (ReferenceEquals(exception, Fault))
            {
            }
            finally
            {
                ReleaseIdleTimer();
            }
        }

        /// <summary>
        /// Takes the message away from the store: it cannot read any more, and a read that it left behind is ended.
        /// The session calls this once, when the store has returned.
        /// </summary>
        /// <returns>A task that completes when nobody reads the connection through this stream any more.</returns>
        /// <remarks>
        /// A store can return while a read of it still waits for the client: it gave up with a timeout of its own, or it failed in
        /// another task than the one that reads. The session reads the connection from here on, and two readers of one connection
        /// take each other's bytes and write into buffers that are not theirs any more.
        /// </remarks>
        internal async ValueTask CloseAsync()
        {
            Task? reading = null;

            lock (_gate)
            {
                _closed = true;

                if (_reading)
                {
                    _readEnded ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    reading = _readEnded.Task;
                }
            }

            if (reading != null)
            {
                _reader.CancelPendingRead();

                await reading.ConfigureAwait(false);
            }

            ReleaseIdleTimer();
        }

        /// <inheritdoc />
        /// <remarks>
        /// This is the store that releases the stream, whenever it gets to it: also after it has returned, in a task of its own, while
        /// the session reads what is left of the message. It ends a read of the store. It does not touch a read of the session and
        /// nothing that such a read works with.
        /// </remarks>
        protected override void Dispose(bool disposing)
        {
            bool readOfTheStore;

            lock (_gate)
            {
                // the store has nothing more to read
                _closed = true;
                readOfTheStore = _reading && _readingForTheSession == false;
            }

            if (readOfTheStore)
            {
                // a read that still waits for the client has nobody to return its bytes to
                _reader.CancelPendingRead();
            }

            base.Dispose(disposing);
        }

        /// <summary>
        /// Marks the start of a read of the connection, there is one at a time.
        /// </summary>
        void Enter(bool discard)
        {
            lock (_gate)
            {
                if (discard == false)
                {
                    ObjectDisposedException.ThrowIf(_closed, this);
                }

                if (_reading)
                {
                    throw new InvalidOperationException("The message is being read already, it has one reader at a time.");
                }

                _reading = true;
                _readingForTheSession = discard;
            }
        }

        /// <summary>
        /// Marks the end of a read of the connection and tells whoever waits for it.
        /// </summary>
        void Exit()
        {
            TaskCompletionSource? ended;

            lock (_gate)
            {
                _reading = false;

                ended = _readEnded;
                _readEnded = null;
            }

            ended?.TrySetResult();
        }

        /// <summary>
        /// Says who wanted a read to end that came back as cancelled.
        /// </summary>
        /// <returns>The exception that the read ends with, null if nobody wants this read to end: the request was meant for an earlier
        /// read and came too late for it.</returns>
        Exception? FindWhoEndedTheRead(bool discard, bool waiting, long waitingSince, CancellationToken cancellationToken)
        {
            // a session that ends has the last word
            if (_sessionToken.IsCancellationRequested)
            {
                return new OperationCanceledException(_sessionToken);
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return new OperationCanceledException(cancellationToken);
            }

            if (_closed && discard == false)
            {
                // the store has given the message back while it still read it, see CloseAsync
                return new OperationCanceledException("The message has been closed while it was read.");
            }

            if (waiting && _idleTimeout != Timeout.InfiniteTimeSpan && _timeProvider.GetElapsedTime(waitingSince) >= _idleTimeout)
            {
                // nothing tells where a message ends that is not read to its end, the session ends with it
                Fault = new SmtpResponseException(SmtpSession.InputTimeout, true);

                return Fault;
            }

            return null;
        }

        /// <summary>
        /// Waits for a read that the client has not sent the data for yet. The session, the token of the caller and the timeout end it.
        /// </summary>
        async ValueTask<ReadResult> WaitAsync(Task<ReadResult> read, long waitingSince, CancellationToken cancellationToken)
        {
            using var session = _sessionToken.UnsafeRegister(static reader => ((PipeReader)reader!).CancelPendingRead(), _reader);
            using var caller = cancellationToken == _sessionToken ? default : cancellationToken.UnsafeRegister(static reader => ((PipeReader)reader!).CancelPendingRead(), _reader);

            if (_idleTimeout == Timeout.InfiniteTimeSpan)
            {
                return await read.ConfigureAwait(false);
            }

            // a timer that fires a moment too early, or for a read that is done, finds nobody who wants the read to end and the wait goes on
            var remaining = _idleTimeout - _timeProvider.GetElapsedTime(waitingSince);

            if (remaining < TimeSpan.Zero)
            {
                remaining = TimeSpan.Zero;
            }

            var timer = _idleTimer;

            if (timer == null)
            {
                _idleTimer = timer = _timeProvider.CreateTimer(static reader => ((PipeReader)reader!).CancelPendingRead(), _reader, remaining, Timeout.InfiniteTimeSpan);
            }
            else
            {
                timer.Change(remaining, Timeout.InfiniteTimeSpan);
            }

            try
            {
                return await read.ConfigureAwait(false);
            }
            finally
            {
                timer.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            }
        }

        void ReleaseIdleTimer()
        {
            _idleTimer?.Dispose();
            _idleTimer = null;
        }

        async ValueTask<int> ReadAsync(Memory<byte> destination, bool discard, CancellationToken cancellationToken)
        {
            Enter(discard);

            try
            {
                var waiting = false;
                var waitingSince = 0L;

                while (true)
                {
                    _sessionToken.ThrowIfCancellationRequested();
                    cancellationToken.ThrowIfCancellationRequested();

                    ReadResult read;

                    try
                    {
                        var pending = _reader.ReadAsync(CancellationToken.None);

                        if (pending.IsCompletedSuccessfully)
                        {
                            // most reads find what the client sent in the buffer of the connection and need nobody to end them
                            read = pending.Result;
                        }
                        else
                        {
                            if (waiting == false)
                            {
                                waiting = true;
                                waitingSince = _timeProvider.GetTimestamp();
                            }

                            read = await WaitAsync(pending.AsTask(), waitingSince, cancellationToken).ConfigureAwait(false);
                        }
                    }
                    catch (Exception exception)
                    {
                        // the connection failed, whoever reads the message is not to blame
                        Fault = exception;

                        throw;
                    }

                    var buffer = read.Buffer;

                    if (read.IsCanceled && FindWhoEndedTheRead(discard, waiting, waitingSince, cancellationToken) is { } ended)
                    {
                        // nothing of what has arrived is taken, the next read finds it
                        _reader.AdvanceTo(buffer.Start);

                        throw ended;
                    }

                    var consumed = 0L;
                    var written = 0;

                    foreach (var memory in buffer)
                    {
                        var count = Process(memory.Span, destination.Span, discard, ref written);

                        consumed += count;

                        if (count < memory.Length)
                        {
                            break;
                        }
                    }

                    // what has been looked at has been dealt with: it is content, or it is pending and remembered
                    _reader.AdvanceTo(buffer.GetPosition(consumed));

                    if (Fault != null)
                    {
                        throw Fault;
                    }

                    if (Rejection != null && discard == false)
                    {
                        throw Rejection;
                    }

                    if (written > 0 || IsCompleted)
                    {
                        return written;
                    }

                    if (consumed == buffer.Length && read.IsCompleted)
                    {
                        IsConnectionClosed = true;
                        Fault = new EndOfStreamException("The connection has been closed before the end of the message.");

                        throw Fault;
                    }

                    if (discard && consumed > 0)
                    {
                        return 0;
                    }

                    if (consumed > 0)
                    {
                        // the client is sending, the wait starts again
                        waiting = false;
                    }
                }
            }
            finally
            {
                Exit();
            }
        }

        /// <summary>
        /// Takes the content out of what the client sent.
        /// </summary>
        /// <param name="source">What the client sent.</param>
        /// <param name="destination">The buffer for the content.</param>
        /// <param name="discard">true if the content is not kept.</param>
        /// <param name="written">The number of bytes in the buffer for the content.</param>
        /// <returns>The number of bytes of the source that have been dealt with.</returns>
        int Process(ReadOnlySpan<byte> source, Span<byte> destination, bool discard, ref int written)
        {
            var position = 0;

            while (position < source.Length && IsCompleted == false && Fault == null && _overflowCount == 0)
            {
                if (discard == false && (written == destination.Length || Rejection != null))
                {
                    break;
                }

                if (_pending == Pending.Nothing)
                {
                    // most of a message is content, up to the next CR
                    var content = source.Slice(position);
                    var length = content.IndexOf(CR);
                    var endsWithCR = length >= 0;

                    if (endsWithCR == false)
                    {
                        length = content.Length;
                    }

                    if (discard == false && length > destination.Length - written)
                    {
                        length = destination.Length - written;
                        endsWithCR = false;
                    }

                    content = content.Slice(0, length);

                    // a line break is CR LF, and a CR is never content before it is known what follows it: every LF here is a bare one
                    if (ChecksBareNewlines && content.Contains(LF) && IsRejected(discard))
                    {
                        break;
                    }

                    if (discard == false)
                    {
                        content.CopyTo(destination.Slice(written));
                        written += length;
                    }

                    Count(length);

                    position += length;

                    if (endsWithCR)
                    {
                        _pending = Pending.CR;
                        position++;
                    }

                    continue;
                }

                var value = source[position];

                switch (_pending)
                {
                    case Pending.CR when value == LF:
                        _pending = Pending.CRLF;
                        position++;
                        break;

                    case Pending.CRLF when value == Dot:
                        _pending = Pending.CRLFDot;
                        position++;
                        break;

                    case Pending.CRLFDot when value == Dot:
                        // the client added this dot because the line starts with one, it is not content
                        Release(destination, discard, ref written);
                        position++;
                        break;

                    case Pending.CRLFDot when value == CR:
                        _pending = Pending.CRLFDotCR;
                        position++;
                        break;

                    case Pending.CRLFDotCR when value == LF:
                        // CR LF . CR LF: the end of the message, the line break before the dot is not content
                        IsCompleted = true;
                        position++;
                        break;

                    default:
                        // What is pending is content after all. A CR that is not followed by LF is a bare one.
                        if (ChecksBareNewlines && (_pending is Pending.CR or Pending.CRLFDotCR) && IsRejected(discard))
                        {
                            return position;
                        }

                        // the byte that showed it is looked at again, it can be content or the start of the next line break
                        Release(destination, discard, ref written);
                        break;
                }
            }

            return position;
        }

        /// <summary>
        /// What was pending is content.
        /// </summary>
        void Release(Span<byte> destination, bool discard, ref int written)
        {
            ReadOnlySpan<byte> pending = [CR, LF, Dot, CR];

            pending = pending.Slice(0, (int)_pending);

            if (_lineBreakIsNotContent)
            {
                // the line break before the first line of the content has not been sent by the client
                pending = pending.Slice(Math.Min(2, pending.Length));
            }

            _pending = Pending.Nothing;
            _lineBreakIsNotContent = false;

            if (discard == false)
            {
                var count = Math.Min(pending.Length, destination.Length - written);

                pending.Slice(0, count).CopyTo(destination.Slice(written));
                written += count;

                // the rest is the first that the next read returns
                pending.Slice(count).CopyTo(_overflow);
                _overflowStart = 0;
                _overflowCount = pending.Length - count;
            }

            Count(pending.Length);
        }

        /// <summary>
        /// Counts content. The limit is the limit of what a store is given: the dots that the client added
        /// and the end of the message do not count.
        /// </summary>
        void Count(int length)
        {
            Size += length;

            if (_maxSize > 0 && Size > _maxSize && Fault == null)
            {
                // nothing tells where a message ends that is not read to its end, the session ends with it
                Fault = new SmtpResponseException(SmtpResponse.MaxMessageSizeExceeded, true);
            }
        }

        /// <summary>
        /// true as long as a bare newline is looked for: the message is not accepted with one, and none has been found.
        /// </summary>
        bool ChecksBareNewlines => _rejectBareNewlines && Rejection == null;

        /// <summary>
        /// Remembers that the message has a bare newline and is not accepted.
        /// </summary>
        /// <returns>true if whoever reads the message has to be told now, false if it is only read to its end.</returns>
        bool IsRejected(bool discard)
        {
            // The message is read to its end all the same, what follows it is the next command of the client.
            Rejection = new SmtpResponseException(BareNewlineNotAllowed);

            return discard == false;
        }
    }
}
