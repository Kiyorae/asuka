using System.Diagnostics;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;

namespace Asuka.Protocols;

public abstract partial class BotApiProtocol
{
    private const int GatewayReplayLimit = 128;
    private const int GatewaySessionLimit = 64;
    private const long DiscordIntentMask = (1 << 17) - 1 | (3 << 20) | (3 << 24);
    private const long QqIntentMask = 3 | (3 << 9) | (1 << 12) | (3 << 18) | (127 << 24);
    private readonly object _gatewayLock = new();
    private readonly Dictionary<string, GatewaySession> _gatewaySessions = [];
    private readonly HashSet<GatewayPeer> _gatewayPeers = [];
    private static readonly GatewayPacket HelloPacket = new("""{"op":10,"d":{"heartbeat_interval":30000}}"""u8.ToArray());
    private static readonly GatewayPacket HeartbeatAck = new("""{"op":11,"d":null}"""u8.ToArray());
    private static readonly GatewayPacket InvalidSession = new("""{"op":9,"d":false}"""u8.ToArray());

    private sealed record GatewayPacket(byte[] Bytes, long Sequence = 0);

    private sealed class GatewayPeer(CancellationTokenSource lifetime)
    {
        public CancellationTokenSource Lifetime { get; } = lifetime;
        // Room for a full replay, RESUMED, and live dispatches arriving during replay.
        public Channel<GatewayPacket> Output { get; } = Channel.CreateBounded<GatewayPacket>(
            new BoundedChannelOptions(2 * GatewayReplayLimit + 1) { SingleReader = true });
        public GatewaySession? Session { get; set; }
    }

    // Session state and all ordering decisions are protected by _gatewayLock.
    private sealed class GatewaySession(long intents, GatewayPeer peer)
    {
        public string Id { get; } = Guid.NewGuid().ToString();
        public long Intents { get; } = intents;
        public GatewayPeer? Peer { get; set; } = peer;
        public long? DisconnectedAt { get; set; }
        public long HighestOffered { get; set; }
        public long Sequence { get; private set; }
        public Queue<GatewayPacket> Journal { get; } = new(GatewayReplayLimit);
        public List<JsonObject>? DuringIdentify { get; set; } = [];

        public GatewayPacket Append(JsonObject dispatch)
        {
            var sequence = Sequence + 1;
            dispatch["op"] = 0;
            dispatch["s"] = sequence;
            var packet = new GatewayPacket(JsonSerializer.SerializeToUtf8Bytes(dispatch), sequence);
            if (Journal.Count == GatewayReplayLimit) Journal.Dequeue();
            Journal.Enqueue(packet);
            Sequence = sequence;
            return packet;
        }
    }

    internal virtual void ResetSession()
    {
        lock (_gatewayLock)
        {
            _gatewaySessions.Clear();
            foreach (var peer in _gatewayPeers) _ = peer.Lifetime.CancelAsync();
        }
    }

    internal virtual async Task HandleGatewayAsync(HttpContext context, CancellationToken token)
    {
        if (context.Request.Path != "/gateway" || !HttpMethods.IsGet(context.Request.Method))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        var query = context.Request.Query;
        if (!context.WebSockets.IsWebSocketRequest || query.ContainsKey("compress")
            || (query.TryGetValue("encoding", out var encoding) && !string.Equals(encoding, "json", StringComparison.Ordinal)))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, context.RequestAborted);
        var peer = new GatewayPeer(lifetime);
        lock (_gatewayLock) _gatewayPeers.Add(peer);
        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            var writer = WriteGatewayPacketsAsync(peer, socket, lifetime.Token);
            WebSocketCloseStatus close;
            try
            {
                await peer.Output.Writer.WriteAsync(HelloPacket, lifetime.Token).ConfigureAwait(false);
                close = await ReadGatewayPacketsAsync(peer, socket, lifetime.Token).ConfigureAwait(false);
            }
            catch
            {
                await lifetime.CancelAsync().ConfigureAwait(false);
                throw;
            }
            finally
            {
                lock (_gatewayLock)
                {
                    var signOut = Kind == ProtocolKind.Discord && socket.CloseStatus is
                        WebSocketCloseStatus.NormalClosure or WebSocketCloseStatus.EndpointUnavailable;
                    DetachGatewayPeer(peer, signOut);
                }
                peer.Output.Writer.TryComplete();
                await writer.ConfigureAwait(false);
            }
            RecordGatewayClose(context, close);
            await socket.CloseOutputAsync(close, null, lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is WebSocketException or IOException)
        {
            if (!token.IsCancellationRequested)
                context.Features.Set(new ProtocolFailure(ProtocolFailureKind.Gateway, null, error));
        }
        finally
        {
            lock (_gatewayLock) _gatewayPeers.Remove(peer);
        }
    }

    private protected static void RecordGatewayClose(HttpContext context, WebSocketCloseStatus status)
    {
        if (status is WebSocketCloseStatus.NormalClosure or WebSocketCloseStatus.EndpointUnavailable
            or WebSocketCloseStatus.Empty) return;
        context.Features.Set(new ProtocolFailure(ProtocolFailureKind.Gateway, TrafficDirection.InboundCall));
    }

    private async Task WriteGatewayPacketsAsync(GatewayPeer peer, WebSocket socket, CancellationToken token)
    {
        try
        {
            await foreach (var packet in peer.Output.Reader.ReadAllAsync(token).ConfigureAwait(false))
            {
                token.ThrowIfCancellationRequested();
                if (socket.State == WebSocketState.CloseReceived) return;
                if (packet.Sequence > 0)
                {
                    lock (_gatewayLock)
                    {
                        if (peer.Session is not { } session) continue;
                        session.HighestOffered = Math.Max(session.HighestOffered, packet.Sequence);
                    }
                }
                await socket.SendAsync(packet.Bytes.AsMemory(), WebSocketMessageType.Text, true, token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch
        {
            await peer.Lifetime.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    private async Task<WebSocketCloseStatus> ReadGatewayPacketsAsync(GatewayPeer peer, WebSocket socket, CancellationToken token)
    {
        // One extra byte distinguishes a full, fragmented 4096-byte message from overflow.
        var buffer = new byte[4097];
        var count = 0;
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(count), token).ConfigureAwait(false);
            if (part.MessageType == WebSocketMessageType.Close)
                return socket.CloseStatus ?? WebSocketCloseStatus.NormalClosure;
            count += part.Count;
            if (part.MessageType != WebSocketMessageType.Text || count == buffer.Length) break;
            if (!part.EndOfMessage) continue;
            JsonObject? packet;
            try
            {
                packet = JsonNode.Parse(buffer.AsSpan(0, count), documentOptions: new() { AllowDuplicateProperties = false }) as JsonObject;
            }
            catch (JsonException) { break; }
            count = 0;
            var data = packet?["d"];
            var opcode = GatewayInteger(packet?["op"]);
            switch (opcode)
            {
                case 1 when data is null || GatewayInteger(data) is not null:
                    await peer.Output.Writer.WriteAsync(HeartbeatAck, token).ConfigureAwait(false);
                    continue;
                case 2 or 6 when data is JsonObject body && peer.Session is null && GatewayString(body["token"]) is { } credential
                    && (Authorized(credential) || (Kind == ProtocolKind.Discord && Authorized("Bot " + credential))):
                    if (opcode == 2
                        ? await IdentifyGatewayAsync(peer, body, token).ConfigureAwait(false)
                        : ResumeGateway(peer, body))
                        continue;
                    break;
                case 3 or 4 or 8 when Kind == ProtocolKind.Discord:
                    lock (_gatewayLock)
                    {
                        if (peer.Session is { HighestOffered: > 0 }) continue;
                    }
                    break;
                case { } unknown when unknown is not (1 or 2 or 3 or 4 or 6):
                    return WebSocketCloseStatus.ProtocolError;
            }
            break;
        }
        lock (_gatewayLock) DetachGatewayPeer(peer, discard: true);
        await peer.Output.Writer.WriteAsync(InvalidSession, token).ConfigureAwait(false);
        return WebSocketCloseStatus.PolicyViolation;
    }

    private static long? GatewayInteger(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<double>(out var number)
        && number is >= 0 and <= 9_007_199_254_740_991 && Math.Truncate(number) == number ? (long)number : null;

    private static string? GatewayString(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private async Task<bool> IdentifyGatewayAsync(GatewayPeer peer, JsonObject data, CancellationToken token)
    {
        var mask = Kind == ProtocolKind.Discord ? DiscordIntentMask : QqIntentMask;
        if (GatewayInteger(data["intents"]) is not { } intents || (intents & ~mask) != 0
            || (data.ContainsKey("shard") && (data["shard"] is not JsonArray { Count: 2 } shard
                || GatewayInteger(shard[0]) != 0 || GatewayInteger(shard[1]) != 1))
            || (data.ContainsKey("compress") && data["compress"]?.GetValueKind() != JsonValueKind.False)
            || (data.ContainsKey("properties") && data["properties"] is not JsonObject))
            return false;

        var session = new GatewaySession(intents, peer);
        lock (_gatewayLock)
        {
            token.ThrowIfCancellationRequested();
            PruneGatewaySessions();
            if (_gatewaySessions.Count == GatewaySessionLimit)
            {
                var oldest = _gatewaySessions.Values.Where(s => s.DisconnectedAt.HasValue).MinBy(s => s.DisconnectedAt);
                if (oldest is null) return false;
                _gatewaySessions.Remove(oldest.Id);
            }
            _gatewaySessions.Add(session.Id, session);
            peer.Session = session;
        }

        var user = await Platform.Store.GetUserAsync(SelfId, token).ConfigureAwait(false);
        if (user is null) return false;
        var ready = new JsonObject
        {
            ["session_id"] = session.Id,
            ["shard"] = new JsonArray(0, 1),
            ["user"] = new JsonObject
            {
                ["id"] = SelfId,
                ["username"] = user.DisplayName,
                ["bot"] = true,
                ["avatar"] = null,
                ["discriminator"] = "0"
            },
        };
        if (Kind == ProtocolKind.Discord)
        {
            var groups = await Platform.Store.GetGroupsContainingAsync(SelfId, token).ConfigureAwait(false);
            ready["v"] = 10;
            ready["resume_gateway_url"] = GatewayUrl;
            ready["application"] = new JsonObject { ["id"] = ApplicationId, ["flags"] = 0 };
            ready["guilds"] = new JsonArray(groups.Select(g => new JsonObject { ["id"] = g.Id, ["unavailable"] = true }).ToArray());
            await SendInitialAsync("READY", ready).ConfigureAwait(false);
            if ((intents & 1) != 0 && this is DiscordBotProtocol discord)
            {
                foreach (var group in groups)
                {
                    var guild = await discord.GetGuildAsync(group.Id, token).ConfigureAwait(false);
                    FilterInitialGuild(guild, intents);
                    await SendInitialAsync("GUILD_CREATE", guild).ConfigureAwait(false);
                }
            }
        }
        else
        {
            ready["version"] = 1;
            await SendInitialAsync("READY", ready).ConfigureAwait(false);
        }
        lock (_gatewayLock)
        {
            token.ThrowIfCancellationRequested();
            foreach (var dispatch in session.DuringIdentify!) PublishGatewayDispatch(session, dispatch);
            session.DuringIdentify = null;
        }
        return true;

        ValueTask SendInitialAsync(string name, JsonObject body)
        {
            lock (_gatewayLock)
            {
                token.ThrowIfCancellationRequested();
                return peer.Output.Writer.WriteAsync(session.Append(new JsonObject { ["t"] = name, ["d"] = body }), token);
            }
        }
    }

    private bool ResumeGateway(GatewayPeer peer, JsonObject data)
    {
        if (GatewayString(data["session_id"]) is not { } id || GatewayInteger(data["seq"]) is not { } acknowledged)
            return false;
        lock (_gatewayLock)
        {
            peer.Lifetime.Token.ThrowIfCancellationRequested();
            PruneGatewaySessions();
            if (!_gatewaySessions.TryGetValue(id, out var session) || session.DuringIdentify is not null
                || acknowledged < session.Sequence - session.Journal.Count || acknowledged > session.HighestOffered)
                return false;
            if (session.Peer is { } previous && previous != peer)
            {
                previous.Session = null;
                _ = previous.Lifetime.CancelAsync();
            }
            session.Peer = peer;
            session.DisconnectedAt = null;
            peer.Session = session;
            foreach (var missed in session.Journal)
            {
                if (missed.Sequence > acknowledged) EnqueueGatewayPacket(peer, missed);
            }
            PublishGatewayDispatch(session, new JsonObject { ["t"] = "RESUMED", ["d"] = new JsonObject() });
            return true;
        }
    }

    private void PruneGatewaySessions()
    {
        var now = Stopwatch.GetTimestamp();
        foreach (var session in _gatewaySessions.Values)
        {
            if (session.DisconnectedAt is { } time && Stopwatch.GetElapsedTime(time, now) >= TimeSpan.FromMinutes(1))
                _gatewaySessions.Remove(session.Id);
        }
    }

    private void DetachGatewayPeer(GatewayPeer peer, bool discard)
    {
        if (peer.Session is not { } session) return;
        peer.Session = null;
        session.Peer = null;
        if (discard || session.HighestOffered == 0 || session.DuringIdentify is not null)
            _gatewaySessions.Remove(session.Id);
        else
            session.DisconnectedAt = Stopwatch.GetTimestamp();
    }

    internal virtual Task DeliverAsync(OutboundFrame frame, CancellationToken token)
    {
        lock (_gatewayLock)
        {
            token.ThrowIfCancellationRequested();
            PruneGatewaySessions();
            if (GatewayString(frame.Payload["t"]) is not { } name || !frame.Payload.ContainsKey("d")
                || (frame.EventName is not null && frame.EventName != name))
                return Task.CompletedTask;

            foreach (var session in _gatewaySessions.Values)
            {
                if (GatewayDispatch(frame.Payload, name, session.Intents) is not { } dispatch) continue;
                if (session.DuringIdentify is { } staged)
                {
                    if (staged.Count < GatewayReplayLimit) staged.Add(dispatch);
                    else _ = session.Peer!.Lifetime.CancelAsync();
                }
                else PublishGatewayDispatch(session, dispatch);
            }
        }
        return Task.CompletedTask;
    }

    private static void PublishGatewayDispatch(GatewaySession session, JsonObject dispatch)
    {
        var packet = session.Append(dispatch);
        if (session.Peer is { } peer) EnqueueGatewayPacket(peer, packet);
    }

    private static void EnqueueGatewayPacket(GatewayPeer peer, GatewayPacket packet)
    {
        if (!peer.Output.Writer.TryWrite(packet)) _ = peer.Lifetime.CancelAsync();
    }

    private JsonObject? GatewayDispatch(JsonObject payload, string name, long intents)
    {
        var data = payload["d"] as JsonObject;
        bool guild = data?["guild_id"] is not null;
        var discord = Kind == ProtocolKind.Discord;
        var bit = name switch
        {
            "GUILD_CREATE" or "GUILD_UPDATE" or "GUILD_DELETE" or "CHANNEL_CREATE" or "CHANNEL_UPDATE" or "CHANNEL_DELETE" => 0,
            "GUILD_MEMBER_ADD" or "GUILD_MEMBER_UPDATE" or "GUILD_MEMBER_REMOVE" => 1,
            "MESSAGE_CREATE" or "MESSAGE_DELETE" => discord && !guild ? 12 : 9,
            "MESSAGE_REACTION_ADD" or "MESSAGE_REACTION_REMOVE" => discord && !guild ? 13 : 10,
            _ when discord => name switch
            {
                "MESSAGE_UPDATE" or "MESSAGE_DELETE_BULK" => guild ? 9 : 12,
                "MESSAGE_REACTION_REMOVE_ALL" or "MESSAGE_REACTION_REMOVE_EMOJI" => guild ? 10 : 13,
                "TYPING_START" => guild ? 11 : 14,
                "MESSAGE_POLL_VOTE_ADD" or "MESSAGE_POLL_VOTE_REMOVE" => guild ? 24 : 25,
                _ => -1,
            },
            "DIRECT_MESSAGE_CREATE" or "DIRECT_MESSAGE_DELETE" => 12,
            "GROUP_MEMBER_ADD" or "GROUP_MEMBER_REMOVE" => 24,
            "C2C_MESSAGE_CREATE" or "GROUP_AT_MESSAGE_CREATE" or "FRIEND_ADD" or "FRIEND_DEL" or "C2C_MSG_REJECT"
                or "C2C_MSG_RECEIVE" or "GROUP_ADD_ROBOT" or "GROUP_DEL_ROBOT" or "GROUP_MSG_REJECT" or "GROUP_MSG_RECEIVE" => 25,
            "INTERACTION_CREATE" => 26,
            "MESSAGE_AUDIT_PASS" or "MESSAGE_AUDIT_REJECT" => 27,
            "AT_MESSAGE_CREATE" or "PUBLIC_MESSAGE_DELETE" => 30,
            _ => -1,
        };
        var unconditional = discord && (name == "INTERACTION_CREATE"
            || (name == "GUILD_MEMBER_UPDATE" && GatewayString((data?["user"] as JsonObject)?["id"]) == SelfId));
        if (!unconditional && (bit < 0 || (intents & (1L << bit)) == 0)) return null;
        if (!discord) return (JsonObject)payload.DeepClone();

        var body = payload["d"]?.DeepClone();
        if (body is JsonObject fields)
        {
            if (name is "MESSAGE_CREATE" or "MESSAGE_UPDATE" && guild && (intents & (1 << 15)) == 0)
                RedactGatewayMessage(fields);
            else if (name == "GUILD_CREATE") FilterInitialGuild(fields, intents);
            else if (name == "GUILD_UPDATE")
            {
                foreach (var key in GuildSnapshotFields) fields.Remove(key);
            }
        }
        return new JsonObject { ["t"] = name, ["d"] = body };
    }

    private static readonly string[] GuildSnapshotFields = ["members", "presences", "channels", "threads", "voice_states",
        "stage_instances", "guild_scheduled_events", "soundboard_sounds", "large", "joined_at", "member_count"];
    private static readonly string[] GuildUserLists = ["members", "presences"];
    private static readonly string[] MessageContentLists = ["embeds", "attachments", "components", "message_snapshots"];

    private void FilterInitialGuild(JsonObject guild, long intents)
    {
        if ((intents & (1 << 8)) != 0 && guild.GetFlexibleInt64("member_count") is not > 75_000) return;
        var visible = new HashSet<string>(StringComparer.Ordinal) { SelfId };
        if (guild["voice_states"] is JsonArray voices)
        {
            foreach (var voice in voices.OfType<JsonObject>())
                if (GatewayString(voice["user_id"]) is { } id) visible.Add(id);
        }
        foreach (var key in GuildUserLists)
        {
            if (guild[key] is JsonArray users)
            {
                for (var i = users.Count - 1; i >= 0; i--)
                {
                    if ((users[i] as JsonObject)?["user"] is not JsonObject user
                        || GatewayString(user["id"]) is not { } id || !visible.Contains(id))
                        users.RemoveAt(i);
                }
            }
            else guild[key] = new JsonArray();
        }
    }

    private void RedactGatewayMessage(JsonObject message)
    {
        if (message["referenced_message"] is JsonObject referenced) RedactGatewayMessage(referenced);
        if (GatewayString((message["author"] as JsonObject)?["id"]) == SelfId
            || (message["mentions"] is JsonArray mentions && mentions.OfType<JsonObject>().Any(u => GatewayString(u["id"]) == SelfId)))
            return;
        if (message.ContainsKey("content")) message["content"] = "";
        foreach (var key in MessageContentLists)
            if (message.ContainsKey(key)) message[key] = new JsonArray();
        message.Remove("poll");
    }
}
