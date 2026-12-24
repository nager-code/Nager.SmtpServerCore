using Nager.SmtpServerCore.IO;
using Nager.SmtpServerCore.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.Tests.Mocks
{
    /// <summary>
    /// A listener that fails permanently, e.g. because the process cannot open any more connections.
    /// </summary>
    internal sealed class FailingEndpointListenerFactory : IEndpointListenerFactory, IEndpointListener
    {
        int _acceptCalls;

        public int AcceptCalls => Volatile.Read(ref _acceptCalls);

        public IEndpointListener CreateListener(EndpointDefinition endpointDefinition) => this;

        public async Task<ISecurableDuplexPipe> GetPipeAsync(ISessionContext context, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _acceptCalls);

            await Task.Yield();

            throw new SocketException((int)SocketError.TooManyOpenSockets);
        }

        public void Dispose() { }
    }
}
