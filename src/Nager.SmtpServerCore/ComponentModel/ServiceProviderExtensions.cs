using System;

namespace Nager.SmtpServerCore.ComponentModel
{
    internal static class ServiceProviderExtensions
    {
        internal static TService GetServiceOrDefault<TService>(this IServiceProvider serviceProvider, TService @default) where TService : class
        {
            if (serviceProvider == null)
            {
                throw new ArgumentNullException(nameof(serviceProvider));
            }

            return serviceProvider.GetService(typeof(TService)) as TService ?? @default;
        }

        /// <summary>
        /// Returns a value indicating whether the service can be resolved, either through its factory or directly.
        /// </summary>
        internal static bool HasService<TServiceFactory, TService>(this IServiceProvider serviceProvider)
            where TService : class
            where TServiceFactory : ISessionContextInstanceFactory<TService>
        {
            if (serviceProvider == null)
            {
                throw new ArgumentNullException(nameof(serviceProvider));
            }

            return serviceProvider.GetService(typeof(TServiceFactory)) != null || serviceProvider.GetService(typeof(TService)) != null;
        }

        /// <summary>
        /// Resolves the service to use for the session.
        /// An instance that the factory creates for the session is disposed together with the returned container.
        /// An instance that is registered in the service provider itself is owned by the provider (it can be a singleton) and is never disposed here.
        /// </summary>
        internal static DisposableContainer<TService> GetService<TServiceFactory, TService>(this IServiceProvider serviceProvider, ISessionContext sessionContext, TService @default)
            where TService : class
            where TServiceFactory : ISessionContextInstanceFactory<TService>
        {
            if (serviceProvider == null)
            {
                throw new ArgumentNullException(nameof(serviceProvider));
            }

            if (serviceProvider.GetService(typeof(TServiceFactory)) is TServiceFactory sessionFactory)
            {
                return new DisposableContainer<TService>(sessionFactory.CreateInstance(sessionContext), disposeInstance: true);
            }

            return new DisposableContainer<TService>(serviceProvider.GetServiceOrDefault(@default), disposeInstance: false);
        }
    }
}
