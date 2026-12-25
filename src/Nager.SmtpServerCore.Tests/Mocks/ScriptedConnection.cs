using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Tests.Mocks
{
    /// <summary>
    /// A connection whose client sends the given parts one after the other and then waits. An action runs at the moment at which a
    /// part has arrived and before the server gets it, e.g. a timeout that elapses right then.
    /// </summary>
    internal sealed class ScriptedConnection : Stream
    {
        readonly Queue<(byte[] Data, Action? Arrived)> _parts = new Queue<(byte[] Data, Action? Arrived)>();
        readonly MemoryStream _serverOutput = new MemoryStream();

        /// <summary>
        /// Adds what the client sends next.
        /// </summary>
        public void Add(string data, Action? arrived = null) => _parts.Enqueue((Encoding.ASCII.GetBytes(data), arrived));

        /// <summary>
        /// The replies that the server has written.
        /// </summary>
        public string[] Replies
        {
            get
            {
                lock (_serverOutput)
                {
                    return Encoding.ASCII.GetString(_serverOutput.ToArray()).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
                }
            }
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Yield();

            if (_parts.Count == 0)
            {
                // the client waits for the replies and does not close the connection
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            var (data, arrived) = _parts.Dequeue();

            data.CopyTo(buffer);
            arrived?.Invoke();

            return data.Length;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_serverOutput)
            {
                _serverOutput.Write(buffer, offset, count);
            }
        }

        public override void Flush() { }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
