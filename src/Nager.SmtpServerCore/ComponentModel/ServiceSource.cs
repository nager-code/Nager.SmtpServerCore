using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Nager.SmtpServerCore.Authentication;
using Nager.SmtpServerCore.Diagnostics;
using Nager.SmtpServerCore.Net;
using Nager.SmtpServerCore.Protocol;
using Nager.SmtpServerCore.Storage;
using System;
using System.Diagnostics.Metrics;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore.ComponentModel
{
    /// <summary>
    /// Where a server gets the services of the application from: a fixed set of instances or a service provider.
    /// The commands do not look services up, they use the typed <see cref="SessionServices"/> of their session.
    /// </summary>
    internal abstract class ServiceSource
    {
        /// <summary>
        /// Gets the factory that creates the listeners for the endpoints.
        /// </summary>
        internal abstract IEndpointListenerFactory EndpointListenerFactory { get; }

        /// <summary>
        /// Gets the clock of the timeouts.
        /// </summary>
        internal abstract TimeProvider TimeProvider { get; }

        /// <summary>
        /// Gets the log, the metrics and the activities of the server.
        /// </summary>
        internal abstract SmtpServerTelemetry Telemetry { get; }

        /// <summary>
        /// Gets a value indicating whether the application has a user authenticator, without it authentication is not offered.
        /// </summary>
        internal abstract bool HasUserAuthenticator { get; }

        /// <summary>
        /// Verifies that the services the server cannot work without are available.
        /// </summary>
        /// <exception cref="InvalidOperationException">A required service is missing.</exception>
        internal abstract void Validate();

        /// <summary>
        /// Returns the services for one session, they are disposed when the session ends.
        /// </summary>
        /// <returns>The services for one session.</returns>
        internal abstract SessionServices CreateSessionServices();

        /// <summary>
        /// Creates the source for a fixed set of instances.
        /// </summary>
        /// <param name="services">The services of the application.</param>
        /// <returns>The source of the services.</returns>
        internal static ServiceSource From(SmtpServerServices services)
        {
            return new InstanceServiceSource(services);
        }

        /// <summary>
        /// Creates the source for a service provider.
        /// </summary>
        /// <param name="serviceProvider">The service provider of the application.</param>
        /// <returns>The source of the services.</returns>
        internal static ServiceSource From(IServiceProvider serviceProvider)
        {
            return new ProviderServiceSource(serviceProvider);
        }

        sealed class InstanceServiceSource : ServiceSource
        {
            readonly SessionServices _sessionServices;

            internal InstanceServiceSource(SmtpServerServices services)
            {
                ArgumentNullException.ThrowIfNull(services);

                EndpointListenerFactory = services.EndpointListenerFactory;
                TimeProvider = services.TimeProvider;
                Telemetry = new SmtpServerTelemetry(services.LoggerFactory, services.MeterFactory, services.TimeProvider);
                HasUserAuthenticator = services.UserAuthenticator != null;

                _sessionServices = new InstanceSessionServices(services);
            }

            internal override IEndpointListenerFactory EndpointListenerFactory { get; }

            internal override TimeProvider TimeProvider { get; }

            internal override SmtpServerTelemetry Telemetry { get; }

            internal override bool HasUserAuthenticator { get; }

            internal override void Validate()
            {
                if (_sessionServices.MessageStore == null)
                {
                    throw new InvalidOperationException(MissingMessageStore);
                }
            }

            // the instances belong to the application and are used by every session
            internal override SessionServices CreateSessionServices() => _sessionServices;
        }

        sealed class InstanceSessionServices : SessionServices
        {
            readonly SmtpServerServices _services;

            internal InstanceSessionServices(SmtpServerServices services)
            {
                _services = services;
            }

            internal override IMessageStore MessageStore => _services.MessageStore;

            internal override IMailboxFilter MailboxFilter => _services.MailboxFilter;

            internal override IUserAuthenticator? UserAuthenticator => _services.UserAuthenticator;

            internal override ISmtpCommandFactory CommandFactory => _services.CommandFactory;
        }

        const string MissingMessageStore = "No message store has been registered, the server does not accept messages that nobody stores. " +
            "Register an implementation of IMessageStore, or MessageStore.Null for a server that is meant to discard every message.";

        sealed class ProviderServiceSource : ServiceSource
        {
            readonly IServiceProvider _serviceProvider;
            readonly IServiceScopeFactory? _scopeFactory;
            readonly Lazy<bool> _hasUserAuthenticator;

            internal ProviderServiceSource(IServiceProvider serviceProvider)
            {
                ArgumentNullException.ThrowIfNull(serviceProvider);

                _serviceProvider = serviceProvider;
                _scopeFactory = serviceProvider.GetService(typeof(IServiceScopeFactory)) as IServiceScopeFactory;
                _hasUserAuthenticator = new Lazy<bool>(() => IsRegistered(typeof(IUserAuthenticator)));

                EndpointListenerFactory = serviceProvider.GetService(typeof(IEndpointListenerFactory)) as IEndpointListenerFactory ?? new EndpointListenerFactory();
                TimeProvider = serviceProvider.GetService(typeof(TimeProvider)) as TimeProvider ?? TimeProvider.System;
                Telemetry = new SmtpServerTelemetry(
                    serviceProvider.GetService(typeof(ILoggerFactory)) as ILoggerFactory,
                    serviceProvider.GetService(typeof(IMeterFactory)) as IMeterFactory,
                    TimeProvider);
            }

            internal override IEndpointListenerFactory EndpointListenerFactory { get; }

            internal override TimeProvider TimeProvider { get; }

            internal override SmtpServerTelemetry Telemetry { get; }

            internal override bool HasUserAuthenticator => _hasUserAuthenticator.Value;

            internal override void Validate()
            {
                if (IsRegistered(typeof(IMessageStore)) == false)
                {
                    throw new InvalidOperationException(MissingMessageStore);
                }
            }

            internal override SessionServices CreateSessionServices()
            {
                if (_scopeFactory == null)
                {
                    return new ProviderSessionServices(_serviceProvider, null);
                }

                // a service that is registered as scoped lives as long as the session
                var scope = _scopeFactory.CreateAsyncScope();

                return new ProviderSessionServices(scope.ServiceProvider, scope);
            }

            bool IsRegistered(Type serviceType)
            {
                if (_serviceProvider.GetService(typeof(IServiceProviderIsService)) is IServiceProviderIsService serviceProviderIsService)
                {
                    return serviceProviderIsService.IsService(serviceType);
                }

                // a provider that cannot tell is asked for the service, in a scope that is disposed afterwards
                var scope = _scopeFactory?.CreateScope();

                try
                {
                    return (scope?.ServiceProvider ?? _serviceProvider).GetService(serviceType) != null;
                }
                finally
                {
                    scope?.Dispose();
                }
            }

            sealed class ProviderSessionServices : SessionServices
            {
                readonly IServiceProvider _serviceProvider;
                readonly AsyncServiceScope? _scope;

                IMessageStore? _messageStore;
                IMailboxFilter? _mailboxFilter;
                IUserAuthenticator? _userAuthenticator;
                bool _userAuthenticatorResolved;
                ISmtpCommandFactory? _commandFactory;

                internal ProviderSessionServices(IServiceProvider serviceProvider, AsyncServiceScope? scope)
                {
                    _serviceProvider = serviceProvider;
                    _scope = scope;
                }

                internal override IMessageStore MessageStore
                    => _messageStore ??= _serviceProvider.GetService(typeof(IMessageStore)) as IMessageStore ?? throw new InvalidOperationException(MissingMessageStore);

                internal override IMailboxFilter MailboxFilter
                    => _mailboxFilter ??= _serviceProvider.GetService(typeof(IMailboxFilter)) as IMailboxFilter ?? Storage.MailboxFilter.Default;

                internal override IUserAuthenticator? UserAuthenticator
                {
                    get
                    {
                        if (_userAuthenticatorResolved == false)
                        {
                            _userAuthenticator = _serviceProvider.GetService(typeof(IUserAuthenticator)) as IUserAuthenticator;
                            _userAuthenticatorResolved = true;
                        }

                        return _userAuthenticator;
                    }
                }

                internal override ISmtpCommandFactory CommandFactory
                    => _commandFactory ??= _serviceProvider.GetService(typeof(ISmtpCommandFactory)) as ISmtpCommandFactory ?? new SmtpCommandFactory();

                internal override ValueTask DisposeAsync()
                {
                    return _scope?.DisposeAsync() ?? ValueTask.CompletedTask;
                }
            }
        }
    }
}
