using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using Asuka.Core;
using Asuka.Protocols;

namespace Asuka.Tests.Protocols;

[TestClass]
public sealed class FeishuSessionTests
{
    private const string Self = ProtocolTestFixture.SelfId;
    private const string Peer = ProtocolTestFixture.SenderId;
    private const string Group = ProtocolTestFixture.GroupId;
    private const string AppId = "cli_test";
    private const string Secret = "feishu-loopback-secret";
    private const string Chats = "/open-apis/im/v1/chats";
    private const string Messages = "/open-apis/im/v1/messages";
    private const string Tenant = "/open-apis/auth/v3/tenant_access_token/internal";
    private const string Endpoint = "/callback/ws/endpoint";
    private const string Info = "/open-apis/bot/v3/info";

    [TestMethod]
    public async Task BotInfoReturnsAPublicSvgWhileAccountDataRequiresBearer()
    {
        await using var host = new Host();
        await host.StartAsync();
        await host.AuthorizeAsync();
        var info = await host.GetAsync(Info);
        var url = new Uri((string)info["bot"]!["avatar_url"]!);
        Assert.AreEqual(new Uri(host.Http.BaseAddress!, "/bot/avatar.svg"), url);
        host.Http.DefaultRequestHeaders.Authorization = null;
        using var avatar = await host.Http.GetAsync(url);
        Assert.AreEqual(HttpStatusCode.OK, avatar.StatusCode);
        Assert.AreEqual("image/svg+xml", avatar.Content.Headers.ContentType?.MediaType);
        var svg = XElement.Parse(await avatar.Content.ReadAsStringAsync());
        Assert.AreEqual(XName.Get("svg", "http://www.w3.org/2000/svg"), svg.Name);
        await host.GetAsync(Info, HttpStatusCode.Unauthorized);
        await host.GetAsync(Chats, HttpStatusCode.Unauthorized);
    }

    [TestMethod]
    public async Task BootstrapRequiresAppCredentialsAndRestartRevokesBothCredentials()
    {
        await using var host = new Host();
        await host.StartAsync();
        await host.PostAsync(Tenant, new { app_id = Self, app_secret = Secret }, HttpStatusCode.Unauthorized);
        await host.PostAsync(Endpoint, new JsonObject { ["AppID"] = AppId, ["AppSecret"] = "wrong" }, HttpStatusCode.Unauthorized);
        host.Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Secret);
        await host.GetAsync(Info, HttpStatusCode.Unauthorized);
        await host.AuthorizeAsync();
        var info = await host.GetAsync(Info);
        Assert.AreEqual("ou_" + Self, (string?)info["bot"]!["open_id"]);
        Assert.AreEqual("Asuka Bot", (string?)info["bot"]!["app_name"]);
        var url = await host.BootstrapAsync();
        await host.Session.StopAsync();
        await host.Session.StartAsync();
        await host.GetAsync(Info, HttpStatusCode.Unauthorized);
        using var expired = new ClientWebSocket();
        await Assert.ThrowsExactlyAsync<WebSocketException>(() => expired.ConnectAsync(url, host.Timeout.Token));
        var fresh = await host.BootstrapAsync();
        Assert.AreNotEqual(url, fresh);
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(fresh, host.Timeout.Token);
    }

    [TestMethod]
    public async Task ChatsMembersAndMessagesRespectIdentityMembershipMuteAndRecallPermissions()
    {
        await using var host = new Host();
        await host.StartAsync();
        await host.AuthorizeAsync();
        var chatPath = Chats + "/oc_" + Group;
        var groups = await host.GetAsync(Chats);
        Assert.HasCount(1, groups["data"]!["items"]!.AsArray());
        Assert.AreEqual("oc_" + Group, (string?)groups["data"]!["items"]![0]!["chat_id"]);
        Assert.AreEqual("Protocol Test Group", (string?)(await host.GetAsync(chatPath))["data"]!["name"]);
        Assert.AreEqual("p2p", (string?)(await host.GetAsync(Chats + "/oc_p2p_" + Peer))["data"]!["chat_mode"]);
        var pageUrl = chatPath + "/members?member_id_type=union_id&page_size=1";
        var first = (await host.GetAsync(pageUrl))["data"]!;
        Assert.IsTrue((bool)first["has_more"]!);
        var last = (await host.GetAsync(pageUrl + "&page_token=" + (string?)first["page_token"]))["data"]!;
        Assert.IsFalse((bool)last["has_more"]!);
        CollectionAssert.AreEquivalent(new[] { "on_" + Self, "on_" + Peer },
            new[] { (string?)first["items"]![0]!["member_id"], (string?)last["items"]![0]!["member_id"] });
        var draft = new { msg_type = "text", receive_id = "oc_" + Group, content = """{"text":"blocked"}""" };
        await host.Fixture.Store.SaveAsync(new GroupMember(Group, Self, mutedUntil: DateTimeOffset.UtcNow.AddMinutes(1)));
        await host.PostAsync(Messages + "?receive_id_type=chat_id", draft, HttpStatusCode.Forbidden);
        var incoming = await host.Fixture.Platform.SendMessageAsync(ChatScene.Group, Group, Peer, Self, [new TextSegment("hello")]);
        using var denied = await host.Http.DeleteAsync(Messages + "/om_" + incoming.Id);
        Assert.AreEqual(HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.IsFalse((await host.Fixture.Store.GetMessageAsync(incoming.Id))!.IsRecalled);
        var foreign = new Message(ChatScene.Group, Group, Peer, "other-bot", [new TextSegment("foreign")], MessageDirection.Outgoing);
        await host.Fixture.Store.SaveAsync(foreign);
        await host.GetAsync(Messages + "/om_" + foreign.Id, HttpStatusCode.NotFound);
        await host.Fixture.Store.RemoveMemberAsync(Group, Self);
        await host.GetAsync(chatPath + "/members", HttpStatusCode.Forbidden);
        await host.GetAsync(Messages + "/om_" + incoming.Id, HttpStatusCode.Forbidden);
        Assert.IsEmpty((await host.GetAsync(Chats))["data"]!["items"]!.AsArray());
    }

    [TestMethod]
    public async Task FragmentedPingAndBinaryEventsDriveTheSdkMessageLoop()
    {
        await using var host = new Host();
        await host.StartAsync();
        await host.AuthorizeAsync();
        var token = host.Timeout.Token;
        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(await host.BootstrapAsync(), token);
        // Independently encoded proto2 ping, seq_id=300, log_id=0, service=1, method=0.
        var ping = Convert.FromHexString("08AC021000180120002A0C0A0474797065120470696E67");
        await socket.SendAsync(ping.AsMemory(0, 5), WebSocketMessageType.Binary, false, token);
        await socket.SendAsync(ping.AsMemory(5), WebSocketMessageType.Binary, true, token);
        var pong = await ReadFrameAsync(socket, token);
        Assert.AreEqual(300L, pong.Sequence);
        Assert.AreEqual(0, pong.Method);
        Assert.AreEqual("pong", pong.Headers["type"]);
        Assert.AreEqual(30, (int)pong.Payload["PingInterval"]!);

        await host.Fixture.Platform.SetGroupAnonymousAsync(Group, Self);
        var anonymous = await host.Fixture.Platform.SendMessageAsync(ChatScene.Group, Group, Peer, Self,
            [new AnonymousSegment(), new TextSegment("hidden")]);
        await host.GetAsync(Messages + "/om_" + anonymous.Id, HttpStatusCode.NotFound);
        await host.Fixture.Platform.RecallMessageAsync(anonymous.Id, Peer);
        var incoming = await host.Fixture.Platform.SendMessageAsync(ChatScene.Friend, Peer, Peer, Self, [new TextSegment("ping 飞书")]);
        var dispatch = await ReadFrameAsync(socket, token);
        Assert.AreEqual(1, dispatch.Method);
        Assert.AreEqual("event", dispatch.Headers["type"]);
        Assert.AreEqual("1", dispatch.Headers["sum"]);
        Assert.AreEqual("0", dispatch.Headers["seq"]);
        Assert.AreEqual("2.0", (string?)dispatch.Payload["schema"]);
        var header = dispatch.Payload["header"]!;
        Assert.AreEqual((string?)header["event_id"], dispatch.Headers["message_id"]);
        Assert.AreEqual(dispatch.Headers["message_id"], dispatch.Headers["trace_id"]);
        Assert.AreEqual("im.message.receive_v1", (string?)header["event_type"]);
        Assert.AreEqual(AppId, (string?)header["app_id"]);
        var received = dispatch.Payload["event"]!;
        Assert.AreEqual("ou_" + Peer, (string?)received["sender"]!["sender_id"]!["open_id"]);
        Assert.AreEqual("oc_p2p_" + Peer, (string?)received["message"]!["chat_id"]);
        Assert.AreEqual("om_" + incoming.Id, (string?)received["message"]!["message_id"]);
        Assert.AreEqual("ping 飞书", (string?)JsonNode.Parse((string)received["message"]!["content"]!)!["text"]);
        var ack = Convert.FromHexString("0800100018012001420C7B22636F6465223A3230307D");
        await socket.SendAsync(ack.AsMemory(), WebSocketMessageType.Binary, true, token);
        var sent = (await host.PostAsync(Messages + "?receive_id_type=open_id", new
        {
            receive_id = (string?)received["sender"]!["sender_id"]!["open_id"],
            msg_type = "text",
            content = """{"text":"pong"}""",
        }))["data"]!;
        var id = (string)sent["message_id"]!;
        var stored = await host.Fixture.Store.GetMessageAsync(id[3..]);
        Assert.IsNotNull(stored);
        Assert.AreEqual("pong", stored.Content.PlainText());
        Assert.AreEqual(Self, stored.SenderId);
        Assert.IsTrue(JsonNode.DeepEquals(sent, (await host.GetAsync(Messages + "/" + id))["data"]!["items"]![0]));
        var reply = await host.PostAsync(Messages + "/" + id + "/reply", new { msg_type = "text", content = """{"text":"quoted"}""" });
        Assert.AreEqual(id, (string?)reply["data"]!["parent_id"]);
        using var recalled = await host.Http.DeleteAsync(Messages + "/" + id);
        Assert.AreEqual(HttpStatusCode.OK, recalled.StatusCode);
        Assert.IsTrue((await host.Fixture.Store.GetMessageAsync(stored.Id))!.IsRecalled);
        await host.GetAsync(Messages + "/" + id, HttpStatusCode.NotFound);
        await host.Fixture.Platform.RecallMessageAsync(incoming.Id, Peer);
        var recall = await ReadFrameAsync(socket, token);
        Assert.AreEqual("im.message.recalled_v1", (string?)recall.Payload["header"]!["event_type"]);
        Assert.AreEqual("om_" + incoming.Id, (string?)recall.Payload["event"]!["message_id"]);
    }

    [TestMethod]
    public async Task EachEventGoesToOnlyOneConnectedSdk()
    {
        await using var host = new Host();
        await host.StartAsync();
        using var first = new ClientWebSocket();
        using var second = new ClientWebSocket();
        var token = host.Timeout.Token;
        var endpoint = await host.BootstrapAsync();
        await first.ConnectAsync(endpoint, token);
        await second.ConnectAsync(endpoint, token);

        var a = await host.Fixture.Platform.SendMessageAsync(ChatScene.Group, Group, Peer, Self, [new TextSegment("a")]);
        var b = await host.Fixture.Platform.SendMessageAsync(ChatScene.Group, Group, Peer, Self, [new TextSegment("b")]);
        var events = await Task.WhenAll(ReadFrameAsync(first, token), ReadFrameAsync(second, token));
        CollectionAssert.AreEquivalent(new[] { "om_" + a.Id, "om_" + b.Id },
            events.Select(e => (string?)e.Payload["event"]!["message"]!["message_id"]).ToArray());
    }

    [TestMethod]
    [DataRow(WebSocketMessageType.Text, WebSocketCloseStatus.InvalidMessageType)]
    [DataRow(WebSocketMessageType.Binary, WebSocketCloseStatus.InvalidPayloadData)]
    [DataRow(WebSocketMessageType.Binary, WebSocketCloseStatus.MessageTooBig)]
    public async Task GatewayClosesInvalidOrOversizedMessages(WebSocketMessageType type, WebSocketCloseStatus expected)
    {
        await using var host = new Host();
        await host.StartAsync();
        using var socket = new ClientWebSocket();
        var token = host.Timeout.Token;
        await socket.ConnectAsync(await host.BootstrapAsync(), token);
        var input = expected == WebSocketCloseStatus.MessageTooBig ? new byte[64 * 1024 + 1] : new byte[] { 42, 127, 1 };
        await socket.SendAsync(input.AsMemory(), type, true, token);
        var result = await socket.ReceiveAsync(new byte[64].AsMemory(), token);
        Assert.AreEqual(WebSocketMessageType.Close, result.MessageType);
        Assert.AreEqual(expected, socket.CloseStatus);
    }

    private sealed record Frame(long Sequence, int Method, Dictionary<string, string> Headers, JsonNode Payload);

    // Read the published Frame/Header schema independently of the server codec.
    private static async Task<Frame> ReadFrameAsync(ClientWebSocket socket, CancellationToken token)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[1024];
        ValueWebSocketReceiveResult part;
        do
        {
            part = await socket.ReceiveAsync(chunk.AsMemory(), token);
            Assert.AreEqual(WebSocketMessageType.Binary, part.MessageType);
            buffer.Write(chunk, 0, part.Count);
        } while (!part.EndOfMessage);
        buffer.Position = 0;
        using var reader = new BinaryReader(buffer, Encoding.UTF8);
        Assert.AreEqual(8, (int)reader.ReadByte());
        var sequence = reader.Read7BitEncodedInt64();
        Assert.AreEqual(16, (int)reader.ReadByte());
        _ = reader.Read7BitEncodedInt64();
        Assert.AreEqual(24, (int)reader.ReadByte());
        Assert.AreEqual(1, reader.Read7BitEncodedInt());
        Assert.AreEqual(32, (int)reader.ReadByte());
        var method = reader.Read7BitEncodedInt();
        var headers = new Dictionary<string, string>(StringComparer.Ordinal);
        var tag = reader.ReadByte();
        while (tag == 42)
        {
            var length = reader.Read7BitEncodedInt();
            var start = buffer.Position;
            Assert.AreEqual(10, (int)reader.ReadByte());
            var key = reader.ReadString();
            Assert.AreEqual(18, (int)reader.ReadByte());
            headers.Add(key, reader.ReadString());
            Assert.AreEqual(start + length, buffer.Position);
            tag = reader.ReadByte();
        }
        Assert.AreEqual(66, (int)tag);
        var payload = JsonNode.Parse(reader.ReadBytes(reader.Read7BitEncodedInt()))!;
        Assert.AreEqual(buffer.Length, buffer.Position);
        return new Frame(sequence, method, headers, payload);
    }

    private sealed class Host : IAsyncDisposable
    {
        internal ProtocolTestFixture Fixture { get; } = new();
        internal ProtocolSession Session { get; }
        internal HttpClient Http { get; }
        internal CancellationTokenSource Timeout { get; } = new(TimeSpan.FromSeconds(15));

        internal Host()
        {
            var settings = new ConnectionSettings
            {
                Transport = TransportMode.BotApiService,
                Port = ProtocolTestFixture.ReserveEphemeralPort(),
                ApplicationId = AppId,
                AccessToken = Secret,
            };
            Session = new ProtocolSession(new FeishuBotProtocol(Self, Fixture.Platform, settings), Fixture.Platform, settings);
            Http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{settings.Port}"), Timeout = TimeSpan.FromSeconds(5) };
        }

        internal async Task StartAsync()
        {
            await Fixture.SeedGroupAsync();
            await Session.StartAsync();
        }

        internal async Task AuthorizeAsync()
        {
            var auth = await PostAsync(Tenant, new { app_id = AppId, app_secret = Secret });
            Assert.IsTrue((int)auth["expire"]! is > 0 and <= 7200);
            Http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", (string?)auth["tenant_access_token"]);
        }

        internal async Task<Uri> BootstrapAsync()
        {
            var credentials = new JsonObject { ["AppID"] = AppId, ["AppSecret"] = Secret };
            using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(credentials.ToJsonString()));
            using var response = await Http.PostAsync(Endpoint, content, Timeout.Token);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var result = await response.Content.ReadFromJsonAsync<JsonNode>(Timeout.Token);
            return new Uri((string)result!["data"]!["URL"]!);
        }

        internal async Task<JsonNode> PostAsync(string path, object body, HttpStatusCode status = HttpStatusCode.OK)
        {
            using var response = await Http.PostAsJsonAsync(path, body);
            return await ReadResponseAsync(response, status);
        }

        internal async Task<JsonNode> GetAsync(string path, HttpStatusCode status = HttpStatusCode.OK)
        {
            using var response = await Http.GetAsync(path);
            return await ReadResponseAsync(response, status);
        }

        private static async Task<JsonNode> ReadResponseAsync(HttpResponseMessage response, HttpStatusCode status)
        {
            var content = await response.Content.ReadAsStringAsync();
            Assert.AreEqual(status, response.StatusCode, content);
            var json = JsonNode.Parse(content)!;
            Assert.AreEqual(status == HttpStatusCode.OK, (int)json["code"]! == 0);
            return json;
        }

        public async ValueTask DisposeAsync()
        {
            Http.Dispose();
            Timeout.Dispose();
            await Session.DisposeAsync();
            await Fixture.DisposeAsync();
        }
    }
}
