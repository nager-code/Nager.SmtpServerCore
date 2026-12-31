using System;
using System.IO;
using System.IO.Pipelines;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.IO
{
    internal sealed class SecurableDuplexPipe : ISecurableDuplexPipe
    {
        readonly Action _disposeAction;
        Stream? _stream;
        SslProtocols _sslProtocol;
        bool _disposed;

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="stream">The stream that the pipe is reading and writing to.</param>
        /// <param name="disposeAction">The action to execute when the stream has been disposed.</param>
        internal SecurableDuplexPipe(Stream stream, Action disposeAction)
        {
            _stream = stream;
            _disposeAction = disposeAction;

            const int InputBufferSize = 16 * 1024;

            var streamPipeReaderOptions = new StreamPipeReaderOptions(
                bufferSize: InputBufferSize,
                minimumReadSize: 1024);

            Input = PipeReader.Create(_stream, streamPipeReaderOptions);
            Output = PipeWriter.Create(_stream);
        }

        /// <inheritdoc />
        public async Task UpgradeAsync(X509Certificate certificate, SslProtocols protocols, CancellationToken cancellationToken = default)
        {
            ObjectDisposedException.ThrowIf(_stream == null, this);

            var sslStream = new SslStream(_stream, true);

            try
            {
                await sslStream.AuthenticateAsServerAsync(
                    new SslServerAuthenticationOptions
                    {
                        ServerCertificate = certificate,
                        ClientCertificateRequired = false,
                        EnabledSslProtocols = protocols,
                        CertificateRevocationCheckMode = X509RevocationMode.Online
                    },
                    cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                sslStream.Dispose();

                // The client has been told to start the handshake, or the endpoint speaks TLS only. Whatever the session writes now
                // would arrive in plain text where a TLS record is expected, and nothing that arrives is a command: the session
                // can only end. What it still writes, e.g. the farewell of a session that has been cancelled, goes nowhere.
                Input = PipeReader.Create(Stream.Null);
                Output = PipeWriter.Create(Stream.Null);

                throw;
            }

            // The version does not change any more. It is remembered because the stream does not answer for it once it has been
            // closed, which the reader does when the session ends: whoever asks then, e.g. a task of the application that kept
            // the context of the session, would get an ObjectDisposedException in place of an answer.
            _sslProtocol = sslStream.SslProtocol;
            _stream = sslStream;

            Input = PipeReader.Create(_stream);
            Output = PipeWriter.Create(_stream);
        }

        /// <summary>
        /// Releases the unmanaged resources used by the stream and optionally releases the managed resources.
        /// </summary>
        /// <param name="disposing">true to release both managed and unmanaged resources; false to release only unmanaged resources.</param>
        void Dispose(bool disposing)
        {
            if (_disposed == false)
            {
                if (disposing)
                {
                    try
                    {
                        // usually the stream has already been disposed with the reader, this also releases the TLS session when it has not been
                        _stream?.Dispose();
                    }
                    finally
                    {
                        _disposeAction();
                        _stream = null;
                    }
                }

                _disposed = true;
            }
        }

        /// <summary>
        /// Performs application-defined tasks associated with freeing, releasing, or resetting unmanaged resources.
        /// </summary>
        public void Dispose()
        {
            Dispose(true);
        }

        /// <summary>
        /// Gets the <see cref="PipeReader" /> half of the duplex pipe.
        /// </summary>
        public PipeReader Input { get; private set; }

        /// <summary>
        /// Gets the <see cref="PipeWriter" /> half of the duplex pipe.
        /// </summary>
        public PipeWriter Output { get; private set; }

        /// <inheritdoc />
        public bool IsSecure => _stream is SslStream;

        /// <inheritdoc />
        public SslProtocols SslProtocol => _stream is SslStream ? _sslProtocol : SslProtocols.None;
    }
}
