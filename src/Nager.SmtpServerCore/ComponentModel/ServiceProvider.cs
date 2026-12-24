using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.Net;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Storage;
using System;

namespace Nager.SmtpServerCore.ComponentModel
{
    /// <summary>
    /// Service Provider
    /// </summary>
    public sealed class ServiceProvider : IServiceProvider
    {
        /// <summary>
        /// Default Service Provider
        /// </summary>
        public static readonly IServiceProvider Default = new ServiceProvider();

        IEndpointListenerFactory? _endpointListenerFactory;
        IUserAuthenticatorFactory? _userAuthenticatorFactory;
        IUserAuthenticator? _userAuthenticator;
        ISmtpCommandFactory? _smtpCommandFactory;
        IMailboxFilterFactory? _mailboxFilterFactory;
        IMailboxFilter? _mailboxFilter;
        IMessageStoreFactory? _messageStoreFactory;
        IMessageStore? _messageStore;

        /// <summary>
        /// Service Provider
        /// </summary>
        public ServiceProvider()
        {
        }

        /// <summary>
        /// Add Defaults for MailboxFilter and MessageStore: every sender and recipient is accepted, the messages are discarded.
        /// </summary>
        /// <remarks>
        /// No user authenticator is added, the server does not offer AUTH until the application adds its own.
        /// <see cref="UserAuthenticator.Default"/> accepts every user with every password and must be added explicitly when that is wanted, e.g. in a test.
        /// </remarks>
        public void AddDefaults()
        {
            Add(MailboxFilter.Default);
            Add(MessageStore.Default);
        }

        /// <summary>
        /// Add an instance of the endpoint listener factory.
        /// </summary>
        /// <param name="endpointListenerFactory">The endpoint listener factory.</param>
        public void Add(IEndpointListenerFactory endpointListenerFactory)
        {
            _endpointListenerFactory = endpointListenerFactory;
        }

        /// <summary>
        /// Add an instance of the user authenticator factory.
        /// </summary>
        /// <param name="userAuthenticatorFactory">The user authenticator factory.</param>
        public void Add(IUserAuthenticatorFactory userAuthenticatorFactory)
        {
            _userAuthenticatorFactory = userAuthenticatorFactory;
            _userAuthenticator = null;
        }

        /// <summary>
        /// Add an instance of the user authenticator.
        /// </summary>
        /// <param name="userAuthenticator">The user authenticator.</param>
        public void Add(IUserAuthenticator userAuthenticator)
        {
            _userAuthenticator = userAuthenticator;
            _userAuthenticatorFactory = null;
        }

        /// <summary>
        /// Add an instance of the SMTP command factory.
        /// </summary>
        /// <param name="smtpCommandFactory">The SMTP command factory.</param>
        public void Add(ISmtpCommandFactory smtpCommandFactory)
        {
            _smtpCommandFactory = smtpCommandFactory;
        }

        /// <summary>
        /// Add an instance of the Mailbox Filter Factory.
        /// </summary>
        /// <param name="mailboxFilterFactory">The mailbox filter factory.</param>
        public void Add(IMailboxFilterFactory mailboxFilterFactory)
        {
            _mailboxFilterFactory = mailboxFilterFactory;
            _mailboxFilter = null;
        }

        /// <summary>
        /// Add an instance of the Mailbox Filter.
        /// </summary>
        /// <param name="mailboxFilter">The mailbox filter.</param>
        public void Add(IMailboxFilter mailboxFilter)
        {
            _mailboxFilter = mailboxFilter;
            _mailboxFilterFactory = null;
        }

        /// <summary>
        /// Add an instance of the Message Store Factory.
        /// </summary>
        /// <param name="messageStoreFactory">The message store factory.</param>
        public void Add(IMessageStoreFactory messageStoreFactory)
        {
            _messageStoreFactory = messageStoreFactory;
            _messageStore = null;
        }

        /// <summary>
        /// Add an instance of the Message Store.
        /// </summary>
        /// <param name="messageStore">The message store.</param>
        public void Add(IMessageStore messageStore)
        {
            _messageStore = messageStore;
            _messageStoreFactory = null;
        }

        /// <summary>
        /// Gets the service object of the specified type.
        /// </summary>
        /// <param name="serviceType">An object that specifies the type of service object to get.</param>
        /// <returns>A service object of type <paramref name="serviceType">serviceType</paramref>.   -or-  null if there is no service object of type <paramref name="serviceType">serviceType</paramref>.</returns>
        public object? GetService(Type serviceType)
        {
            if (serviceType == typeof(IEndpointListenerFactory))
            {
                return _endpointListenerFactory;
            }

            if (serviceType == typeof(IUserAuthenticatorFactory))
            {
                return _userAuthenticatorFactory;
            }

            if (serviceType == typeof(IUserAuthenticator))
            {
                return _userAuthenticator;
            }

            if (serviceType == typeof(ISmtpCommandFactory))
            {
                return _smtpCommandFactory;
            }

            if (serviceType == typeof(IMailboxFilterFactory))
            {
                return _mailboxFilterFactory;
            }

            if (serviceType == typeof(IMailboxFilter))
            {
                return _mailboxFilter;
            }

            if (serviceType == typeof(IMessageStoreFactory))
            {
                return _messageStoreFactory;
            }

            if (serviceType == typeof(IMessageStore))
            {
                return _messageStore;
            }

            return null;
        }
    }
}
