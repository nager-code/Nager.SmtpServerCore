using System;

namespace Nager.SmtpServerCore.Tests.Helpers
{
    /// <summary>
    /// Stands in for the service provider of an application that registers exactly one service,
    /// e.g. with services.AddSingleton&lt;IMessageStore, MyMessageStore&gt;().
    /// </summary>
    internal sealed class SingleServiceProvider : IServiceProvider
    {
        readonly Type _serviceType;
        readonly object _service;

        SingleServiceProvider(Type serviceType, object service)
        {
            _serviceType = serviceType;
            _service = service;
        }

        public static SingleServiceProvider Of<TService>(TService service) where TService : class
            => new SingleServiceProvider(typeof(TService), service);

        public object? GetService(Type serviceType) => serviceType == _serviceType ? _service : null;
    }
}
