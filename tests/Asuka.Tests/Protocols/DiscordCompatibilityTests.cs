using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using Asuka.Core;
using Asuka.Protocols;

namespace Asuka.Tests.Protocols;

[TestClass]
public sealed class DiscordCompatibilityTests
{
    private const string Self = ProtocolTestFixture.SelfId;
    private const string Peer = ProtocolTestFixture.SenderId;
    private const string Guild = ProtocolTestFixture.GroupId;
    private const string Messages = $"channels/{Guild}/messages";

    [TestMethod]
    public async Task ConcurrentEnforcedRetriesReturnOneMessageAndOneGatewayDispatchAcrossChannels()
    {
        await using var host = new Host(postSelfEvents: true);
        await host.StartAsync();
        using var socket = new ClientWebSocket();
        await host.IdentifyAsync(socket, 1 << 9);
        var body = new { content = "once", nonce = 1234567890123456789L, enforce_nonce = true };
        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => host.PostAsync(Messages, body)));
        Assert.IsTrue(results.All(row => JsonNode.DeepEquals(results[0], row)));
        var retry = await host.PostAsync($"channels/{Peer}/messages", new
        {
            content = "retry elsewhere",
            nonce = "1234567890123456789",
            enforce_nonce = true,
        });
        Assert.IsTrue(JsonNode.DeepEquals(results[0], retry));
        Assert.AreEqual(body.nonce, (long)retry["nonce"]!);
        var firstEvent = await host.DispatchAsync(socket, "MESSAGE_CREATE");
        Assert.IsTrue(JsonNode.DeepEquals(results[0], firstEvent));
        var next = await host.PostAsync(Messages, new { content = "again", nonce = body.nonce });
        Assert.AreNotEqual((string?)retry["id"], (string?)next["id"]);
        Assert.IsTrue(JsonNode.DeepEquals(next, await host.DispatchAsync(socket, "MESSAGE_CREATE")));
        Assert.HasCount(2, (await host.Http.GetFromJsonAsync<JsonArray>(Messages))!);
        Assert.IsEmpty((await host.Http.GetFromJsonAsync<JsonArray>($"channels/{Peer}/messages"))!);
        var laterRetry = await host.PostAsync(Messages, body);
        Assert.IsTrue(JsonNode.DeepEquals(next, laterRetry));
    }

    [TestMethod]
    public void NonceWindowIsScopedByAuthorAndExpiresByAgeAndCapacity()
    {
        var clock = new TestClock();
        var recent = new DiscordMessageNonces(clock, capacity: 2);
        recent.Record(Self, "key", "first");
        Assert.IsNull(recent.FindMessage(Peer, "key"));
        recent.Record(Peer, "key", "second");
        Assert.AreEqual("first", recent.FindMessage(Self, "key"));
        Assert.AreEqual("second", recent.FindMessage(Peer, "key"));
        recent.Record(Self, "other", "third");
        Assert.IsNull(recent.FindMessage(Self, "key"));
        Assert.IsNull(recent.FindNonce("first"));
        clock.Elapsed = TimeSpan.FromMinutes(5);
        Assert.IsNull(recent.FindMessage(Peer, "key"));
        Assert.IsNull(recent.FindNonce("third"));
    }

    [TestMethod]
    public async Task MentionPoliciesPreserveSuppressedTextAndRoundTripReplyAndBroadcastMentions()
    {
        await using var host = new Host();
        await host.StartAsync();
        var content = $"@here @everyone <@!{Peer}> <@{Self}> <@&123>";
        var silent = await host.PostAsync(Messages, new { content, allowed_mentions = new { parse = Array.Empty<string>() } });
        Assert.AreEqual(content, (string?)silent["content"]);
        Assert.IsEmpty(silent["mentions"]!.AsArray());
        Assert.IsEmpty(silent["mention_roles"]!.AsArray());
        Assert.IsFalse((bool)silent["mention_everyone"]!);
        var stored = await host.Fixture.Store.GetMessageAsync((string)silent["id"]!);
        Assert.IsEmpty(stored!.Content.Mentions());
        Assert.AreEqual(content, stored.Content.PlainText());

        var selected = await host.PostAsync(Messages, new
        {
            content,
            allowed_mentions = new
            {
                parse = new JsonArray("everyone"),
                users = new JsonArray(1000000001L),
                roles = new JsonArray("123"),
                replied_user = false,
            }
        });
        Assert.AreEqual(content, (string?)selected["content"]);
        Assert.IsTrue((bool)selected["mention_everyone"]!);
        Assert.HasCount(1, selected["mentions"]!.AsArray());
        Assert.AreEqual(Self, (string?)selected["mentions"]![0]!["id"]);
        Assert.IsTrue(JsonNode.DeepEquals(selected, await host.Http.GetFromJsonAsync<JsonObject>($"{Messages}/{selected["id"]}")));

        var incoming = await host.Fixture.Platform.SendMessageAsync(ChatScene.Group, Guild, Peer, Self, [new TextSegment("hello")]);
        foreach (var ping in new[] { true, false })
        {
            var reply = await host.PostAsync(Messages, new
            {
                content = "answer",
                message_reference = new { message_id = incoming.Id },
                allowed_mentions = new { parse = new JsonArray("users", "roles"), users = Array.Empty<string>(), replied_user = ping }
            });
            Assert.AreEqual("answer", (string?)reply["content"]);
            Assert.HasCount(ping ? 1 : 0, reply["mentions"]!.AsArray());
            if (ping) Assert.AreEqual(Peer, (string?)reply["mentions"]![0]!["id"]);
            Assert.IsTrue(JsonNode.DeepEquals(reply, await host.Http.GetFromJsonAsync<JsonObject>($"{Messages}/{reply["id"]}")));
        }
    }

    [TestMethod]
    public async Task InvalidMessageOptionsLeaveHistoryEmptyAndNonceReusable()
    {
        await using var host = new Host();
        await host.StartAsync();
        foreach (var body in new object[]
        {
            new { content = "one", nonce = new string('a', 26) }, new { content = "one", nonce = 1.1 },
            new { content = "one", nonce = "retry", enforce_nonce = "true" },
            new { content = "one", nonce = "retry", allowed_mentions = new { parse = new[] { "users" }, users = new[] { Self } } },
            new { content = "one", allowed_mentions = new { roles = new[] { "invalid" } } },
            new { content = "one", allowed_mentions = new { replied_user = 1 } },
        })
        {
            using var response = await host.Http.PostAsJsonAsync(Messages, body);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        }
        Assert.IsEmpty((await host.Http.GetFromJsonAsync<JsonArray>(Messages))!);
        var sent = await host.PostAsync(Messages, new { content = "ok", nonce = "retry", enforce_nonce = true });
        Assert.AreEqual("retry", (string?)sent["nonce"]);
    }

    [TestMethod]
    public async Task GuildsOnlyReceivesFilteredLiveJoinAndVoluntaryDepartureWithSelfEchoOff()
    {
        await using var host = new Host();
        await host.StartAsync();
        using var guilds = new ClientWebSocket();
        using var members = new ClientWebSocket();
        await host.IdentifyAsync(guilds, 1);
        await host.DispatchAsync(guilds, "GUILD_CREATE");
        await host.IdentifyAsync(members, 2);
        const string joinedGuild = "501";
        const string otherUser = "502";
        var fixture = host.Fixture;
        await fixture.Store.SaveAsync(new Group("Other guild", id: joinedGuild));
        await fixture.Store.SaveAsync(new GroupMember(joinedGuild, Peer, role: GroupRole.Owner));
        await fixture.Store.SaveAsync(new User("Other member", id: otherUser));
        await fixture.Platform.AddMemberAsync(joinedGuild, Self, Peer);
        var join = await host.DispatchAsync(guilds, "GUILD_CREATE");
        Assert.AreEqual(joinedGuild, (string?)join["id"]);
        Assert.AreEqual(joinedGuild, (string?)join["channels"]![0]!["id"]);
        Assert.AreEqual(2, (int)join["member_count"]!);
        Assert.HasCount(1, join["members"]!.AsArray());
        Assert.AreEqual(Self, (string?)join["members"]![0]!["user"]!["id"]);
        await fixture.Platform.AddMemberAsync(joinedGuild, otherUser, Peer);
        Assert.AreEqual(otherUser, (string?)(await host.DispatchAsync(members, "GUILD_MEMBER_ADD"))["user"]!["id"]);
        await fixture.Platform.RemoveMemberAsync(joinedGuild, otherUser, Peer);
        Assert.AreEqual(otherUser, (string?)(await host.DispatchAsync(members, "GUILD_MEMBER_REMOVE"))["user"]!["id"]);
        await fixture.Platform.RemoveMemberAsync(joinedGuild, Self, Self);
        Assert.AreEqual(joinedGuild, (string?)(await host.DispatchAsync(guilds, "GUILD_DELETE"))["id"]);
    }

    private sealed class TestClock : TimeProvider
    {
        internal TimeSpan Elapsed { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
    }

    private sealed class Host : IAsyncDisposable
    {
        internal ProtocolTestFixture Fixture { get; } = new();
        private ConnectionSettings Settings { get; }
        internal HttpClient Http { get; }
        private readonly ProtocolSession _session;
        private readonly CancellationTokenSource _timeout = new(TimeSpan.FromSeconds(15));

        internal Host(bool postSelfEvents = false)
        {
            Settings = new ConnectionSettings
            {
                Transport = TransportMode.BotApiService,
                Port = ProtocolTestFixture.ReserveEphemeralPort(),
                ApplicationId = "2000000001",
                AccessToken = "discord-test",
                PostSelfEvents = postSelfEvents
            };
            Http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{Settings.Port}/api/v10/"), Timeout = TimeSpan.FromSeconds(10) };
            Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bot", Settings.AccessToken);
            _session = new ProtocolSession(new DiscordBotProtocol(Self, Fixture.Platform, Settings), Fixture.Platform, Settings, Fixture.Assets);
        }

        internal async Task StartAsync()
        {
            await Fixture.SeedGroupAsync();
            await _session.StartAsync(_timeout.Token);
        }

        internal async Task<JsonObject> PostAsync(string route, object body)
        {
            using var response = await Http.PostAsJsonAsync(route, body);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        }

        internal async Task IdentifyAsync(ClientWebSocket socket, int intents)
        {
            await socket.ConnectAsync(new Uri(Settings.BuildWebSocketUri("/gateway"), "?encoding=json"), _timeout.Token);
            Assert.AreEqual(10, (int)(await ReadAsync(socket))["op"]!);
            var identify = new JsonObject { ["op"] = 2, ["d"] = new JsonObject { ["token"] = Settings.AccessToken, ["intents"] = intents } };
            await socket.SendAsync(Encoding.UTF8.GetBytes(identify.ToJsonString()).AsMemory(), WebSocketMessageType.Text, true, _timeout.Token);
            await DispatchAsync(socket, "READY");
        }

        internal async Task<JsonObject> DispatchAsync(ClientWebSocket socket, string name)
        {
            var packet = await ReadAsync(socket);
            Assert.AreEqual(name, (string?)packet["t"]);
            return packet["d"]!.AsObject();
        }

        private async Task<JsonObject> ReadAsync(ClientWebSocket socket)
        {
            using var stream = new MemoryStream();
            var buffer = new byte[4096];
            ValueWebSocketReceiveResult part;
            do
            {
                part = await socket.ReceiveAsync(buffer.AsMemory(), _timeout.Token);
                Assert.AreEqual(WebSocketMessageType.Text, part.MessageType);
                stream.Write(buffer.AsSpan(0, part.Count));
            } while (!part.EndOfMessage);
            return JsonNode.Parse(stream.ToArray())!.AsObject();
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            await _session.DisposeAsync();
            await Fixture.DisposeAsync();
            _timeout.Dispose();
        }
    }
}
