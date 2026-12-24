using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using System;

namespace Nager.SmtpServerCore
{
    /// <summary>
    /// Registers the server with a service collection.
    /// </summary>
    public static class SmtpServerServiceCollectionExtensions
    {
        /// <summary>
        /// Adds an <see cref="SmtpServer"/> and its options. The server takes the message store (required), the mailbox filter and the
        /// user authenticator from the service provider. A service that is registered as scoped is created for every session.
        /// </summary>
        /// <param name="services">The service collection to add the server to.</param>
        /// <param name="configure">Sets the options of the server.</param>
        /// <returns>The service collection.</returns>
        public static IServiceCollection AddSmtpServer(this IServiceCollection services, Action<SmtpServerOptionsBuilder> configure)
        {
            ArgumentNullException.ThrowIfNull(services);
            ArgumentNullException.ThrowIfNull(configure);

            services.TryAddSingleton(_ =>
            {
                var builder = new SmtpServerOptionsBuilder();
                configure(builder);

                return builder.Build();
            });

            services.TryAddSingleton(serviceProvider => new SmtpServer(serviceProvider.GetRequiredService<SmtpServerOptions>(), serviceProvider));

            return services;
        }
    }
}
