using System;
using System.Collections.Generic;
using System.IO;

namespace Nager.SmtpServerCore.Tests.Mocks
{
    /// <summary>
    /// A stream that delivers its data in the given chunks, the way data arrives from the network: every read returns at most one chunk.
    /// </summary>
    internal sealed class ChunkedStream : Stream
    {
        readonly Queue<byte[]> _chunks = new();
        byte[] _current = [];
        int _offset;

        public ChunkedStream(params byte[][] chunks)
        {
            foreach (var chunk in chunks)
            {
                if (chunk.Length > 0)
                {
                    _chunks.Enqueue(chunk);
                }
            }
        }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_offset == _current.Length)
            {
                if (_chunks.Count == 0)
                {
                    return 0;
                }

                _current = _chunks.Dequeue();
                _offset = 0;
            }

            var length = Math.Min(count, _current.Length - _offset);
            Array.Copy(_current, _offset, buffer, offset, length);
            _offset += length;

            return length;
        }

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override void Flush() { }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }
}
