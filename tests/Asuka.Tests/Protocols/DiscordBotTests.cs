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
public sealed class DiscordBotTests
{
    private const string Self = ProtocolTestFixture.SelfId;
    private const string Peer = ProtocolTestFixture.SenderId;
    private const string Guild = ProtocolTestFixture.GroupId;
    private const string Messages = $"channels/{Guild}/messages";
    private const string Token = "discord-loopback-test";

    [TestMethod]
    public async Task DiscoveryAndResourcesUseTheBotAccountAndMembership()
    {
        await using var fixture = new ProtocolTestFixture();
        await fixture.SeedGroupAsync();
        var settings = Settings() with { ApplicationId = "2000000001" };
        await using var session = Session(fixture, settings);
        await session.StartAsync();
        using var http = Client(settings);
        http.DefaultRequestHeaders.Authorization = null;
        var url = $"ws://127.0.0.1:{settings.Port}/gateway";
        Assert.AreEqual(url, (await GetAsync(http, "gateway"))["url"]!.GetValue<string>());
        using var denied = await http.GetAsync("gateway/bot");
        Assert.AreEqual(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var deniedApp = await http.GetAsync("oauth2/applications/@me");
        Assert.AreEqual(HttpStatusCode.Unauthorized, deniedApp.StatusCode);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        using var wrongScheme = await http.GetAsync("users/@me");
        Assert.AreEqual(HttpStatusCode.Unauthorized, wrongScheme.StatusCode);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bot", Token);
        Assert.AreEqual(url, (await GetAsync(http, "gateway/bot"))["url"]!.GetValue<string>());
        var self = await GetAsync(http, "users/@me");
        Assert.AreEqual(Self, self["id"]!.GetValue<string>());
        Assert.IsTrue(self["bot"]!.GetValue<bool>());
        var app = await GetAsync(http, "oauth2/applications/@me");
        Assert.AreEqual(settings.ApplicationId, (string?)app["id"]);
        Assert.AreEqual((string?)self["username"], (string?)app["name"]);
        Assert.IsTrue(JsonNode.DeepEquals(self, app["owner"]));
        Assert.IsTrue(JsonNode.DeepEquals(self, app["bot"]));
        Assert.HasCount(32, Convert.FromHexString((string)app["verify_key"]!));
        Assert.AreEqual("Alice", (await GetAsync(http, $"users/{Peer}"))["username"]!.GetValue<string>());
        var guilds = (await GetAsync(http, "users/@me/guilds")).AsArray();
        Assert.HasCount(1, guilds);
        Assert.AreEqual(Guild, guilds[0]!["id"]!.GetValue<string>());
        var guild = await GetAsync(http, $"guilds/{Guild}");
        Assert.AreEqual(Self, guild["owner_id"]!.GetValue<string>());
        Assert.AreEqual(2, guild["member_count"]!.GetValue<int>());
        Assert.AreEqual(Guild, guild["channels"]![0]!["id"]!.GetValue<string>());
        var channels = await GetAsync(http, $"guilds/{Guild}/channels");
        Assert.IsTrue(JsonNode.DeepEquals(channels[0], await GetAsync(http, $"channels/{Guild}")));
        Assert.HasCount(2, (await GetAsync(http, $"guilds/{Guild}/members")).AsArray());
        Assert.AreEqual("Alice Card", (await GetAsync(http, $"guilds/{Guild}/members/{Peer}"))["nick"]!.GetValue<string>());

        await fixture.Store.RemoveMemberAsync(Guild, Self);
        Assert.IsEmpty((await GetAsync(http, "users/@me/guilds")).AsArray());
        using var forbidden = await http.GetAsync($"guilds/{Guild}/members");
        Assert.AreEqual(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var hiddenHistory = await http.GetAsync(Messages);
        Assert.AreEqual(HttpStatusCode.Forbidden, hiddenHistory.StatusCode);
    }

    [TestMethod]
    public async Task GroupRepliesHistoryAndRecallUseStoredMessages()
    {
        await using var fixture = new ProtocolTestFixture();
        await fixture.SeedGroupAsync();
        var settings = Settings();
        await using var session = Session(fixture, settings);
        await session.StartAsync();
        using var http = Client(settings);
        var incoming = await fixture.Platform.SendMessageAsync(ChatScene.Group, Guild, Peer, Self, [new TextSegment("ping")]);
        var reply = await PostAsync(http, Messages, new { content = $"Hi <@!{Peer}>", message_reference = new { message_id = incoming.Id } });
        var replyId = reply["id"]!.GetValue<string>();
        Assert.AreEqual(Self, reply["author"]!["id"]!.GetValue<string>());
        Assert.AreEqual(Guild, reply["guild_id"]!.GetValue<string>());
        Assert.AreEqual($"Hi <@{Peer}>", reply["content"]!.GetValue<string>());
        Assert.AreEqual(Peer, reply["mentions"]![0]!["id"]!.GetValue<string>());
        Assert.AreEqual(incoming.Id, reply["message_reference"]!["message_id"]!.GetValue<string>());
        var stored = await fixture.Store.GetMessageAsync(replyId);
        Assert.IsNotNull(stored);
        Assert.AreEqual(incoming.Id, stored.Content.ReplyTarget());
        Assert.AreEqual(Peer, stored.Content.Mentions().Single());
        var latest = await PostAsync(http, Messages, new { content = "next" });
        var latestId = latest["id"]!.GetValue<string>();
        Assert.IsTrue(JsonNode.DeepEquals(reply, await GetAsync(http, $"{Messages}/{replyId}")));
        Assert.AreEqual(latestId, (await GetAsync(http, $"{Messages}?limit=1"))[0]!["id"]!.GetValue<string>());
        Assert.AreEqual(replyId, (await GetAsync(http, $"{Messages}?after={incoming.Id}&limit=1"))[0]!["id"]!.GetValue<string>());
        Assert.AreEqual(replyId, (await GetAsync(http, $"{Messages}?before={latestId}&limit=1"))[0]!["id"]!.GetValue<string>());
        using var badCursors = await http.GetAsync($"{Messages}?before={replyId}&after={incoming.Id}");
        Assert.AreEqual(HttpStatusCode.BadRequest, badCursors.StatusCode);

        using var recalled = await http.DeleteAsync($"{Messages}/{latestId}");
        Assert.AreEqual(HttpStatusCode.NoContent, recalled.StatusCode);
        Assert.IsTrue((await fixture.Store.GetMessageAsync(latestId))!.IsRecalled);
        Assert.HasCount(2, (await GetAsync(http, Messages)).AsArray());
        using var gone = await http.GetAsync($"{Messages}/{latestId}");
        Assert.AreEqual(HttpStatusCode.NotFound, gone.StatusCode);
    }

    [TestMethod]
    public async Task DmsEnforceChannelBoundariesMuteAndRecallPermissions()
    {
        await using var fixture = new ProtocolTestFixture();
        await fixture.SeedGroupAsync();
        var settings = Settings();
        await using var session = Session(fixture, settings);
        await session.StartAsync();
        using var http = Client(settings);
        var dm = await PostAsync(http, "users/@me/channels", new { recipient_id = Peer });
        Assert.AreEqual(Peer, dm["id"]!.GetValue<string>());
        Assert.AreEqual(1, dm["type"]!.GetValue<int>());
        Assert.AreEqual(Peer, dm["recipients"]![0]!["id"]!.GetValue<string>());
        Assert.IsTrue(JsonNode.DeepEquals(dm, await GetAsync(http, $"channels/{Peer}")));
        var dmPath = $"channels/{Peer}/messages";
        var sent = await PostAsync(http, dmPath, new { content = "direct" });
        var id = sent["id"]!.GetValue<string>();
        Assert.IsFalse(sent.AsObject().ContainsKey("guild_id"));
        Assert.IsTrue(JsonNode.DeepEquals(sent, await GetAsync(http, $"{dmPath}/{id}")));
        using var wrongChannel = await http.DeleteAsync($"{Messages}/{id}");
        Assert.AreEqual(HttpStatusCode.NotFound, wrongChannel.StatusCode);
        using var wrongCursor = await http.GetAsync($"{Messages}?after={id}");
        Assert.AreEqual(HttpStatusCode.NotFound, wrongCursor.StatusCode);
        using var wrongReply = await http.PostAsJsonAsync(Messages, new { content = "cross-channel", message_reference = new { message_id = id } });
        Assert.AreEqual(HttpStatusCode.NotFound, wrongReply.StatusCode);
        using var ownRecall = await http.DeleteAsync($"{dmPath}/{id}");
        Assert.AreEqual(HttpStatusCode.NoContent, ownRecall.StatusCode);
        var received = await fixture.Platform.SendMessageAsync(ChatScene.Friend, Peer, Peer, Self, [new TextSegment("private")]);
        using var otherRecall = await http.DeleteAsync($"{dmPath}/{received.Id}");
        Assert.AreEqual(HttpStatusCode.Forbidden, otherRecall.StatusCode);
        Assert.IsFalse((await fixture.Store.GetMessageAsync(received.Id))!.IsRecalled);
        var foreign = await fixture.Platform.SendMessageAsync(ChatScene.Group, Guild, Self, Peer, [new TextSegment("other bot's history")]);
        using var foreignLookup = await http.GetAsync($"{Messages}/{foreign.Id}");
        Assert.AreEqual(HttpStatusCode.NotFound, foreignLookup.StatusCode);
        await fixture.Store.SaveAsync(new GroupMember(Guild, Self, mutedUntil: DateTimeOffset.UtcNow.AddHours(1)));
        using var muted = await http.PostAsJsonAsync(Messages, new { content = "muted" });
        Assert.AreEqual(HttpStatusCode.Forbidden, muted.StatusCode);
        Assert.IsEmpty((await GetAsync(http, Messages)).AsArray());
    }

    [TestMethod]
    public async Task InvalidAndUnsupportedWritesLeaveStoredContentIntact()
    {
        await using var fixture = new ProtocolTestFixture();
        await fixture.SeedGroupAsync();
        var settings = Settings();
        await using var session = Session(fixture, settings);
        await session.StartAsync();
        using var http = Client(settings);
        using var empty = await http.PostAsJsonAsync(Messages, new { content = "" });
        Assert.AreEqual(HttpStatusCode.BadRequest, empty.StatusCode);
        using var badType = await http.PostAsJsonAsync(Messages, new { content = 17 });
        Assert.AreEqual(HttpStatusCode.BadRequest, badType.StatusCode);
        using var unsupported = await http.PostAsJsonAsync(Messages, new { content = "partial send", embeds = new[] { new { title = "embed" } } });
        Assert.AreEqual(HttpStatusCode.NotImplemented, unsupported.StatusCode);
        Assert.IsEmpty((await GetAsync(http, Messages)).AsArray());
        var applied = await PostAsync(http, Messages, new { content = "original", tts = false });
        var messageUrl = $"{Messages}/{applied["id"]!.GetValue<string>()}";
        using var patch = await http.PatchAsJsonAsync(messageUrl, new { content = "edited" });
        Assert.AreEqual(HttpStatusCode.NotImplemented, patch.StatusCode);
        Assert.IsTrue(JsonNode.DeepEquals(applied, await GetAsync(http, messageUrl)));
    }

    [TestMethod]
    public async Task GatewaySkipsAnonymousPostsAndDispatchesTheNextVisibleMessage()
    {
        await using var fixture = new ProtocolTestFixture();
        await fixture.SeedGroupAsync();
        var settings = Settings();
        await using var session = Session(fixture, settings);
        await session.StartAsync();
        using var http = Client(settings);
        using var socket = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var info = await GetAsync(http, "gateway/bot");
        await socket.ConnectAsync(new Uri(info["url"]!.GetValue<string>()), timeout.Token);
        Assert.AreEqual(10, (await ReadPacketAsync(socket, timeout.Token))["op"]!.GetValue<int>());
        var identify = new JsonObject
        {
            ["op"] = 2,
            ["d"] = new JsonObject { ["token"] = $"Bot {Token}", ["intents"] = 1 | (1 << 9) | (1 << 15) },
        };
        await socket.SendAsync(Encoding.UTF8.GetBytes(identify.ToJsonString()).AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
        Assert.AreEqual("READY", (await ReadPacketAsync(socket, timeout.Token))["t"]!.GetValue<string>());
        var guild = await ReadPacketAsync(socket, timeout.Token);
        Assert.AreEqual("GUILD_CREATE", guild["t"]!.GetValue<string>());
        Assert.AreEqual(Guild, guild["d"]!["channels"]![0]!["id"]!.GetValue<string>());
        await fixture.Platform.SetGroupAnonymousAsync(Guild, Self);
        var hidden = await fixture.Platform.SendMessageAsync(ChatScene.Group, Guild, Peer, Self,
            [new AnonymousSegment(), new TextSegment("anonymous content")]);
        using var hiddenLookup = await http.GetAsync($"{Messages}/{hidden.Id}");
        Assert.AreEqual(HttpStatusCode.NotFound, hiddenLookup.StatusCode);
        using var hiddenReply = await http.PostAsJsonAsync(Messages, new { content = "reply", message_reference = new { message_id = hidden.Id } });
        Assert.AreEqual(HttpStatusCode.NotFound, hiddenReply.StatusCode);
        Assert.IsEmpty((await GetAsync(http, Messages)).AsArray());
        await fixture.Platform.RecallMessageAsync(hidden.Id, Peer);
        var visible = await fixture.Platform.SendMessageAsync(ChatScene.Group, Guild, Peer, Self, [new TextSegment("hello")]);
        var packet = await ReadPacketAsync(socket, timeout.Token);
        Assert.AreEqual("MESSAGE_CREATE", packet["t"]!.GetValue<string>());
        Assert.AreEqual(visible.Id, packet["d"]!["id"]!.GetValue<string>());
        Assert.AreEqual("hello", packet["d"]!["content"]!.GetValue<string>());
        await fixture.Platform.RecallMessageAsync(visible.Id, Peer);
        var recall = await ReadPacketAsync(socket, timeout.Token);
        Assert.AreEqual("MESSAGE_DELETE", recall["t"]!.GetValue<string>());
        Assert.AreEqual(visible.Id, recall["d"]!["id"]!.GetValue<string>());
    }

    [TestMethod]
    public async Task SwitchingBetweenMilkyAndDiscordKeepsReactionCountsEventsAndDeletesIndependent()
    {
        await using var fixture = new ProtocolTestFixture();
        await fixture.SeedGroupAsync();
        var message = await fixture.Platform.SendMessageAsync(ChatScene.Group, Guild, Peer, Self, [new TextSegment("react here")]);
        var settings = Settings() with { PostSelfEvents = true };
        var discord = new DiscordBotProtocol(Self, fixture.Platform, settings);
        var milky = new MilkyProtocol(Self, fixture.Platform, fixture.Media);
        await using var discordSession = new ProtocolSession(discord, fixture.Platform, settings, fixture.Assets);
        await using var milkySession = new ProtocolSession(milky, fixture.Platform,
            settings with { Transport = TransportMode.MilkyService }, fixture.Assets);
        using var http = Client(settings);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var messageUrl = $"{Messages}/{message.Id}";
        const string custom = "party_blob:18446744073709551615";
        const string unicode = "👩🏽‍💻";
        var customUrl = $"{messageUrl}/reactions/{Uri.EscapeDataString(custom)}/@me";
        var unicodeUrl = $"{messageUrl}/reactions/{Uri.EscapeDataString(unicode)}/@me";

        async Task<DomainEvent> CaptureAsync(Func<Task> operation)
        {
            using var capture = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
            await using var reader = fixture.Platform.Events(capture.Token).GetAsyncEnumerator();
            var next = reader.MoveNextAsync().AsTask();
            try { await operation(); }
            catch
            {
                await capture.CancelAsync();
                await ((Task)next).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                throw;
            }
            Assert.IsTrue(await next);
            return reader.Current;
        }

        async Task MilkyReactionAsync(string value, string type, bool add)
        {
            var body = new JsonObject
            {
                ["group_id"] = Guild,
                ["message_seq"] = message.Seq,
                ["reaction"] = value,
                ["reaction_type"] = type,
                ["is_add"] = add,
            };
            using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            using var response = await http.PostAsync("/api/send_group_message_reaction", content, timeout.Token);
            response.EnsureSuccessStatusCode();
            var result = await response.Content.ReadFromJsonAsync<JsonObject>(timeout.Token);
            Assert.AreEqual("ok", (string?)result!["status"]);
        }

        async Task DiscordReactionAsync(string route, bool add)
        {
            using var response = add ? await http.PutAsync(route, null, timeout.Token) : await http.DeleteAsync(route, timeout.Token);
            Assert.AreEqual(HttpStatusCode.NoContent, response.StatusCode);
        }

        await milkySession.StartAsync();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        foreach (var (value, type) in new[] { ("76", "face"), ("128077", "emoji"), (unicode, "emoji") })
        {
            var added = await CaptureAsync(() => MilkyReactionAsync(value, type, true));
            Assert.IsEmpty(await discord.EncodeAsync(added));
            var frame = (await milky.EncodeAsync(added)).Single();
            Assert.AreEqual(type, (string?)frame.Payload["data"]!["reaction_type"]);
            Assert.AreEqual(value, (string?)frame.Payload["data"]!["face_id"]);
        }
        await milkySession.StopAsync();

        await discordSession.StartAsync();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bot", Token);
        Assert.IsNull((await GetAsync(http, messageUrl))["reactions"]);
        foreach (var (route, name, id) in new[] { (customUrl, "party_blob", (string?)"18446744073709551615"), (unicodeUrl, unicode, null) })
        {
            var added = await CaptureAsync(() => DiscordReactionAsync(route, true));
            Assert.IsEmpty(await milky.EncodeAsync(added));
            var encoded = (await discord.EncodeAsync(added)).Single();
            Assert.AreEqual("MESSAGE_REACTION_ADD", encoded.EventName);
            Assert.AreEqual(name, (string?)encoded.Payload["d"]!["emoji"]!["name"]);
            Assert.AreEqual(id, (string?)encoded.Payload["d"]!["emoji"]!["id"]);
        }
        using var bad = await http.PutAsync($"{messageUrl}/reactions/128077/@me", null);
        Assert.AreEqual(HttpStatusCode.BadRequest, bad.StatusCode);
        await DiscordReactionAsync(customUrl, true);
        await fixture.Platform.ReactAsync(message.Id, Peer, custom, true, DiscordReaction.StorageType);
        var summary = (await GetAsync(http, messageUrl))["reactions"]!.AsArray();
        Assert.HasCount(2, summary);
        var customSummary = summary.Single(row => (string?)row!["emoji"]!["name"] == "party_blob")!;
        Assert.AreEqual(2, (int)customSummary["count"]!);
        Assert.IsTrue((bool)customSummary["me"]!);
        Assert.AreEqual(1, (int)summary.Single(row => (string?)row!["emoji"]!["name"] == unicode)!["count"]!);
        Assert.IsTrue(JsonNode.DeepEquals(summary, (await GetAsync(http, Messages))[0]!["reactions"]));
        var removed = await CaptureAsync(() => DiscordReactionAsync(unicodeUrl, false));
        Assert.IsEmpty(await milky.EncodeAsync(removed));
        Assert.AreEqual("MESSAGE_REACTION_REMOVE", (await discord.EncodeAsync(removed)).Single().EventName);
        await discordSession.StopAsync();

        await milkySession.StartAsync();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token);
        var milkyRemoved = await CaptureAsync(() => MilkyReactionAsync(unicode, "emoji", false));
        Assert.IsEmpty(await discord.EncodeAsync(milkyRemoved));
        Assert.IsFalse((bool)(await milky.EncodeAsync(milkyRemoved)).Single().Payload["data"]!["is_add"]!);
        var stored = await fixture.Store.GetMessageReactionsAsync(message.Id);
        Assert.HasCount(2, stored.Where(row => row.ReactionType == DiscordReaction.StorageType).ToArray());
        Assert.HasCount(2, stored.Where(row => row.ReactionType is "face" or "emoji").ToArray());
    }

    [TestMethod]
    [DataRow("1️⃣", true)]
    [DataRow("🏳️‍🌈", true)]
    [DataRow("🇯🇵", true)]
    [DataRow("hello", false)]
    [DataRow("👍👍", false)]
    [DataRow("❤\ufe0f\ufe0f", false)]
    [DataRow("👍\u200d", false)]
    [DataRow("🏴\U000e0067\U000e0062\U000e0065\U000e006e\U000e0067\U000e007f", true)]
    [DataRow("name:0", false)]
    [DataRow("name:18446744073709551616", false)]
    [DataRow("bad!:123", false)]
    [DataRow("a:b:123", false)]
    public void NativePickerAndRestShareTheDiscordReactionSyntax(string reaction, bool valid) =>
        Assert.AreEqual(valid, DiscordReaction.TryParse(reaction, out _, out _));

    [TestMethod]
    public async Task DiscordDmReactionReachesTheGatewayAndCanBeRemovedOverRest()
    {
        await using var fixture = new ProtocolTestFixture();
        await fixture.SeedGroupAsync();
        var message = await fixture.Platform.SendMessageAsync(ChatScene.Friend, Peer, Peer, Self, [new TextSegment("DM")]);
        var settings = Settings() with { PostSelfEvents = true };
        await using var session = Session(fixture, settings);
        await session.StartAsync();
        using var http = Client(settings);
        using var socket = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await socket.ConnectAsync(new Uri((string)(await GetAsync(http, "gateway/bot"))["url"]!), timeout.Token);
        Assert.AreEqual(10, (int)(await ReadPacketAsync(socket, timeout.Token))["op"]!);
        var identify = new JsonObject { ["op"] = 2, ["d"] = new JsonObject { ["token"] = Token, ["intents"] = 1 << 13 } };
        await socket.SendAsync(Encoding.UTF8.GetBytes(identify.ToJsonString()).AsMemory(), WebSocketMessageType.Text, true, timeout.Token);
        Assert.AreEqual("READY", (string?)(await ReadPacketAsync(socket, timeout.Token))["t"]);

        var messageUrl = $"channels/{Peer}/messages/{message.Id}";
        var route = $"{messageUrl}/reactions/{Uri.EscapeDataString("1️⃣")}/@me";
        using var added = await http.PutAsync(route, null, timeout.Token);
        Assert.AreEqual(HttpStatusCode.NoContent, added.StatusCode);
        var packet = await ReadPacketAsync(socket, timeout.Token);
        Assert.AreEqual("MESSAGE_REACTION_ADD", (string?)packet["t"]);
        Assert.AreEqual(Peer, (string?)packet["d"]!["channel_id"]);
        Assert.IsFalse(packet["d"]!.AsObject().ContainsKey("guild_id"));
        Assert.AreEqual("1️⃣", (string?)packet["d"]!["emoji"]!["name"]);
        Assert.IsNull(packet["d"]!["emoji"]!["id"]);
        Assert.IsTrue((bool)(await GetAsync(http, messageUrl))["reactions"]![0]!["me"]!);
        using var removed = await http.DeleteAsync(route, timeout.Token);
        Assert.AreEqual(HttpStatusCode.NoContent, removed.StatusCode);
        Assert.AreEqual("MESSAGE_REACTION_REMOVE", (string?)(await ReadPacketAsync(socket, timeout.Token))["t"]);
        Assert.IsEmpty(await fixture.Store.GetMessageReactionsAsync(message.Id));
    }

    private static ConnectionSettings Settings() => new()
    {
        Transport = TransportMode.BotApiService,
        Port = ProtocolTestFixture.ReserveEphemeralPort(),
        AccessToken = Token,
    };

    private static ProtocolSession Session(ProtocolTestFixture fixture, ConnectionSettings settings) =>
        new(new DiscordBotProtocol(Self, fixture.Platform, settings), fixture.Platform, settings, fixture.Assets);

    private static HttpClient Client(ConnectionSettings settings)
    {
        var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{settings.Port}/api/v10/"), Timeout = TimeSpan.FromSeconds(5) };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bot", Token);
        return client;
    }

    private static async Task<JsonNode> GetAsync(HttpClient http, string route) =>
        (await http.GetFromJsonAsync<JsonNode>(route))!;

    private static async Task<JsonNode> PostAsync(HttpClient http, string route, object body)
    {
        using var response = await http.PostAsJsonAsync(route, body);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
    }

    private static async Task<JsonObject> ReadPacketAsync(ClientWebSocket socket, CancellationToken token)
    {
        using var stream = new MemoryStream();
        var buffer = new byte[4096];
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer.AsMemory(), token);
            Assert.AreEqual(WebSocketMessageType.Text, result.MessageType);
            stream.Write(buffer, 0, result.Count);
        } while (!result.EndOfMessage);
        return JsonNode.Parse(stream.ToArray())!.AsObject();
    }
}
