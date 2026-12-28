using System.Text.Json;
using Asuka.Protocols;
using Sentry;
using Sentry.Extensibility;
using Sentry.Protocol.Envelopes;

namespace Asuka.App;

internal sealed partial class ErrorReporter
{
    private sealed record Fault(string Protocol, string Transport, ProtocolFailureKind Kind, string Direction);
    private sealed record LogKey(string Level, string Body, Fault? Fault);
    private sealed record LogEntry(LogKey Key, DateTimeOffset Time, int Count);
    private readonly Dictionary<Fault, long> _lastFault = [];
    private readonly List<LogEntry> _pending = [];

    // Only fixed labels cross the diagnostics boundary. Never accept a detail, URL or payload here.
    internal void Log(string category, string summary)
    {
        var body = (category, summary) switch
        {
            ("Lifecycle", "Launching") => "app.launching",
            ("Lifecycle", "Window shown") => "window.shown",
            ("Lifecycle", "Window closing") => "window.closing",
            ("Lifecycle", "Stopping") => "app.stopping",
            ("Lifecycle", "Stopped") => "app.stopped",
            ("Lifecycle", "Activated") => "window.activated",
            ("Lifecycle", "Deactivated") => "window.deactivated",
            ("Lifecycle", "Restarting") => "app.restarting",
            ("Lifecycle", "Restart failed") => "app.restart_failed",
            ("Lifecycle", "Startup failed") => "app.startup_failed",
            ("App", "Ready") => "workspace.ready",
            ("Demo", "Ready") => "demo.ready",
            ("Settings", "Saved") => "settings.saved",
            ("Settings", "Demo setting unavailable") => "settings.unavailable",
            ("Credentials", "Restore unavailable") => "credentials.unavailable",
            ("Storage", "Legacy migration") => "storage.migration",
            ("Attachment", "Prepared") => "attachment.prepared",
            ("Navigation", "Page opened") => "navigation.opened",
            ("MCP", "Started") => "mcp.started",
            ("MCP", "Stopped") => "mcp.stopped",
            ("MCP", "Tool completed") => "mcp.tool_completed",
            ("MCP", "Tool rejected") => "mcp.tool_rejected",
            ("MCP", "Tool failed") => "mcp.tool_failed",
            ("MCP", "Token rotated") => "mcp.token_rotated",
            ("MCP", _) => "mcp.configuration",
            ("Connection", "Restart requested") => "connection.restart",
            ("Connection", "Started") => "connection.started",
            ("Connection", "Stopped") => "connection.stopped",
            ("Connection", "Idle") => "connection.idle",
            ("Connection", "Connecting") => "connection.connecting",
            ("Connection", "Listening") => "connection.listening",
            ("Connection", "Ready") => "connection.ready",
            ("Connection", "Connected") => "connection.connected",
            ("Connection", "Failed") => "connection.failed",
            ("Error", _) => null, // CaptureCore already records the deduplicated error.
            _ => "app.activity",
        };
        if (body is null) return;
        var level = body.EndsWith("failed", StringComparison.Ordinal) ? "error"
            : body.EndsWith("unavailable", StringComparison.Ordinal) ? "warn" : "info";
        lock (_gate) Enqueue(level, body);
    }

    internal void Protocol(ProtocolKind protocol, TransportMode transport, ProtocolFailureKind kind,
        TrafficDirection? direction = null, Exception? error = null)
    {
        if (!_enabled || error is OperationCanceledException) return;
        var fault = new Fault(protocol.DisplayName(), protocol.SelectTransport(transport).ToString(), kind,
            direction?.ToString() ?? "Session");
        lock (_gate)
        {
            if (!_started || !_enabled) return;
            if (kind == ProtocolFailureKind.None)
            {
                Enqueue("info", "protocol.traffic", fault);
                return;
            }
            // Count all occurrences but report at most one issue per failure key per minute.
            var now = System.Environment.TickCount64;
            if (_lastFault.TryGetValue(fault, out var last) && now - last < 60_000)
            {
                if (error is not null) _reported.TryAdd(error, new object());
                Enqueue("error", "protocol.failure", fault);
                return;
            }
            _lastFault[fault] = now;
        }
        CaptureCore(error, false, fault);
    }

    private void Enqueue(string level, string body, Fault? fault = null)
    {
        if (!_started || !_enabled) return;
        var key = new LogKey(level, body, fault);
        if (fault is not null && _pending.FindIndex(item => item.Key == key) is >= 0 and var index)
        {
            var entry = _pending[index];
            _pending[index] = entry with { Count = entry.Count + 1 };
            return;
        }
        _pending.Add(new LogEntry(key, DateTimeOffset.UtcNow, 1));
        if (_pending.Count >= 100) FlushLogs();
    }

    private void FlushLogs()
    {
        lock (_gate)
        {
            if (!_enabled || _pending.Count == 0) return;
            try
            {
                // Use the private SDK transport so no global logging integration can collect raw text.
                var headers = new Dictionary<string, object?>
                {
                    ["type"] = "log",
                    ["item_count"] = _pending.Count,
                    ["content_type"] = "application/vnd.sentry.items.log+json",
                };
                var payload = new LogPayload(_pending, _sessionId.ToString());
                _client.CaptureEnvelope(new Envelope(new Dictionary<string, object?>(),
                    [new EnvelopeItem(headers, payload)]));
            }
            catch (Exception) { /* Never log transport errors back into this queue. */ }
            finally { _pending.Clear(); }
        }
    }

    private sealed class LogPayload(List<LogEntry> entries, string traceId) : ISerializable
    {
        private readonly byte[] _bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            items = entries.Select(entry => new
            {
                timestamp = (entry.Time - DateTimeOffset.UnixEpoch).TotalSeconds,
                trace_id = traceId,
                level = entry.Key.Level,
                severity_number = entry.Key.Level switch { "fatal" => 21, "error" => 17, "warn" => 13, _ => 9 },
                body = entry.Key.Body,
                attributes = Attributes(entry),
            }),
        });

        private static Dictionary<string, object> Attributes(LogEntry entry)
        {
            static object Text(string value) => new { type = "string", value };
            var attributes = new Dictionary<string, object>
            {
                ["sentry.environment"] = Text(EnvironmentName),
                ["sentry.release"] = Text(Release),
                ["sentry.sdk.name"] = Text("sentry.dotnet"),
                ["sentry.sdk.version"] = Text(typeof(SentryClient).Assembly.GetName().Version!.ToString(3)),
                ["asuka.count"] = new { type = "integer", value = entry.Count },
            };
            if (entry.Key.Fault is { } fault)
            {
                attributes["asuka.protocol"] = Text(fault.Protocol);
                attributes["asuka.transport"] = Text(fault.Transport);
                attributes["asuka.direction"] = Text(fault.Direction);
                if (fault.Kind != ProtocolFailureKind.None)
                    attributes["asuka.failure"] = Text(fault.Kind.ToString());
            }
            return attributes;
        }

        public void Serialize(Stream stream, IDiagnosticLogger? logger) => stream.Write(_bytes);
        public Task SerializeAsync(Stream stream, IDiagnosticLogger? logger, CancellationToken cancellationToken) =>
            stream.WriteAsync(_bytes, cancellationToken).AsTask();
    }
}
