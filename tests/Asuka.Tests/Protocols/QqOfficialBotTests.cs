using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using Asuka.Core;
using Asuka.Protocols;

namespace Asuka.Tests.Protocols;

[TestClass]
public sealed class QqOfficialBotTests
{
    private const string Bot = ProtocolTestFixture.SelfId;
    private const string Alice = ProtocolTestFixture.SenderId;
    private const string GroupId = ProtocolTestFixture.GroupId;
    private const string GroupMessages = "/v2/groups/" + GroupId + "/messages";
    private const string PrivateMessages = "/v2/users/" + Alice + "/messages";

    [TestMethod]
    public async Task DiscoveryRequiresIssuedQqTokenAndMatchingApplication()
    {
        await using var host = new Host();
        await host.StartAsync();
        await host.GetAsync("/gateway/bot", HttpStatusCode.Unauthorized);
        await host.PostAsync("/app/getAppAccessToken", new { appId = Bot, clientSecret = Host.Secret }, HttpStatusCode.Unauthorized);
        await host.PostAsync("/app/getAppAccessToken", new { appId = Host.App, clientSecret = "incorrect" }, HttpStatusCode.Unauthorized);
        host.Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("QQBot", Host.Secret);
        await host.GetAsync("/users/@me", HttpStatusCode.Unauthorized);
        await host.LoginAsync();
        host.Client.DefaultRequestHeaders.Add("X-Union-Appid", "different");
        await host.GetAsync("/gateway", HttpStatusCode.Unauthorized);
        host.Client.DefaultRequestHeaders.Remove("X-Union-Appid");
        host.Client.DefaultRequestHeaders.Add("X-Union-Appid", Host.App);
        var gateway = await host.GetAsync("/gateway/bot");
        Assert.AreEqual(1, (int)gateway["shards"]!);
        Assert.AreEqual($"ws://127.0.0.1:{host.Port}/gateway", (string?)gateway["url"]);
        Assert.AreEqual((string?)gateway["url"], (string?)(await host.GetAsync("/gateway"))["url"]);
        Assert.AreEqual(Bot, (string?)(await host.GetAsync("/users/@me"))["id"]);
        Assert.AreEqual("Asuka Bot", (string?)(await host.GetAsync("/users/@me"))["username"]);
        await host.Session.StopAsync();
        await host.Session.StartAsync();
        await host.GetAsync("/gateway", HttpStatusCode.Unauthorized);
    }

    [TestMethod]
    public async Task GuildsChannelsAndMemberPagesReadAndChangeScopedPlatformState()
    {
        await using var host = new Host();
        await host.StartAsync();
        await host.LoginAsync();
        await host.Fixture.Store.SaveAsync(new Group("Outside", id: "outsiders"));
        var guilds = await host.GetAsync("/users/@me/guilds?limit=1");
        Assert.HasCount(1, guilds.AsArray());
        Assert.AreEqual(GroupId, (string?)guilds[0]!["id"]);
        Assert.AreEqual(Bot, (string?)guilds[0]!["owner_id"]);
        Assert.IsEmpty((await host.GetAsync("/users/@me/guilds?after=" + GroupId)).AsArray());
        await host.GetAsync("/guilds/outsiders", HttpStatusCode.Forbidden);
        var guild = "/guilds/" + GroupId;
        var group = "/v2/groups/" + GroupId;
        Assert.AreEqual(2, (int)(await host.GetAsync(group + "/info"))["group_member_num"]!);
        var info = await host.GetAsync(group + "/members/" + Alice);
        Assert.AreEqual("admin", (string?)info["member_role"]);
        Assert.AreEqual("Alice", (string?)info["username"]);
        var page = await host.PostAsync(group + "/members", new { limit = 1 });
        Assert.AreEqual(1, (int)page["next_index"]!);
        Assert.AreEqual(Bot, (string?)page["members"]![0]!["member_openid"]);
        Assert.AreEqual("Alice Card", (string?)(await host.GetAsync(guild + "/members?after=" + Bot))[0]!["nick"]);
        await host.GetAsync(guild + "/members?limit=0", HttpStatusCode.BadRequest);
        var channel = "/channels/" + GroupId;
        var renamed = await host.RequestAsync(HttpMethod.Patch, channel, new { name = "Renamed" });
        Assert.AreEqual("Renamed", (string?)renamed["name"]);
        Assert.AreEqual("Renamed", (string?)(await host.GetAsync(guild + "/channels"))[0]!["name"]);
        await host.RequestAsync(HttpMethod.Patch, guild + "/members/" + Alice + "/mute", new { mute_seconds = "60" }, HttpStatusCode.NoContent);
        Assert.IsTrue((await host.Fixture.Store.GetMemberAsync(GroupId, Alice))!.IsMuted);
        Assert.AreEqual("3", (string?)(await host.GetAsync(channel + "/members/" + Alice + "/permissions"))["permissions"]);
        await host.RequestAsync(HttpMethod.Patch, guild + "/mute", new { user_ids = new[] { Alice, Bot }, mute_seconds = 0 },
            HttpStatusCode.Forbidden);
        Assert.IsTrue((await host.Fixture.Store.GetMemberAsync(GroupId, Alice))!.IsMuted);
        var unmuted = await host.RequestAsync(HttpMethod.Patch, guild + "/mute", new { user_ids = new[] { Alice }, mute_seconds = 0 });
        Assert.AreEqual(long.Parse(Alice, CultureInfo.InvariantCulture), (long)unmuted[0]!);
        Assert.IsFalse((await host.Fixture.Store.GetMemberAsync(GroupId, Alice))!.IsMuted);
        await host.RequestAsync(HttpMethod.Delete, guild + "/members/" + Alice + "/roles/2", status: HttpStatusCode.NoContent);
        Assert.AreEqual(GroupRole.Member, (await host.Fixture.Store.GetMemberAsync(GroupId, Alice))!.Role);

        await host.Fixture.Store.SaveAsync(new GroupMember(GroupId, Bot, role: GroupRole.Member));
        await host.RequestAsync(HttpMethod.Patch, channel, new { name = "Denied" }, HttpStatusCode.Forbidden);
        Assert.AreEqual("Renamed", (await host.Fixture.Store.GetGroupAsync(GroupId))!.Name);
    }

    [TestMethod]
    public async Task GuildPatchMuteExpiresAtTheRequestedTimeAndRequiresCurrentAuthority()
    {
        await using var host = new Host();
        await host.StartAsync();
        await host.LoginAsync();
        var route = "/guilds/" + GroupId + "/mute";
        var settings = "/v2/groups/" + GroupId + "/restrict_chat_setting";
        await host.RequestAsync(HttpMethod.Patch, route, new { mute_seconds = "60" }, HttpStatusCode.NoContent);
        Assert.AreEqual("always", (string?)(await host.GetAsync(settings))["global_rule"]!["mode"]);
        var mutedGroup = (await host.Fixture.Store.GetGroupAsync(GroupId))!;
        await host.Fixture.Store.SaveAsync(mutedGroup with { WholeMutedUntil = DateTimeOffset.UtcNow.AddMinutes(-1) });
        Assert.AreEqual("none", (string?)(await host.GetAsync(settings))["global_rule"]!["mode"]);
        var expires = DateTimeOffset.UtcNow.AddMinutes(2).ToUnixTimeSeconds();
        await host.RequestAsync(HttpMethod.Patch, route, new { mute_seconds = "None", mute_end_timestamp = expires.ToString(CultureInfo.InvariantCulture) },
            HttpStatusCode.NoContent);
        Assert.AreEqual(expires, (await host.Fixture.Store.GetGroupAsync(GroupId))!.WholeMutedUntil!.Value.ToUnixTimeSeconds());

        await host.Fixture.Store.SaveAsync(new GroupMember(GroupId, Bot, role: GroupRole.Member));
        await host.RequestAsync(HttpMethod.Patch, route, new { mute_seconds = "0" }, HttpStatusCode.Forbidden);
        await host.RequestAsync(HttpMethod.Patch, route, new { mute_seconds = "999" }, HttpStatusCode.Forbidden);
        await host.PostAsync(GroupMessages, new { content = "denied" }, HttpStatusCode.Forbidden);
        Assert.AreEqual("1", (string?)(await host.GetAsync("/channels/" + GroupId + "/members/" + Bot + "/permissions"))["permissions"]);
        await host.Fixture.Store.SaveAsync(new GroupMember(GroupId, Bot, role: GroupRole.Admin));
        await host.RequestAsync(HttpMethod.Patch, route, new { mute_end_timestamp = 1 }, HttpStatusCode.NoContent);
        Assert.AreEqual("none", (string?)(await host.GetAsync(settings))["global_rule"]!["mode"]);
        Assert.IsNull((await host.Fixture.Store.GetGroupAsync(GroupId))!.WholeMutedUntil);
        await host.RequestAsync(HttpMethod.Patch, route, new { mute_seconds = -1 }, HttpStatusCode.BadRequest);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task V2PassiveRepliesEnforceScopePermissionsAndConcurrentSequenceUniqueness(bool guildEvents)
    {
        await using var host = new Host(guildEvents);
        await host.StartAsync();
        await host.LoginAsync();
        var incoming = await host.Fixture.Platform.SendMessageAsync(ChatScene.Group, GroupId, Alice, Bot, [new TextSegment("question")]);
        var reply = new
        {
            msg_id = incoming.Id,
            msg_seq = 1,
            msg_type = 0,
            content = $"<@{Alice}> yes",
            message_reference = new { message_id = "REFIDX" + incoming.Id },
        };
        await host.PostAsync(PrivateMessages, reply, HttpStatusCode.NotFound);
        await host.Fixture.Store.SaveAsync(new GroupMember(GroupId, Bot, mutedUntil: DateTimeOffset.UtcNow.AddMinutes(1)));
        await host.PostAsync(GroupMessages, reply, HttpStatusCode.Forbidden);
        await host.Fixture.Store.SaveAsync(new GroupMember(GroupId, Bot, role: GroupRole.Owner));
        var response = await host.PostAsync(GroupMessages, reply);
        var id = (string)response["id"]!;
        Assert.AreEqual("REFIDX" + id, (string?)response["ext_info"]!["ref_idx"]);
        var stored = await host.Fixture.Store.GetMessageAsync(id);
        Assert.AreEqual(incoming.Id, stored!.Content.ReplyTarget());
        Assert.AreEqual(Alice, stored.Content.Mentions().Single());
        var wire = await host.GetAsync(GroupMessages + "/" + id);
        Assert.AreEqual(Bot, (string?)wire["author"]!["member_openid"]);
        Assert.AreEqual(Alice, (string?)wire["msg_elements"]![0]!["author"]!["id"]);
        await host.PostAsync(GroupMessages, reply, HttpStatusCode.BadRequest);
        await host.PostAsync($"/channels/{GroupId}/messages", new { msg_id = incoming.Id, content = "duplicate alias" },
            HttpStatusCode.BadRequest);
        var duplicate = new { msg_id = incoming.Id, msg_seq = 2, content = "race" };
        var sends = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => host.Client.PostAsJsonAsync(GroupMessages, duplicate)));
        using var first = sends[0];
        using var second = sends[1];
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.OK, HttpStatusCode.BadRequest }, sends.Select(s => s.StatusCode).ToArray());
        for (var seq = 3; seq <= 5; seq++)
            await host.PostAsync(GroupMessages, new { msg_id = incoming.Id, msg_seq = seq, content = "more" });
        await host.PostAsync(GroupMessages, new { msg_id = incoming.Id, msg_seq = 6, content = "excess" }, HttpStatusCode.TooManyRequests);
        await host.PostAsync(GroupMessages, new { content = "text", media = new { file_info = "unsupported" } }, HttpStatusCode.NotImplemented);
        await host.GetAsync(PrivateMessages + "/" + id, HttpStatusCode.NotFound);
        await host.RequestAsync(HttpMethod.Delete, GroupMessages + "/" + id);
        Assert.IsTrue((await host.Fixture.Store.GetMessageAsync(id))!.IsRecalled);
        await host.GetAsync(GroupMessages + "/" + id, HttpStatusCode.NotFound);
    }

    [TestMethod]
    public async Task C2cPassiveReplyKeepsItsTemporaryConversation()
    {
        await using var host = new Host();
        await host.StartAsync();
        await host.LoginAsync();
        var incoming = await host.Fixture.Platform.SendMessageAsync(ChatScene.Temp, Alice, Alice, Bot, [new TextSegment("ping")]);
        var reply = await host.PostAsync(PrivateMessages, new
        {
            msg_id = incoming.Id,
            content = "pong",
            message_reference = new { message_id = incoming.Id },
        });
        var stored = await host.Fixture.Store.GetMessageAsync((string)reply["id"]!);
        Assert.AreEqual(incoming.Chat, stored!.Chat);
        Assert.AreEqual(incoming.Id, stored.Content.ReplyTarget());
    }

    [TestMethod]
    public async Task GuildDirectsRecheckMembershipAndStaySeparateFromC2c()
    {
        await using var host = new Host(guildEvents: true);
        await host.StartAsync();
        await host.LoginAsync();
        var direct = await host.PostAsync("/users/@me/dms", new { recipient_id = Alice, source_guild_id = GroupId });
        var address = (string)direct["guild_id"]!;
        var messages = "/dms/" + address + "/messages";
        var sent = await host.PostAsync(messages, new { content = "&lt;dm&gt;" });
        Assert.AreEqual(address, (string?)sent["guild_id"]);
        var id = (string)sent["id"]!;
        var stored = (await host.Fixture.Store.GetMessageAsync(id))!;
        Assert.AreEqual(ChatScene.Temp, stored.Scene);
        Assert.AreEqual("<dm>", stored.Content.PlainText());
        Assert.AreEqual(GroupId, (string?)(await host.GetAsync("/channels/" + address + "/messages/" + id))["src_guild_id"]);
        await host.GetAsync(PrivateMessages + "/" + id, HttpStatusCode.NotFound);
        await host.GetAsync("/dms/" + address + "x/messages/" + id, HttpStatusCode.NotFound);
        var c2c = await host.PostAsync(PrivateMessages, new { content = "private" });
        var c2cId = (string)c2c["id"]!;
        Assert.AreEqual(Bot, (string?)(await host.GetAsync(PrivateMessages + "/" + c2cId))["author"]!["user_openid"]);
        var c2cIncoming = await host.Fixture.Platform.SendMessageAsync(ChatScene.Friend, Alice, Alice, Bot, [new TextSegment("hello")]);
        await host.RequestAsync(HttpMethod.Delete, PrivateMessages + "/" + c2cIncoming.Id, status: HttpStatusCode.Forbidden);
        var dmFrame = (await host.Api.EncodeAsync(new DomainEvent(Bot, new MessageEvent(c2cIncoming)))).Single();
        Assert.AreEqual("DIRECT_MESSAGE_CREATE", dmFrame.EventName);
        var eventReply = await host.PostAsync("/dms/" + (string?)dmFrame.Payload["d"]!["guild_id"] + "/messages",
            new { msg_id = c2cIncoming.Id, content = "reply" });
        Assert.AreEqual(ChatScene.Friend, (await host.Fixture.Store.GetMessageAsync((string)eventReply["id"]!))!.Scene);
        await host.Fixture.Store.RemoveMemberAsync(GroupId, Alice);
        await host.GetAsync(messages + "/" + id, HttpStatusCode.NotFound);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ClientCanReplyToLiveGroupEventUsingItsDiscoveryUrlAndIds(bool guildEvents)
    {
        await using var host = new Host(guildEvents);
        await host.StartAsync();
        await host.LoginAsync();
        var gateway = await host.GetAsync("/gateway/bot");
        using var socket = new ClientWebSocket();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var token = timeout.Token;
        await socket.ConnectAsync(new Uri((string)gateway["url"]!), token);
        Assert.AreEqual(10, (int)(await ReadPacketAsync())["op"]!);
        var identify = new
        {
            op = 2,
            d = new
            {
                token = host.Client.DefaultRequestHeaders.Authorization!.ToString(),
                intents = 1 << (guildEvents ? 30 : 25),
            }
        };
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(identify).AsMemory(), WebSocketMessageType.Text, true, token);
        Assert.AreEqual("READY", (string?)(await ReadPacketAsync())["t"]);

        var original = await host.Fixture.Platform.SendMessageAsync(ChatScene.Group, GroupId, Alice, Bot,
            [new MentionSegment(Bot), new TextSegment(" hi")], token);
        var dispatch = await ReadPacketAsync();
        Assert.AreEqual(guildEvents ? "AT_MESSAGE_CREATE" : "GROUP_AT_MESSAGE_CREATE", (string?)dispatch["t"]);
        var data = dispatch["d"]!;
        Assert.AreEqual(original.Id, (string?)data["id"]);
        var route = guildEvents ? $"/channels/{(string?)data["channel_id"]}/messages" : $"/v2/groups/{(string?)data["group_openid"]}/messages";
        var response = await host.PostAsync(route, new
        {
            msg_id = (string?)data["id"],
            content = "reply",
            message_reference = new { message_id = (string?)data["id"] },
        });
        var stored = await host.Fixture.Store.GetMessageAsync((string)response["id"]!, token);
        Assert.AreEqual(original.Chat, stored!.Chat);
        Assert.AreEqual(original.Id, stored.Content.ReplyTarget());
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, token);

        async Task<JsonNode> ReadPacketAsync()
        {
            using var packet = new MemoryStream();
            var buffer = new byte[2048];
            ValueWebSocketReceiveResult part;
            do
            {
                part = await socket.ReceiveAsync(buffer.AsMemory(), token);
                Assert.AreEqual(WebSocketMessageType.Text, part.MessageType);
                packet.Write(buffer.AsSpan(0, part.Count));
            } while (!part.EndOfMessage);
            return JsonNode.Parse(packet.ToArray())!;
        }
    }

    [TestMethod]
    public async Task EventAndRestEncodersHideAnonymousAuthorsAndQuotedContent()
    {
        await using var host = new Host();
        await host.StartAsync();
        await host.LoginAsync();
        var platform = host.Fixture.Platform;
        var message = await platform.SendMessageAsync(ChatScene.Group, GroupId, Alice, Bot, [new MentionSegment(Bot), new TextSegment(" hello")]);
        var frame = (await host.Api.EncodeAsync(new DomainEvent(Bot, new MessageEvent(message)))).Single();
        Assert.AreEqual("GROUP_AT_MESSAGE_CREATE", frame.EventName);
        Assert.AreEqual(frame.EventName, (string?)frame.Payload["t"]);
        Assert.AreEqual(GroupId, (string?)frame.Payload["d"]!["group_openid"]);
        Assert.IsTrue((bool)frame.Payload["d"]!["mentions"]![0]!["is_you"]!);
        Assert.IsEmpty(await host.Api.EncodeAsync(new DomainEvent(Alice, new MessageEvent(message))));
        var changed = new GroupMemberChange(GroupId, Bot, Alice, GroupMemberChangeReason.Invited);
        frame = (await host.Api.EncodeAsync(new DomainEvent(Bot, new GroupMemberAddedEvent(changed)))).Single();
        Assert.AreEqual("GROUP_ADD_ROBOT", frame.EventName);
        Assert.AreEqual(Alice, (string?)frame.Payload["d"]!["op_member_openid"]);

        await platform.SetGroupAnonymousAsync(GroupId, Bot);
        var hidden = await platform.SendMessageAsync(ChatScene.Group, GroupId, Alice, Bot,
            [new AnonymousSegment(), new TextSegment("hidden message")]);
        Assert.IsNotNull(hidden.Anonymous);
        Assert.IsEmpty(await host.Api.EncodeAsync(new DomainEvent(Bot, new MessageEvent(hidden))));
        await host.GetAsync(GroupMessages + "/" + hidden.Id, HttpStatusCode.NotFound);
        var quoted = await platform.SendMessageAsync(ChatScene.Group, GroupId, Bot, Bot,
            [new ReplySegment(hidden.Id, Alice), new TextSegment("visible")]);
        var wire = (await host.GetAsync(GroupMessages + "/" + quoted.Id)).ToJsonString();
        Assert.DoesNotContain(Alice, wire);
        Assert.DoesNotContain("hidden message", wire);
        Assert.DoesNotContain(hidden.Id, wire);
        var guildApi = new QqOfficialBotProtocol(Bot, platform, host.Settings with { QqGuildEvents = true });
        var recall = new MessageRecalled(hidden.Id, ChatScene.Group, GroupId, Alice, Alice);
        Assert.IsEmpty(await guildApi.EncodeAsync(new DomainEvent(Bot, new MessageRecalledEvent(recall))));
    }

    private sealed class Host : IAsyncDisposable
    {
        public const string App = "qq-application";
        public const string Secret = "qq-test-secret";
        public ProtocolTestFixture Fixture { get; } = new();
        public ushort Port { get; } = ProtocolTestFixture.ReserveEphemeralPort();
        public ConnectionSettings Settings { get; }
        public QqOfficialBotProtocol Api { get; }
        public ProtocolSession Session { get; }
        public HttpClient Client { get; }

        public Host(bool guildEvents = false)
        {
            Settings = new ConnectionSettings
            {
                Port = Port,
                ApplicationId = App,
                AccessToken = Secret,
                Transport = TransportMode.BotApiService,
                QqGuildEvents = guildEvents,
            };
            Api = new QqOfficialBotProtocol(Bot, Fixture.Platform, Settings);
            Session = new ProtocolSession(Api, Fixture.Platform, Settings, Fixture.Assets);
            Client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{Port}"), Timeout = TimeSpan.FromSeconds(10) };
        }

        public async Task StartAsync()
        {
            await Fixture.SeedGroupAsync();
            await Session.StartAsync();
        }

        public async Task LoginAsync()
        {
            var response = await PostAsync("/app/getAppAccessToken", new { appId = App, clientSecret = Secret });
            Assert.IsTrue(int.Parse((string)response["expires_in"]!, CultureInfo.InvariantCulture) is > 0 and <= 7200);
            Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("QQBot", (string)response["access_token"]!);
        }

        public Task<JsonNode> GetAsync(string path, HttpStatusCode status = HttpStatusCode.OK) =>
            RequestAsync(HttpMethod.Get, path, status: status);

        public Task<JsonNode> PostAsync(string path, object body, HttpStatusCode status = HttpStatusCode.OK) =>
            RequestAsync(HttpMethod.Post, path, body, status);

        public async Task<JsonNode> RequestAsync(HttpMethod method, string path, object? body = null, HttpStatusCode status = HttpStatusCode.OK)
        {
            using var request = new HttpRequestMessage(method, path);
            if (body is not null) request.Content = JsonContent.Create(body);
            using var response = await Client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.AreEqual(status, response.StatusCode, $"{method} {path}: {text}");
            return text.Length == 0 ? new JsonObject() : JsonNode.Parse(text)!;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await Session.DisposeAsync();
            await Fixture.DisposeAsync();
        }
    }
}
