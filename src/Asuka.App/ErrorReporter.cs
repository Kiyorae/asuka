using System.Diagnostics;
using System.Runtime.CompilerServices;
using Sentry;
using Sentry.Extensibility;
using Sentry.Protocol;

namespace Asuka.App;

/// <summary>Owns a private SDK client so automatic integrations cannot forward raw exceptions.</summary>
internal sealed partial class ErrorReporter : IDisposable
{
    private const string DefaultDsn = "https://1bd1b31cea9f778509c66c387240a194@o4505203476660224.ingest.us.sentry.io/4512673038270464";

#if DEBUG
    private const string EnvironmentName = "development";
    private const double TraceSampleRate = 1.0;
#else
    private const string EnvironmentName = "production";
    private const double TraceSampleRate = 0.1;
#endif
    private static readonly TimeSpan DrainTimeout = TimeSpan.FromSeconds(2);
    private static readonly string[] ProtocolTags = ["asuka.protocol", "asuka.transport", "asuka.failure", "asuka.direction"];
    private static readonly string Release = $"asuka@{typeof(ErrorReporter).Assembly.GetName().Version}";
    private readonly ConditionalWeakTable<Exception, object> _reported = new();
    private readonly SentryClient _client;
    private volatile bool _enabled = true;
    internal bool Enabled => _enabled;
    private string? _optOutPath;

    private ErrorReporter(SentryOptions options)
    {
        options.SetBeforeSendTransaction(transaction =>
        {
            if (transaction.Name is not ("workspace.open" or "session.start")) return null;
            foreach (var key in transaction.Contexts.Keys.Where(key => key != "trace").ToArray())
                transaction.Contexts.Remove(key);
            transaction.User = new SentryUser();
            transaction.Request = new SentryRequest();
            return transaction;
        });
        _client = new SentryClient(options);
    }

    internal static ErrorReporter? CreateForDesktop(string? dsn, Func<string> getSettingsPath,
        Func<HttpMessageHandler>? handler = null)
    {
        try
        {
            var path = Path.Combine(Path.GetDirectoryName(getSettingsPath())!, "sentry.disabled");
            bool enabled;
            try
            {
                _ = File.GetAttributes(path);
                enabled = false;
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                enabled = true;
            }
            var reporter = Create(dsn ?? DefaultDsn, handler);
            if (reporter is null) return null;
            reporter._optOutPath = path;
            reporter._enabled = enabled;
            return reporter;
        }
        catch (Exception)
        {
            // If the local privacy preference cannot be read, leave reporting off.
            return null;
        }
    }

    internal void SetEnabled(bool enabled)
    {
        if (_disposed || _enabled == enabled) return;
        if (_optOutPath is null) throw new InvalidOperationException("No local diagnostics preference.");
        if (enabled)
        {
            File.Delete(_optOutPath);
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_optOutPath)!);
            File.WriteAllText(_optOutPath, string.Empty);
        }
        lock (_gate)
        {
            _enabled = enabled;
            if (!enabled) ResetSession();
            else if (_started) StartSession();
        }
    }

    internal static ErrorReporter? Create(string? dsn, Func<HttpMessageHandler>? handler = null)
    {
        if (string.IsNullOrWhiteSpace(dsn) || !Uri.TryCreate(dsn, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
            || string.IsNullOrWhiteSpace(uri.UserInfo)) return null;

        try
        {
            var options = new SentryOptions
            {
                Dsn = dsn,
                SendDefaultPii = false,
                IsEnvironmentUser = false,
                AutoSessionTracking = false,
                SendClientReports = false,
                AttachStacktrace = false,
                MaxBreadcrumbs = 0,
                ReportAssembliesMode = ReportAssembliesMode.None,
                DisableFileWrite = true,
                ShutdownTimeout = DrainTimeout,
                Release = Release,
                Environment = EnvironmentName,
                TracesSampleRate = TraceSampleRate,
                TracePropagationTargets = [],
            };
            if (handler is not null) options.CreateHttpMessageHandler = handler;
            // Drop SDK-enriched context (device, user, environment, request and breadcrumb data).
            options.SetBeforeSend(e =>
            {
                var clean = new SentryEvent
                {
                    SentryExceptions = e.SentryExceptions,
                    Level = e.Level,
                    Release = Release,
                    Platform = "csharp",
                    Environment = EnvironmentName,
                };
                foreach (var key in ProtocolTags)
                    if (e.Tags.TryGetValue(key, out var value)) clean.SetTag(key, value);
                if (clean.Tags.TryGetValue("asuka.failure", out var kind))
                    clean.Fingerprint = ["{{ default }}", clean.Tags["asuka.protocol"], clean.Tags["asuka.transport"], kind];
                return clean;
            });
            return new ErrorReporter(options);
        }
        catch (Exception)
        {
            // Invalid or unavailable telemetry must never block startup.
            return null;
        }
    }

    internal enum Startup { Workspace, Session }

    internal Action? BeginStartup(Startup startup, double sampleRate = TraceSampleRate)
    {
        if (!_enabled || Random.Shared.NextDouble() >= sampleRate) return null;
        var name = startup == Startup.Workspace ? "workspace.open" : "session.start";
        // Isolate timing from ambient spans, URLs and user data.
        var trace = new TransactionTracer(DisabledHub.Instance, new TransactionContext(name, name, isSampled: true));
        return () =>
        {
            if (!_enabled || trace.IsFinished) return;
            try
            {
                trace.Finish();
                _client.CaptureTransaction(new SentryTransaction(trace)
                {
                    Release = Release,
                    Environment = EnvironmentName,
                });
            }
            catch (Exception)
            {
                // A timing failure must not undo a successful workspace or session start.
            }
        };
    }

    internal void Capture(Exception error, bool fatal = false) => CaptureCore(error, fatal, null);

    private void CaptureCore(Exception? error, bool fatal, Fault? fault)
    {
        if (!_enabled || error is OperationCanceledException && !fatal) return;
        try
        {
            if (error is null || _reported.TryAdd(error, new object()))
            {
                RecordError(fatal, fault);
                // Do not pass the exception, its message, Data, or the local log summary to the SDK.
                var trace = new SentryStackTrace();
                var frames = error is null ? [] : new StackTrace(error, true).GetFrames();
                foreach (var frame in frames.Take(64).Reverse())
                {
                    var method = frame.GetMethod();
                    if (method?.DeclaringType is not { } type || type.Assembly.IsDynamic) continue;
                    if (type.Assembly != typeof(ErrorReporter).Assembly &&
                        type.Assembly.GetName().Name is not ("Asuka.Core" or "Asuka.Protocols")) continue;
                    trace.Frames.Add(new SentryStackFrame
                    {
                        Module = type.IsGenericType ? type.GetGenericTypeDefinition().FullName : type.FullName,
                        Function = method.Name,
                        LineNumber = frame.GetFileLineNumber() is > 0 and var line ? line : null,
                        InApp = true,
                    });
                }

                var report = new SentryEvent
                {
                    Level = fatal ? SentryLevel.Fatal : SentryLevel.Error,
                    SentryExceptions = [new SentryException
                    {
                        Type = error?.GetType().Name ?? $"Protocol{fault!.Kind}Failure",
                        Value = "[Filtered]",
                        Stacktrace = trace.Frames.Count == 0 ? null : trace,
                    }],
                };
                if (fault is not null)
                {
                    report.SetTag("asuka.protocol", fault.Protocol);
                    report.SetTag("asuka.transport", fault.Transport);
                    report.SetTag("asuka.failure", fault.Kind.ToString());
                    report.SetTag("asuka.direction", fault.Direction);
                }
                _client.CaptureEvent(report);
            }
        }
        catch (Exception)
        {
            // Never recurse into the application's error path.
        }
        finally
        {
            if (fatal) EndSession(SessionEndStatus.Crashed);
        }
    }

}
