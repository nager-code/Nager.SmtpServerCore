using System;

namespace Nager.SmtpServerCore.ComponentModel
{
    internal sealed class DisposableContainer<TInstance> : IDisposable
    {
        readonly bool _disposeInstance;

        /// <summary>
        /// Constructor.
        /// </summary>
        /// <param name="instance">The instance to use.</param>
        /// <param name="disposeInstance">true if the instance has been created for the container and is disposed with it, false if the instance is owned by someone else.</param>
        internal DisposableContainer(TInstance instance, bool disposeInstance)
        {
            Instance = instance;

            _disposeInstance = disposeInstance;
        }

        /// <summary>
        /// Performs application-defined tasks associated with freeing, releasing, or resetting unmanaged resources.
        /// </summary>
        public void Dispose()
        {
            if (_disposeInstance && Instance is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }

        /// <summary>
        /// Returns the instance.
        /// </summary>
        internal TInstance Instance { get; }
    }
}
