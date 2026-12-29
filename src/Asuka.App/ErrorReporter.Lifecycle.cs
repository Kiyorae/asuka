using Sentry;

namespace Asuka.App;

internal sealed partial class ErrorReporter
{
    private readonly object _gate = new();
    private SentryId _sessionId;
    private DateTimeOffset _sessionStart;
    private int _sequence;
    private int _errors;
    private bool _started;
    private bool _disposed;
    private Timer? _timer;

    internal void StartLifecycle()
    {
        lock (_gate)
        {
            if (_disposed || _started) return;
            _started = true;
            if (_enabled) StartSession();
        }
    }

    private void StartSession()
    {
        _sessionId = SentryId.Create();
        _sessionStart = DateTimeOffset.UtcNow;
        _sequence = _errors = 0;
        UpdateSession(null);
        _timer = new Timer(_ => FlushLogs(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
    }

    private void UpdateSession(SessionEndStatus? status)
    {
        try
        {
            // No persistent distinct ID, IP or user agent. Each run starts a fresh session.
            _client.CaptureSession(new SessionUpdate(_sessionId, null, _sessionStart, Release,
                EnvironmentName, null, null, _errors, _sequence == 0, DateTimeOffset.UtcNow, _sequence++, status));
        }
        catch (Exception) { /* Telemetry must not interrupt startup or shutdown. */ }
    }

    private void RecordError(bool fatal, Fault? fault)
    {
        lock (_gate)
        {
            if (!_started || !_enabled) return;
            if (++_errors == 1 && !fatal) UpdateSession(null);
            Enqueue(fatal ? "fatal" : "error", fault is null ? "app.exception" : "protocol.failure", fault);
        }
    }

    private void ResetSession()
    {
        _timingScope = new object();
        _timer?.Dispose();
        _timer = null;
        _pending.Clear();
        _lastFault.Clear();
    }

    internal void EndSession(SessionEndStatus status = SessionEndStatus.Exited)
    {
        lock (_gate)
        {
            if (_disposed) return;
            if (_started && _enabled)
            {
                FlushLogs();
                UpdateSession(status);
            }
            _started = false;
            ResetSession();
        }
        try { _client.FlushAsync(DrainTimeout).GetAwaiter().GetResult(); }
        catch (Exception) { /* Best effort during process exit. */ }
    }

    public void Dispose()
    {
        EndSession();
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _enabled = false;
            _client.Dispose();
        }
    }
}
