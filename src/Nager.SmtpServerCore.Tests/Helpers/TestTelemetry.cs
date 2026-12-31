using Microsoft.Extensions.Logging;
using Nager.SmtpServerCore.Diagnostics;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading;

namespace Nager.SmtpServerCore.Tests.Helpers
{
    /// <summary>
    /// Collects what a server logs.
    /// </summary>
    internal sealed class TestLoggerFactory : ILoggerFactory
    {
        public ConcurrentQueue<LogEntry> Entries { get; } = new ConcurrentQueue<LogEntry>();

        public ConcurrentQueue<string> Categories { get; } = new ConcurrentQueue<string>();

        public LogLevel MinimumLevel { get; set; } = LogLevel.Trace;

        public LogEntry? Find(string eventName) => Entries.FirstOrDefault(entry => entry.EventId.Name == eventName);

        public ILogger CreateLogger(string categoryName)
        {
            Categories.Enqueue(categoryName);

            return new Logger(this);
        }

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }

        internal sealed record LogEntry(LogLevel Level, EventId EventId, string Message, Exception? Exception);

        sealed class Logger : ILogger
        {
            readonly TestLoggerFactory _factory;

            public Logger(TestLoggerFactory factory)
            {
                _factory = factory;
            }

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= _factory.MinimumLevel;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (IsEnabled(logLevel))
                {
                    _factory.Entries.Enqueue(new LogEntry(logLevel, eventId, formatter(state, exception), exception));
                }
            }
        }
    }

    /// <summary>
    /// A log whose provider fails, as one does whose file cannot be written or that has been disposed with the host while the server
    /// still stops. Microsoft.Extensions.Logging passes the exception of a provider on to whoever logs.
    /// </summary>
    internal sealed class FailingLoggerFactory : ILoggerFactory
    {
        readonly string? _failingEvent;

        /// <param name="failingEvent">The name of the event that cannot be logged, null when nothing can be logged.</param>
        public FailingLoggerFactory(string? failingEvent)
        {
            _failingEvent = failingEvent;
        }

        /// <summary>The names of the events that the server has tried to log.</summary>
        public ConcurrentQueue<string> Events { get; } = new ConcurrentQueue<string>();

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }

        sealed class Logger : ILogger
        {
            readonly FailingLoggerFactory _factory;

            public Logger(FailingLoggerFactory factory)
            {
                _factory = factory;
            }

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                _factory.Events.Enqueue(eventId.Name ?? string.Empty);

                if (_factory._failingEvent == null || _factory._failingEvent == eventId.Name)
                {
                    throw new InvalidOperationException($"the log entry {eventId.Name} could not be written");
                }
            }
        }
    }

    /// <summary>
    /// A meter factory of one test, with what has been reported to its meters. Every server of the process reports to
    /// the meter of the library, so a test that looked at that one would see the sessions of the other tests.
    /// </summary>
    internal sealed class TestMeterFactory : IMeterFactory
    {
        readonly List<Meter> _meters = new List<Meter>();
        readonly MeterListener _listener = new MeterListener();

        public TestMeterFactory()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                lock (_meters)
                {
                    if (_meters.Contains(instrument.Meter))
                    {
                        listener.EnableMeasurementEvents(instrument);
                    }
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) => Record(instrument, value, tags));
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) => Record(instrument, value, tags));
            _listener.Start();
        }

        public ConcurrentQueue<Measurement> Measurements { get; } = new ConcurrentQueue<Measurement>();

        public Meter Create(MeterOptions options)
        {
            lock (_meters)
            {
                var meter = _meters.FirstOrDefault(meter => meter.Name == options.Name);
                if (meter == null)
                {
                    meter = new Meter(options.Name, options.Version, options.Tags, this);
                    _meters.Add(meter);
                }

                return meter;
            }
        }

        public IEnumerable<Measurement> Of(string instrument) => Measurements.Where(measurement => measurement.Instrument == instrument);

        public double Sum(string instrument) => Of(instrument).Sum(measurement => measurement.Value);

        public void Dispose()
        {
            _listener.Dispose();

            lock (_meters)
            {
                _meters.ForEach(meter => meter.Dispose());
            }
        }

        void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            Measurements.Enqueue(new Measurement(instrument.Name, value, tags.ToArray().ToDictionary(tag => tag.Key, tag => tag.Value)));
        }

        internal sealed record Measurement(string Instrument, double Value, IReadOnlyDictionary<string, object?> Tags);
    }

    /// <summary>
    /// A listener for the metrics of one server that fails with every value that is reported to it.
    /// </summary>
    internal sealed class FailingMeterFactory : IMeterFactory
    {
        readonly MeterListener _listener = new MeterListener();
        readonly Lock _gate = new Lock();
        Meter? _meter;
        int _values;

        public FailingMeterFactory()
        {
            // every server of the process has a meter of this name, the listener fails for the one of this test only
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (ReferenceEquals(instrument.Meter, _meter))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };

            _listener.SetMeasurementEventCallback<long>((_, _, _, _) => Fail());
            _listener.SetMeasurementEventCallback<double>((_, _, _, _) => Fail());
            _listener.Start();
        }

        /// <summary>The number of values that the server has tried to report.</summary>
        public int Values => Volatile.Read(ref _values);

        public Meter Create(MeterOptions options)
        {
            lock (_gate)
            {
                return _meter ??= new Meter(options.Name, options.Version, options.Tags, this);
            }
        }

        public void Dispose()
        {
            _listener.Dispose();
            _meter?.Dispose();
        }

        void Fail()
        {
            Interlocked.Increment(ref _values);

            throw new InvalidOperationException("the value could not be exported");
        }
    }

    /// <summary>
    /// Collects the activities of the servers. All servers of the process report to the same source, a test picks its own by the port.
    /// </summary>
    internal sealed class ActivityRecorder : IDisposable
    {
        readonly ActivityListener _listener;

        public ActivityRecorder()
        {
            _listener = new ActivityListener
            {
                ShouldListenTo = source => source.Name == SmtpServerDiagnostics.ActivitySourceName,
                Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                ActivityStopped = activity => Stopped.Enqueue(activity),
            };

            ActivitySource.AddActivityListener(_listener);
        }

        public ConcurrentQueue<Activity> Stopped { get; } = new ConcurrentQueue<Activity>();

        public Activity? SessionOf(int port)
        {
            return Stopped.FirstOrDefault(activity => activity.OperationName == "SMTP session" && Equals(activity.GetTagItem("server.port"), port));
        }

        public void Dispose() => _listener.Dispose();
    }
}
