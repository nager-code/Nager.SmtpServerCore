using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.Net;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Storage;

namespace Nager.SmtpServerCore.Tests.Helpers
{
    /// <summary>
    /// Collects the services of a test before the server is created. A test that does not care what happens to
    /// its messages gets the store that discards them, an application has to choose a store.
    /// </summary>
    internal sealed class TestServices
    {
        IMessageStore _messageStore = MessageStore.Null;
        IMailboxFilter _mailboxFilter = MailboxFilter.Default;
        IUserAuthenticator? _userAuthenticator;
        ISmtpCommandFactory _commandFactory = new SmtpCommandFactory();

        public IEndpointListenerFactory EndpointListenerFactory { get; private set; } = new EndpointListenerFactory();

        public void Add(IMessageStore messageStore) => _messageStore = messageStore;

        public void Add(IMailboxFilter mailboxFilter) => _mailboxFilter = mailboxFilter;

        public void Add(IUserAuthenticator userAuthenticator) => _userAuthenticator = userAuthenticator;

        public void Add(ISmtpCommandFactory commandFactory) => _commandFactory = commandFactory;

        public void Add(IEndpointListenerFactory endpointListenerFactory) => EndpointListenerFactory = endpointListenerFactory;

        public SmtpServerServices Build()
        {
            return new SmtpServerServices
            {
                MessageStore = _messageStore,
                MailboxFilter = _mailboxFilter,
                UserAuthenticator = _userAuthenticator,
                CommandFactory = _commandFactory,
                EndpointListenerFactory = EndpointListenerFactory,
            };
        }

        public static implicit operator SmtpServerServices(TestServices services) => services.Build();
    }
}
