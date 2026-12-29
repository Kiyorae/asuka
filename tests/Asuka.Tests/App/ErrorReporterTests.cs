using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Asuka.App;
using Asuka.Protocols;
using Asuka.Tests.Protocols;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Asuka.Tests.App;

[TestClass]
public sealed class ErrorReporterTests
{
    [TestMethod]
    [DataRow(null)]
    [DataRow("")]
    [DataRow("off")]
    [DataRow("invalid")]
    [DataRow("http://key@example.invalid/1")]
    [DataRow("https://example.invalid/1")]
    public void UnconfiguredOrInvalidDsnDoesNotReport(string? dsn) =>
        Assert.IsNull(ErrorReporter.Create(dsn));

    [TestMethod]
    public void DesktopUsesBundledDsnAndRespectsExplicitOptOut()
    {
        string SettingsPath() => Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"), "startup.json");
        using var reporter = ErrorReporter.CreateForDesktop(null, SettingsPath);
        Assert.IsTrue(reporter?.Enabled);
        Assert.IsNull(ErrorReporter.CreateForDesktop("off", SettingsPath));
        Assert.IsNull(ErrorReporter.CreateForDesktop("invalid", SettingsPath));
    }

    [TestMethod]
    public void DesktopOptOutPersistsAcrossRestarts()
    {
        const string dsn = "https://public@example.invalid/1";
        var directory = Directory.CreateTempSubdirectory("asuka-diagnostics-");
        string SettingsPath() => Path.Combine(directory.FullName, "startup.json");
        try
        {
            using var first = ErrorReporter.CreateForDesktop(dsn, SettingsPath);
            Assert.IsNotNull(first);
            Assert.IsTrue(first.Enabled);
            first.SetEnabled(false);
            using var second = ErrorReporter.CreateForDesktop(dsn, SettingsPath);
            Assert.IsNotNull(second);
            Assert.IsFalse(second.Enabled);
            second.SetEnabled(true);
            using var third = ErrorReporter.CreateForDesktop(dsn, SettingsPath);
            Assert.IsTrue(third?.Enabled);
            Assert.IsNull(ErrorReporter.CreateForDesktop(dsn, () => throw new UnauthorizedAccessException()));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    [DataRow("Workspace", "workspace.open")]
    [DataRow("Session", "session.start")]
    [DataRow("OpenChat", "chat.open")]
    [DataRow("SendMessage", "message.send")]
    [DataRow("PrepareAttachment", "attachment.prepare")]
    public void TimingSendsOnlyTheNamedOperationAndTraceContext(string operation, string name)
    {
        var receiver = new Receiver();
        using (var reporter = ErrorReporter.Create("https://public@example.invalid/1", () => receiver))
        {
            Assert.IsNotNull(reporter);
            Assert.IsNull(reporter.BeginTiming(ErrorReporter.Operation.Session, 0));
            Assert.IsNull(reporter.BeginTiming((ErrorReporter.Operation)999, 1));
            var finish = reporter.BeginTiming(Enum.Parse<ErrorReporter.Operation>(operation), 1);
            Assert.IsNotNull(finish);
            finish();
            finish();
        }

        using var document = JsonDocument.Parse(receiver.Envelopes.Single().Split('\n')[2]);
        var payload = document.RootElement;
        Assert.AreEqual(name, payload.GetProperty("transaction").GetString());
        foreach (var context in payload.GetProperty("contexts").EnumerateObject())
            Assert.AreEqual("trace", context.Name);
        foreach (var key in new[] { "user", "server_name", "request", "extra", "breadcrumbs", "tags", "spans" })
        {
            if (payload.TryGetProperty(key, out var field))
                Assert.IsTrue(field.GetRawText() is "{}" or "[]" or "null", key);
        }
    }

    [TestMethod]
    public void ShutdownDrainsHandledErrorsWithoutSendingCancellations()
    {
        var receiver = new Receiver();
        using (var reporter = ErrorReporter.Create("https://public@example.invalid/1", () => receiver))
        {
            Assert.IsNotNull(reporter);
            reporter.Capture(new TaskCanceledException());
            reporter.Capture(new IOException("PRIVATE_PATH"));
        }

        var envelope = receiver.Envelopes.Single();
        Assert.DoesNotContain("PRIVATE_PATH", envelope);
        using var document = JsonDocument.Parse(envelope.Split('\n')[2]);
        Assert.AreEqual("error", document.RootElement.GetProperty("level").GetString());
        Assert.AreEqual("IOException", document.RootElement.GetProperty("exception")
            .GetProperty("values")[0].GetProperty("type").GetString());
    }

    [TestMethod]
    public void OnlySanitizedEventsReachTheTransport()
    {
        var receiver = new Receiver();
        using var reporter = ErrorReporter.Create("https://public@example.invalid/1", () => receiver);
        Assert.IsNotNull(reporter);
        reporter.Capture(new OperationCanceledException());
        try
        {
            throw new InvalidOperationException(@"C:\Users\PRIVATE_USERNAME\file?token=PRIVATE_KEY",
                new IOException("PRIVATE_CHAT"));
        }
        catch (InvalidOperationException error)
        {
            error.Data["Authorization"] = "PRIVATE_BEARER";
            reporter.Capture(error, fatal: true);
            reporter.Capture(error, fatal: true);
        }

        Assert.HasCount(1, receiver.Envelopes);
        var envelope = receiver.Envelopes.Single();
        Assert.DoesNotContain("PRIVATE_", envelope);
        Assert.DoesNotContain("ErrorReporterTests.cs", envelope);
        using var document = JsonDocument.Parse(envelope.Split('\n')[2]);
        var payload = document.RootElement;
        Assert.AreEqual("fatal", payload.GetProperty("level").GetString());
        var exception = payload.GetProperty("exception").GetProperty("values")[0];
        Assert.AreEqual("InvalidOperationException", exception.GetProperty("type").GetString());
        Assert.AreEqual("[Filtered]", exception.GetProperty("value").GetString());
        Assert.Contains(nameof(OnlySanitizedEventsReachTheTransport), exception.GetRawText());
        foreach (var key in new[] { "user", "server_name", "request", "contexts", "extra", "breadcrumbs", "modules", "threads" })
            Assert.IsFalse(payload.TryGetProperty(key, out _), key);
    }

    [TestMethod]
    public void LifecycleBuffersRedactedLogsAndFinishesAnonymousSession()
    {
        var receiver = new Receiver();
        using (var reporter = ErrorReporter.Create("https://public@example.invalid/1", () => receiver))
        {
            Assert.IsNotNull(reporter);
            reporter.StartLifecycle();
            reporter.StartLifecycle();
            reporter.Log("Lifecycle", "Launching");
            reporter.Log("PRIVATE_CATEGORY", "PRIVATE_CHAT");
            reporter.Log("Lifecycle", "Stopped");
        }
        var sessions = receiver.Payloads("session");
        Assert.HasCount(2, sessions);
        Assert.IsTrue(sessions[0].GetProperty("init").GetBoolean());
        Assert.AreEqual("exited", sessions[1].GetProperty("status").GetString());
        Assert.AreEqual(sessions[0].GetProperty("sid").GetString(), sessions[1].GetProperty("sid").GetString());
        Assert.IsFalse(sessions[0].TryGetProperty("did", out _));
        var logs = receiver.Payloads("log").Single().GetProperty("items");
        Assert.AreEqual("app.launching", logs[0].GetProperty("body").GetString());
        Assert.AreEqual("app.stopped", logs[2].GetProperty("body").GetString());
        Assert.DoesNotContain("PRIVATE_", string.Join("", receiver.Envelopes));
    }

    [TestMethod]
    public void ProtocolIssuesAreTaggedThrottledAndSeparateFromRawTraffic()
    {
        var receiver = new Receiver();
        using (var reporter = ErrorReporter.Create("https://public@example.invalid/1", () => receiver))
        {
            Assert.IsNotNull(reporter);
            reporter.StartLifecycle();
            for (var i = 0; i < 8; i++)
            {
                reporter.Protocol(ProtocolKind.QqOfficial, TransportMode.BotApiService, ProtocolFailureKind.None,
                    TrafficDirection.InboundCall);
                reporter.Protocol(ProtocolKind.QqOfficial, TransportMode.BotApiService, ProtocolFailureKind.HttpServer,
                    TrafficDirection.Reply);
            }
            var error = new IOException("PRIVATE_ENDPOINT");
            reporter.Protocol(ProtocolKind.OneBotV11, TransportMode.WebSocketClient, ProtocolFailureKind.Connect, error: error);
            reporter.Capture(error);
            reporter.Protocol(ProtocolKind.Milky, TransportMode.MilkyService, ProtocolFailureKind.Stop,
                error: new OperationCanceledException());
        }
        var errors = receiver.Payloads("event");
        Assert.HasCount(2, errors);
        var tags = errors.Single(e => e.GetProperty("tags").GetProperty("asuka.failure").GetString() == "HttpServer")
            .GetProperty("tags");
        Assert.AreEqual("QQ Official", tags.GetProperty("asuka.protocol").GetString());
        Assert.AreEqual("Reply", tags.GetProperty("asuka.direction").GetString());
        var logs = receiver.Payloads("log").Single().GetProperty("items");
        Assert.AreEqual(3, logs.GetArrayLength());
        Assert.AreEqual(8, logs[1].GetProperty("attributes").GetProperty("asuka.count").GetProperty("value").GetInt32());
        Assert.DoesNotContain("PRIVATE_", string.Join("", receiver.Envelopes));
    }

    [TestMethod]
    public async Task HttpSessionReportsEarlyProtocolFailureWithoutRequestData()
    {
        var receiver = new Receiver();
        await using var fixture = new ProtocolTestFixture();
        await fixture.SeedGroupAsync();
        var settings = new ConnectionSettings
        {
            Host = "127.0.0.1",
            Port = ProtocolTestFixture.ReserveEphemeralPort(),
            Transport = TransportMode.OneBotHttpServer,
            AccessToken = "PRIVATE_TOKEN",
        };
        var protocol = new OneBotProtocol(OneBotVersion.V11, ProtocolTestFixture.SelfId, fixture.Platform, fixture.Media);
        using (var reporter = ErrorReporter.Create("https://public@example.invalid/1", () => receiver))
        {
            Assert.IsNotNull(reporter);
            reporter.StartLifecycle();
            await using var session = new ProtocolSession(protocol, fixture.Platform, settings, fixture.Assets);
            session.ProtocolFailed += (_, failure) => reporter.Protocol(ProtocolKind.OneBotV11,
                settings.Transport, failure.Kind, failure.Direction, failure.Error);
            session.ProtocolFailed += (_, _) => throw new InvalidOperationException("Observer failure");
            await session.StartAsync();
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
            using var response = await http.GetAsync($"http://127.0.0.1:{settings.Port}/get_login_info?PRIVATE_QUERY=1");
            Assert.AreEqual(HttpStatusCode.Unauthorized, response.StatusCode);
        }
        var report = receiver.Payloads("event").Single();
        Assert.AreEqual("HttpClient", report.GetProperty("tags").GetProperty("asuka.failure").GetString());
        Assert.DoesNotContain("PRIVATE_", string.Join("", receiver.Envelopes));
        Assert.DoesNotContain("get_login_info", string.Join("", receiver.Envelopes));
    }

    [TestMethod]
    public void ReEnablingDiagnosticsDoesNotResumeOldTimings()
    {
        var directory = Directory.CreateTempSubdirectory("asuka-timings-");
        try
        {
            var receiver = new Receiver();
            using (var reporter = ErrorReporter.CreateForDesktop("https://public@example.invalid/1",
                () => Path.Combine(directory.FullName, "startup.json"), () => receiver))
            {
                Assert.IsNotNull(reporter);
                var finish = reporter.BeginTiming(ErrorReporter.Operation.SendMessage, 1);
                Assert.IsNotNull(finish);
                reporter.SetEnabled(false);
                reporter.SetEnabled(true);
                finish();
            }
            Assert.IsEmpty(receiver.Envelopes);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void DisablingDiagnosticsDropsBufferedLogsAndStopsSessionUpdates()
    {
        var directory = Directory.CreateTempSubdirectory("asuka-diagnostics-");
        try
        {
            var receiver = new Receiver();
            using (var reporter = ErrorReporter.CreateForDesktop("https://public@example.invalid/1",
                () => Path.Combine(directory.FullName, "startup.json"), () => receiver))
            {
                Assert.IsNotNull(reporter);
                reporter.StartLifecycle();
                reporter.Log("Lifecycle", "Launching");
                reporter.SetEnabled(false);
                reporter.Log("Lifecycle", "Window shown");
                reporter.Capture(new InvalidOperationException());
                reporter.Protocol(ProtocolKind.OneBotV12, TransportMode.OneBotHttpServer, ProtocolFailureKind.Reply);
                Assert.IsNull(reporter.BeginTiming(ErrorReporter.Operation.Workspace));
            }
            Assert.HasCount(1, receiver.Payloads("session"));
            Assert.HasCount(1, receiver.Envelopes);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void FatalExceptionClosesSessionOnceAndFlushesBeforeDispose()
    {
        var receiver = new Receiver();
        using var reporter = ErrorReporter.Create("https://public@example.invalid/1", () => receiver);
        Assert.IsNotNull(reporter);
        reporter.StartLifecycle();
        var error = new InvalidOperationException("PRIVATE_EXCEPTION");
        reporter.Capture(error, fatal: true);
        reporter.Capture(error, fatal: true);
        var sessions = receiver.Payloads("session");
        Assert.HasCount(2, sessions);
        Assert.AreEqual("crashed", sessions.Last().GetProperty("status").GetString());
        Assert.AreEqual(1, sessions.Last().GetProperty("errors").GetInt32());
        Assert.HasCount(1, receiver.Payloads("event"));
        Assert.HasCount(1, receiver.Payloads("log"));
    }

    [TestMethod]
    [DataRow("ok", 0, ProtocolFailureKind.None)]
    [DataRow("async", 1, ProtocolFailureKind.None)]
    [DataRow("failed", 0, ProtocolFailureKind.Reply)]
    [DataRow("ok", 1404, ProtocolFailureKind.Reply)]
    public void ProtocolClassificationPreservesAsyncAcknowledgements(string status, int code, ProtocolFailureKind expected)
    {
        var entry = new TrafficEntry(TrafficDirection.Reply, "PRIVATE_ACTION",
            new JsonObject { ["status"] = status, ["retcode"] = code });
        Assert.AreEqual(expected, ProtocolFailure.Classify(entry));
        Assert.AreEqual(ProtocolFailureKind.Parse, ProtocolFailure.Classify(
            new TrafficEntry(TrafficDirection.InboundCall, "Unparseable frame", "PRIVATE_TEXT")));
    }

    private sealed class Receiver : HttpMessageHandler
    {
        public List<string> Envelopes { get; } = [];

        public List<JsonElement> Payloads(string type)
        {
            var payloads = new List<JsonElement>();
            foreach (var envelope in Envelopes)
            {
                var lines = envelope.Split('\n');
                for (var i = 1; i + 1 < lines.Length; i += 2)
                {
                    using var header = JsonDocument.Parse(lines[i]);
                    if (header.RootElement.GetProperty("type").GetString() == type)
                        payloads.Add(JsonSerializer.Deserialize<JsonElement>(lines[i + 1]));
                }
            }
            return payloads;
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content!;
            await using var stream = await body.ReadAsStreamAsync(cancellationToken);
            await using var decoded = body.Headers.ContentEncoding.Contains("gzip")
                ? new GZipStream(stream, CompressionMode.Decompress) : stream;
            using var reader = new StreamReader(decoded, Encoding.UTF8);
            Envelopes.Add(await reader.ReadToEndAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") };
        }
    }
}
