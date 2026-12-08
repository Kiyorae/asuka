using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Asuka.Core;
using Asuka.Protocols;

namespace Asuka.Tests.Protocols;

[TestClass]
public sealed class BotApiGatewayTests
{
    [TestMethod]
    public async Task IdentifyAtCapacityEvictsTheOldestDetachedSessionAndKeepsLiveSubscribers()
    {
        await using var host = new GatewayHost(ProtocolKind.Discord);
        await host.StartAsync();
        using var active = await host.ConnectAsync();
        await host.IdentifyAsync(active, 0);
        var disconnected = new List<string>();
        for (var i = 0; i < 64; i++)
        {
            using var transient = await host.ConnectAsync();
            disconnected.Add((string)(await host.IdentifyAsync(transient, 0))["session_id"]!);
            await transient.CloseAsync(WebSocketCloseStatus.InvalidMessageType, null, host.Token);
        }
        await host.ExpectInvalidResumeAsync(disconnected[0], 1);
        using var retained = await host.ConnectAsync();
        await host.ResumeAsync(retained, disconnected[1], 1);
        await host.DispatchAsync(retained, "RESUMED", 2);
        await host.EmitAsync("INTERACTION_CREATE", new JsonObject());
        await host.DispatchAsync(active, "INTERACTION_CREATE", 2);
    }

    [TestMethod]
    public async Task DiscordReadyAndMessageVisibilityArePerSubscriber()
    {
        await using var host = new GatewayHost(ProtocolKind.Discord);
        await host.StartAsync();
        using var limited = await host.ConnectAsync();
        using var full = await host.ConnectAsync();
        await host.HeartbeatAsync(limited);
        var ready = await host.IdentifyAsync(full, 1 | (1 << 9) | (1 << 15));
        Assert.AreEqual(10, (int)ready["v"]!);
        Assert.AreEqual(host.Uri.AbsoluteUri, (string?)ready["resume_gateway_url"]);
        Assert.AreEqual(host.Settings.ApplicationId, (string?)ready["application"]!["id"]);
        Assert.AreEqual(ProtocolTestFixture.GroupId, (string?)ready["guilds"]![0]!["id"]);
        Assert.IsTrue((bool)ready["guilds"]![0]!["unavailable"]!);
        var guild = await host.DispatchAsync(full, "GUILD_CREATE", 2);
        Assert.AreEqual(2, (int)guild["member_count"]!);
        Assert.HasCount(1, guild["members"]!.AsArray());
        Assert.AreEqual(ProtocolTestFixture.SelfId, (string?)guild["members"]![0]!["user"]!["id"]);

        await host.IdentifyAsync(limited, (1 << 9) | (1 << 12));
        var body = new JsonObject
        {
            ["guild_id"] = ProtocolTestFixture.GroupId,
            ["content"] = "guild message",
            ["poll"] = new JsonObject(),
            ["attachments"] = new JsonArray("attachment"),
            ["message_snapshots"] = new JsonArray("snapshot"),
            ["referenced_message"] = new JsonObject { ["content"] = "reply" },
        };
        await host.EmitAsync("GUILD_MEMBER_REMOVE", new JsonObject());
        await host.EmitAsync("MESSAGE_UPDATE", body);
        var redacted = await host.DispatchAsync(limited, "MESSAGE_UPDATE", 2);
        Assert.AreEqual("", (string?)redacted["content"]);
        Assert.AreEqual("", (string?)redacted["referenced_message"]!["content"]);
        Assert.IsFalse(redacted.ContainsKey("poll"));
        Assert.IsEmpty(redacted["attachments"]!.AsArray());
        Assert.IsEmpty(redacted["message_snapshots"]!.AsArray());
        Assert.IsTrue(JsonNode.DeepEquals(body, await host.DispatchAsync(full, "MESSAGE_UPDATE", 3)));
        var mention = new JsonObject
        {
            ["guild_id"] = "guild",
            ["content"] = "mention",
            ["mentions"] = new JsonArray(new JsonObject { ["id"] = ProtocolTestFixture.SelfId })
        };
        await host.EmitAsync("MESSAGE_CREATE", mention);
        Assert.IsTrue(JsonNode.DeepEquals(mention, await host.DispatchAsync(limited, "MESSAGE_CREATE", 3)));
        await host.DispatchAsync(full, "MESSAGE_CREATE", 4);
        await host.EmitAsync("MESSAGE_CREATE", new JsonObject { ["content"] = "private" });
        Assert.AreEqual("private", (string?)(await host.DispatchAsync(limited, "MESSAGE_CREATE", 4))["content"]);
        await host.HeartbeatAsync(full);
    }

    [TestMethod]
    public async Task QqSeparatesGroupGuildAndMemberIntentsAndPreservesEventIds()
    {
        await using var host = new GatewayHost(ProtocolKind.QqOfficial);
        await host.StartAsync();
        using var group = await host.ConnectAsync();
        using var guild = await host.ConnectAsync();
        var ready = await host.IdentifyAsync(group, 1 << 25);
        Assert.AreEqual(1, (int)ready["version"]!);
        await host.IdentifyAsync(guild, (1 << 1) | (1 << 9) | (1 << 30));
        string[] groupEvents = ["C2C_MESSAGE_CREATE", "GROUP_AT_MESSAGE_CREATE", "FRIEND_ADD", "GROUP_DEL_ROBOT"];
        string[] guildEvents = ["GUILD_MEMBER_ADD", "MESSAGE_CREATE", "AT_MESSAGE_CREATE", "PUBLIC_MESSAGE_DELETE"];
        foreach (var name in groupEvents.Concat(guildEvents).Append("GROUP_MEMBER_ADD").Append("UNKNOWN"))
        {
            await host.Api.DeliverAsync(new OutboundFrame(new JsonObject
            {
                ["t"] = name,
                ["d"] = new JsonObject { ["content"] = "text" },
                ["id"] = "event-id",
            }, name), host.Token);
        }
        foreach (var (socket, names) in new[] { (group, groupEvents), (guild, guildEvents) })
        {
            for (var i = 0; i < names.Length; i++)
            {
                var packet = await host.ReadAsync(socket);
                Assert.AreEqual(names[i], (string?)packet["t"]);
                Assert.AreEqual(i + 2, (int)packet["s"]!);
                Assert.AreEqual("event-id", (string?)packet["id"]);
                Assert.AreEqual("text", (string?)packet["d"]!["content"]);
            }
            await host.HeartbeatAsync(socket);
        }
    }

    [TestMethod]
    [DataRow(ProtocolKind.Discord)]
    [DataRow(ProtocolKind.QqOfficial)]
    public async Task ResumeReplaysFullWindowRejectsStaleAndUnofferedSequences(ProtocolKind kind)
    {
        await using var host = new GatewayHost(kind);
        await host.StartAsync();
        using var first = await host.ConnectAsync();
        var id = (string)(await host.IdentifyAsync(first, 1 << 9))["session_id"]!;
        await host.ExpectInvalidResumeAsync(id, 2);
        await first.CloseAsync(WebSocketCloseStatus.InvalidMessageType, null, host.Token);
        for (var i = 0; i < 128; i++)
            await host.EmitAsync("MESSAGE_CREATE", new JsonObject { ["guild_id"] = "group", ["id"] = i });
        await host.ExpectInvalidResumeAsync(id, 0);
        await host.ExpectInvalidResumeAsync(id, 2);
        using var resumed = await host.ConnectAsync();
        await host.ResumeAsync(resumed, id, 1);
        for (var i = 0; i < 128; i++)
        {
            var data = await host.DispatchAsync(resumed, "MESSAGE_CREATE", i + 2);
            Assert.AreEqual(i, (int)data["id"]!);
            if (i == 0) await host.EmitAsync("MESSAGE_CREATE", new JsonObject { ["guild_id"] = "live" });
        }
        await host.DispatchAsync(resumed, "RESUMED", 130);
        Assert.AreEqual("live", (string?)(await host.DispatchAsync(resumed, "MESSAGE_CREATE", 131))["guild_id"]);
        using var replacement = await host.ConnectAsync();
        await host.ResumeAsync(replacement, id, 131);
        await host.DispatchAsync(replacement, "RESUMED", 132);
        await replacement.CloseAsync(WebSocketCloseStatus.NormalClosure, null, host.Token);
        if (kind == ProtocolKind.Discord) await host.ExpectInvalidResumeAsync(id, 132);
        else
        {
            using var reconnected = await host.ConnectAsync();
            await host.ResumeAsync(reconnected, id, 132);
            await host.DispatchAsync(reconnected, "RESUMED", 133);
        }
    }

    [TestMethod]
    public async Task UpgradeSelectsUncompressedJsonAndAcceptsAFullFragmentedInputPacket()
    {
        await using var host = new GatewayHost(ProtocolKind.Discord);
        await host.StartAsync();
        foreach (var query in new[] { "?encoding=etf", "?encoding=json&compress=zlib-stream" })
        {
            using var rejected = new ClientWebSocket();
            rejected.Options.CollectHttpResponseDetails = true;
            await Assert.ThrowsExactlyAsync<WebSocketException>(() =>
                rejected.ConnectAsync(new Uri(host.Uri, query), host.Token));
            Assert.AreEqual(System.Net.HttpStatusCode.BadRequest, rejected.HttpStatusCode);
        }
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri(host.Uri, "?v=10&encoding=json"), host.Token);
        Assert.AreEqual(10, (int)(await host.ReadAsync(socket))["op"]!);
        var heartbeat = Encoding.UTF8.GetBytes("""{"op":1,"d":null}""".PadRight(4096));
        await socket.SendAsync(heartbeat.AsMemory(), WebSocketMessageType.Text, false, host.Token);
        await socket.SendAsync(ReadOnlyMemory<byte>.Empty, WebSocketMessageType.Text, true, host.Token);
        Assert.AreEqual(11, (int)(await host.ReadAsync(socket))["op"]!);
    }

    [TestMethod]
    public async Task MalformedPacketsAreRejectedAndReidentificationInvalidatesTheSession()
    {
        await using var host = new GatewayHost(ProtocolKind.Discord);
        await host.StartAsync();
        foreach (var text in new[]
        {
            "{", "[]", """{"op":1,"d":"2"}""", """{"op":"2"}""", """{"op":3}""",
            """{"op":2,"d":{"token":"wrong","intents":0}}""",
            """{"op":2,"d":{"token":"secret","intents":4194304}}""",
            """{"op":2,"d":{"token":"secret","intents":"1"}}""",
            """{"op":2,"d":{"token":"secret","intents":0,"compress":true}}""",
            """{"op":2,"d":{"token":"secret","intents":0,"shard":[0,2]}}""",
            """{"op":2,"d":{"token":"secret","intents":0,"properties":null}}""",
            """{"op":1}""".PadRight(4097),
        })
        {
            using var socket = await host.ConnectAsync();
            var bytes = Encoding.UTF8.GetBytes(text);
            await socket.SendAsync(bytes.AsMemory(0, 1), WebSocketMessageType.Text, false, host.Token);
            await socket.SendAsync(bytes.AsMemory(1), WebSocketMessageType.Text, true, host.Token);
            await host.InvalidAsync(socket);
        }
        using var binary = await host.ConnectAsync();
        await binary.SendAsync(new byte[1].AsMemory(), WebSocketMessageType.Binary, true, host.Token);
        await host.InvalidAsync(binary);
        using var active = await host.ConnectAsync();
        var ready = await host.IdentifyAsync(active, 0);
        await host.SendAsync(active, new JsonObject { ["op"] = 2 });
        await host.InvalidAsync(active);
        await host.ExpectInvalidResumeAsync((string)ready["session_id"]!, 1);
    }

    [TestMethod]
    public async Task ConcurrentDispatchesAreOrderedIdenticallyAndStopInvalidatesSession()
    {
        await using var host = new GatewayHost(ProtocolKind.Discord);
        await host.StartAsync();
        using var a = await host.ConnectAsync();
        using var b = await host.ConnectAsync();
        var ready = await host.IdentifyAsync(a, 0);
        await host.IdentifyAsync(b, 0);
        await Task.WhenAll(Enumerable.Range(0, 32).Select(i => Task.Run(() =>
            host.EmitAsync("INTERACTION_CREATE", new JsonObject { ["id"] = i }))));
        var seen = new HashSet<int>();
        for (var sequence = 2; sequence <= 33; sequence++)
        {
            var first = await host.DispatchAsync(a, "INTERACTION_CREATE", sequence);
            var second = await host.DispatchAsync(b, "INTERACTION_CREATE", sequence);
            Assert.IsTrue(JsonNode.DeepEquals(first, second));
            Assert.IsTrue(seen.Add((int)first["id"]!));
        }
        await host.Session.StopAsync().WaitAsync(host.Token);
        await host.Session.StartAsync(host.Token);
        await host.ExpectInvalidResumeAsync((string)ready["session_id"]!, 33);
    }

    private sealed class GatewayHost : IAsyncDisposable
    {
        private readonly ProtocolTestFixture _fixture = new();
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(30));
        private string _credential = "secret";

        public GatewayHost(ProtocolKind kind)
        {
            Settings = new ConnectionSettings
            {
                Transport = TransportMode.BotApiService,
                AccessToken = _credential,
                ApplicationId = "application",
                Port = ProtocolTestFixture.ReserveEphemeralPort()
            };
            Api = kind == ProtocolKind.Discord
                ? new DiscordBotProtocol(ProtocolTestFixture.SelfId, _fixture.Platform, Settings)
                : new QqOfficialBotProtocol(ProtocolTestFixture.SelfId, _fixture.Platform, Settings);
            Session = new ProtocolSession(Api, _fixture.Platform, Settings, _fixture.Assets);
        }

        public ConnectionSettings Settings { get; }
        public Uri Uri => Settings.BuildWebSocketUri("/gateway");
        public BotApiProtocol Api { get; }
        public ProtocolSession Session { get; }
        public CancellationToken Token => _timeout.Token;

        public async Task StartAsync()
        {
            await _fixture.SeedGroupAsync();
            await Session.StartAsync(Token);
            if (Api.Kind == ProtocolKind.QqOfficial)
            {
                using var http = new HttpClient();
                using var response = await http.PostAsJsonAsync($"http://127.0.0.1:{Settings.Port}/app/getAppAccessToken",
                    new { appId = Settings.ApplicationId, clientSecret = _credential }, Token);
                response.EnsureSuccessStatusCode();
                var body = await response.Content.ReadFromJsonAsync<JsonObject>(Token);
                _credential = "QQBot " + (string)body!["access_token"]!;
            }
        }

        public async Task<ClientWebSocket> ConnectAsync()
        {
            var socket = new ClientWebSocket();
            try
            {
                await socket.ConnectAsync(Uri, Token);
                var hello = await ReadAsync(socket);
                Assert.AreEqual(10, (int)hello["op"]!);
                Assert.AreEqual(30_000, (int)hello["d"]!["heartbeat_interval"]!);
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        public async Task<JsonObject> IdentifyAsync(ClientWebSocket socket, int intents)
        {
            await SendAsync(socket, new JsonObject { ["op"] = 2, ["d"] = new JsonObject { ["token"] = _credential, ["intents"] = intents } });
            var ready = await DispatchAsync(socket, "READY", 1);
            Assert.AreEqual(ProtocolTestFixture.SelfId, (string?)ready["user"]!["id"]);
            return ready;
        }

        public Task EmitAsync(string name, JsonObject data) => Api.DeliverAsync(
            new OutboundFrame(new JsonObject { ["t"] = name, ["d"] = data }, name), Token);

        public ValueTask SendAsync(ClientWebSocket socket, JsonObject packet) =>
            socket.SendAsync(Encoding.UTF8.GetBytes(packet.ToJsonString()).AsMemory(), WebSocketMessageType.Text, true, Token);

        public async Task<JsonObject> ReadAsync(ClientWebSocket socket)
        {
            using var body = new MemoryStream();
            var buffer = new byte[4096];
            ValueWebSocketReceiveResult part;
            do
            {
                part = await socket.ReceiveAsync(buffer.AsMemory(), Token);
                Assert.AreEqual(WebSocketMessageType.Text, part.MessageType);
                body.Write(buffer.AsSpan(0, part.Count));
            } while (!part.EndOfMessage);
            return JsonNode.Parse(body.ToArray())!.AsObject();
        }

        public async Task<JsonObject> DispatchAsync(ClientWebSocket socket, string name, int sequence)
        {
            var packet = await ReadAsync(socket);
            Assert.AreEqual(0, (int)packet["op"]!);
            Assert.AreEqual(name, (string?)packet["t"]);
            Assert.AreEqual(sequence, (int)packet["s"]!);
            return packet["d"]!.AsObject();
        }

        public async Task HeartbeatAsync(ClientWebSocket socket)
        {
            await SendAsync(socket, new JsonObject { ["op"] = 1, ["d"] = null });
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse("""{"op":11,"d":null}"""), await ReadAsync(socket)));
        }

        public async Task InvalidAsync(ClientWebSocket socket) =>
            Assert.IsTrue(JsonNode.DeepEquals(JsonNode.Parse("""{"op":9,"d":false}"""), await ReadAsync(socket)));

        public ValueTask ResumeAsync(ClientWebSocket socket, string id, int sequence) =>
            SendAsync(socket, new JsonObject
            {
                ["op"] = 6,
                ["d"] = new JsonObject
                { ["session_id"] = id, ["token"] = _credential, ["seq"] = sequence }
            });

        public async Task ExpectInvalidResumeAsync(string id, int sequence)
        {
            using var socket = await ConnectAsync();
            await ResumeAsync(socket, id, sequence);
            await InvalidAsync(socket);
        }

        public async ValueTask DisposeAsync()
        {
            await Session.DisposeAsync();
            await _fixture.DisposeAsync();
            _timeout.Dispose();
        }
    }
}
