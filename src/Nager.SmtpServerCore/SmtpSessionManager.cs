using Nager.SmtpServerCore.ComponentModel;
using Nager.SmtpServerCore.Diagnostics;
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Nager.SmtpServerCore
{
    internal sealed class SmtpSessionManager : IDisposable
    {
        readonly ISmtpSessionEvents _events;
        readonly ConcurrentDictionary<Guid, SmtpSessionHandle> _sessions = new ConcurrentDictionary<Guid, SmtpSessionHandle>();
        readonly SemaphoreSlim _sessionLimitSemaphore;
        bool _disposed;

        internal SmtpSessionManager(ISmtpSessionEvents events, int maxConcurrentSessions)
        {
            _sessionLimitSemaphore = new SemaphoreSlim(maxConcurrentSessions);
            _events = events;
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (_disposed) return;

            _disposed = true;

            // The semaphore is deliberately not disposed. A wait that is cancelled at the same time as the semaphore is disposed never
            // completes, and the loops that accept the connections wait here when all session slots are in use: the server would never stop.
            // The semaphore does not hold a resource of the operating system as long as its AvailableWaitHandle is not used.
        }

        /// <summary>
        /// The number of sessions that the server still holds something for. A session that has ended is one of them until its
        /// connection is closed and its slots are free, which is after the application has been told that it ended.
        /// </summary>
        internal int SessionCount => _sessions.Count;

        internal void Run(SmtpSessionContext sessionContext, CancellationToken cancellationToken)
        {
            var handle = new SmtpSessionHandle(new SmtpSession(sessionContext), sessionContext);
            Add(handle);

            // the session is removed whatever happens, also when the token has been cancelled
            handle.CompletionTask = RunAsync(handle, cancellationToken).ContinueWith(
                task => Remove(handle),
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default);
        }

        async Task RunAsync(SmtpSessionHandle handle, CancellationToken cancellationToken)
        {
            using var sessionTimeoutCancellationTokenSource = new CancellationTokenSource(handle.SessionContext.EndpointDefinition.SessionTimeout, handle.SessionContext.TimeProvider);

            using var linkedTokenSource = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, sessionTimeoutCancellationTokenSource.Token);

            var telemetry = handle.SessionContext.Telemetry;
            SmtpServerTelemetry.SessionScope? scope = null;
            var sessionSlotAcquired = false;

            // a session that never got a slot has not been started, only its failure is reported
            void Ended(string outcome, Exception? exception)
            {
                if (scope is { } started)
                {
                    scope = null;
                    telemetry.SessionEnded(handle.SessionContext, started, outcome, exception);
                }
                else if (exception != null)
                {
                    telemetry.SessionFaulted(handle.SessionContext, exception);
                }
            }

            try
            {
                string outcome;
                Exception? failure = null;

                try
                {
                    // the slots are handed out in the order in which the connections have been accepted
                    await _sessionLimitSemaphore.WaitAsync(linkedTokenSource.Token).ConfigureAwait(false);
                    sessionSlotAcquired = true;

                    scope = telemetry.SessionStarted(handle.SessionContext);

                    // When a slot is free, nothing has been awaited up to here and this method still runs on its caller, which is the loop that
                    // accepts the connections. The session and the event handlers of the application must not hold up that loop.
                    // The token is not passed to Task.Run: every session raises SessionCreated, also one that is cancelled right away.
                    await Task.Run(() => RunSessionAsync(handle, linkedTokenSource.Token), CancellationToken.None).ConfigureAwait(false);

                    outcome = SmtpServerTelemetry.Completed;
                }
                catch (OperationCanceledException) when (linkedTokenSource.IsCancellationRequested)
                {
                    // an OperationCanceledException that is not the cancellation of the session is a failure like any other
                    outcome = SmtpServerTelemetry.Cancelled;
                }
                catch (Exception exception)
                {
                    outcome = SmtpServerTelemetry.Faulted;
                    failure = exception;
                }

                // How the session ended is decided here. The application is told afterwards, and what its handler does with that
                // changes nothing about it: a session that completed is not a faulted one because the handler failed.
                Ended(outcome, failure);
                Report(handle.SessionContext, outcome, failure);
            }
            finally
            {
                // whatever happens here, the connection has to be closed and the slot has to be released
                try
                {
                    try
                    {
                        await handle.SessionContext.Pipe.Input.CompleteAsync().ConfigureAwait(false);
                    }
                    catch (Exception)
                    {
                    }

                    try
                    {
                        handle.SessionContext.Pipe.Dispose();
                    }
                    catch (Exception)
                    {
                    }

                    try
                    {
                        // the services that have been created for this session are released with it
                        await handle.SessionContext.DisposeServicesAsync().ConfigureAwait(false);
                    }
                    catch (Exception exception)
                    {
                        telemetry.SessionServicesNotReleased(handle.SessionContext, exception);
                    }
                }
                finally
                {
                    try
                    {
                        // Before the slot: the loop that accepts the connections goes on when the slot is free, and the next
                        // connection of the same client must not be counted while this session still is.
                        handle.SessionContext.Client?.Release();
                    }
                    finally
                    {
                        if (sessionSlotAcquired)
                        {
                            _sessionLimitSemaphore.Release();
                        }
                    }
                }
            }
        }

        /// <summary>
        /// Tells the application how a session ended.
        /// </summary>
        /// <param name="context">The context of the session.</param>
        /// <param name="outcome">How the session ended.</param>
        /// <param name="failure">The exception of a session that faulted.</param>
        void Report(SmtpSessionContext context, string outcome, Exception? failure)
        {
            var eventName = nameof(ISmtpSessionEvents.SessionFaulted);

            try
            {
                if (failure != null)
                {
                    _events.SessionFaulted(new SessionFaultedEventArgs(context, failure));
                }
                else if (outcome == SmtpServerTelemetry.Cancelled)
                {
                    eventName = nameof(ISmtpSessionEvents.SessionCancelled);
                    _events.SessionCancelled(new SessionEventArgs(context));
                }
                else
                {
                    eventName = nameof(ISmtpSessionEvents.SessionCompleted);
                    _events.SessionCompleted(new SessionEventArgs(context));
                }
            }
            catch (Exception exception)
            {
                // Nobody waits for the task of a session: the exception of a handler would be lost with it,
                // and before that it would keep the connection from being closed in an orderly way.
                context.Telemetry.EventHandlerFailed(context, eventName, exception);
            }
        }

        async Task RunSessionAsync(SmtpSessionHandle handle, CancellationToken cancellationToken)
        {
            _events.SessionCreated(new SessionEventArgs(handle.SessionContext));

            await UpgradeAsync(handle, cancellationToken).ConfigureAwait(false);

            cancellationToken.ThrowIfCancellationRequested();

            await handle.Session.RunAsync(cancellationToken).ConfigureAwait(false);
        }

        /// <summary>
        /// Waits until a session that is started now does not have to wait for another session to end.
        /// </summary>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>A task that completes when a session slot is free.</returns>
        internal async Task WaitForFreeSlotAsync(CancellationToken cancellationToken)
        {
            if (_sessionLimitSemaphore.CurrentCount > 0)
            {
                return;
            }

            await _sessionLimitSemaphore.WaitAsync(cancellationToken).ConfigureAwait(false);

            _sessionLimitSemaphore.Release();
        }

        static async Task UpgradeAsync(SmtpSessionHandle handle, CancellationToken cancellationToken)
        {
            var endpoint = handle.SessionContext.EndpointDefinition;

            if (endpoint.IsSecure == false)
            {
                return;
            }

            if (endpoint.CertificateFactory == null)
            {
                // the session must never continue over an unprotected connection, the client would send its credentials and messages in plain text
                throw new InvalidOperationException($"The endpoint {endpoint.Endpoint} is secure but has no certificate.");
            }

            var serverCertificate = endpoint.CertificateFactory.GetServerCertificate(handle.SessionContext);

            await handle.SessionContext.UpgradeToTlsAsync(serverCertificate, cancellationToken).ConfigureAwait(false);
        }

        internal Task WaitAsync()
        {
            var tasks = _sessions.Values.Select(session => session.CompletionTask).ToList().AsReadOnly();
            return Task.WhenAll(tasks);
        }

        void Add(SmtpSessionHandle handle)
        {
            _sessions.TryAdd(handle.SessionContext.SessionId, handle);
        }

        void Remove(SmtpSessionHandle handle)
        {
            _sessions.TryRemove(handle.SessionContext.SessionId, out _);
        }

        class SmtpSessionHandle
        {
            public SmtpSessionHandle(SmtpSession session, SmtpSessionContext sessionContext)
            {
                Session = session;
                SessionContext = sessionContext;
            }

            public SmtpSession Session { get; }

            public SmtpSessionContext SessionContext { get; }

            // a session that has not been started has nothing to wait for
            public Task CompletionTask { get; set; } = Task.CompletedTask;
        }
    }
}
