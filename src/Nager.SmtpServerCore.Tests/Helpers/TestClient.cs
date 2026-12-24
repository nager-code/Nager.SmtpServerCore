using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Tests.Helpers
{
    /// <summary>
    /// An SMTP client that sends exactly the given bytes and reads one reply at a time.
    /// </summary>
    internal sealed class TestClient : IDisposable
    {
        static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);

        readonly TcpClient _tcpClient;
        Stream _stream;

        public TestClient(TcpClient tcpClient)
        {
            _tcpClient = tcpClient;
            _stream = tcpClient.GetStream();
        }

        public Socket Socket => _tcpClient.Client;

        /// <summary>
        /// The protocol that has been negotiated with <see cref="UpgradeToTlsAsync"/>, null as long as the connection is not protected.
        /// </summary>
        public SslProtocols? SslProtocol => (_stream as SslStream)?.SslProtocol;

        /// <summary>
        /// Sends the text without waiting for a reply.
        /// </summary>
        public async Task SendAsync(string data) => await _stream.WriteAsync(Encoding.UTF8.GetBytes(data));

        /// <summary>
        /// Sends a command and returns the reply, null when the server closed the connection without a reply.
        /// </summary>
        public async Task<string?> CommandAsync(string command)
        {
            await SendAsync(command + "\r\n");

            return await ReadReplyAsync();
        }

        /// <summary>
        /// Reads one reply, the lines of a multiline reply are separated by a line feed. Returns null when the server closed the connection.
        /// </summary>
        /// <exception cref="TimeoutException">The server did not send a reply in time.</exception>
        public async Task<string?> ReadReplyAsync(TimeSpan? timeout = null)
        {
            using var cancellationTokenSource = new CancellationTokenSource(timeout ?? DefaultTimeout);
            var lines = new List<string>();

            try
            {
                while (true)
                {
                    var line = await ReadLineAsync(cancellationTokenSource.Token);
                    if (line == null)
                    {
                        return lines.Count == 0 ? null : string.Join("\n", lines);
                    }

                    lines.Add(line);

                    if (line.Length < 4 || line[3] != '-')
                    {
                        return string.Join("\n", lines);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                throw new TimeoutException("The server did not send a reply in time.");
            }
        }

        async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            var line = new List<byte>();
            var buffer = new byte[1];

            while (true)
            {
                int count;
                try
                {
                    count = await _stream.ReadAsync(buffer, cancellationToken);
                }
                catch (IOException)
                {
                    return null;
                }

                if (count == 0)
                {
                    return line.Count == 0 ? null : Encoding.UTF8.GetString(line.ToArray());
                }

                if (buffer[0] == '\n')
                {
                    return Encoding.UTF8.GetString(line.ToArray()).TrimEnd('\r');
                }

                line.Add(buffer[0]);
            }
        }

        /// <summary>
        /// Performs the TLS handshake, the certificate of the server is not validated.
        /// </summary>
        public async Task UpgradeToTlsAsync(SslClientAuthenticationOptions? options = null)
        {
            options ??= new SslClientAuthenticationOptions();
            options.TargetHost ??= "localhost";
            options.RemoteCertificateValidationCallback ??= (_, _, _, _) => true;

            var sslStream = new SslStream(_stream, leaveInnerStreamOpen: false);
            await sslStream.AuthenticateAsClientAsync(options);

            _stream = sslStream;
        }

        /// <summary>
        /// Sends the envelope of a message and the DATA command, the server is waiting for the content afterwards.
        /// </summary>
        public async Task BeginMessageAsync()
        {
            await CommandAsync("EHLO client");
            await CommandAsync("MAIL FROM:<from@example.com>");
            await CommandAsync("RCPT TO:<to@example.com>");
            await CommandAsync("DATA");
        }

        /// <summary>
        /// Sends a complete message and returns the reply to its content.
        /// </summary>
        public async Task<string?> SendMessageAsync(string content = "Subject: test\r\n\r\nHello World")
        {
            await BeginMessageAsync();

            return await CommandAsync(content + "\r\n.");
        }

        public void Dispose() => _tcpClient.Dispose();
    }
}
