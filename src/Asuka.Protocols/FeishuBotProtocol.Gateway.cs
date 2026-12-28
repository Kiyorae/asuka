using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.Http;

namespace Asuka.Protocols;

public sealed partial class FeishuBotProtocol
{
    private readonly object _gatewaySync = new();
    private readonly HashSet<Peer> _peers = [];
    private string? _ticket;
    private long _deliverySequence;

    private sealed class Peer(CancellationTokenSource lifetime)
    {
        internal long LastDelivery { get; set; }
        internal CancellationTokenSource Lifetime { get; } = lifetime;
        internal Channel<byte[]> Packets { get; } = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(16) { SingleReader = true });
    }

    private static JsonObject ClientConfig() => new()
    {
        ["ReconnectCount"] = -1,
        ["ReconnectInterval"] = 3,
        ["ReconnectNonce"] = 1,
        ["PingInterval"] = 30,
    };

    private string GetTicketUrl()
    {
        lock (_gatewaySync)
        {
            _ticket ??= Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            return $"{GatewayUrl}?service_id=1&device_id={Uri.EscapeDataString(SelfId)}&ticket={_ticket}";
        }
    }

    internal override void ResetSession()
    {
        lock (_gatewaySync)
        {
            _ticket = null;
            foreach (var peer in _peers) _ = peer.Lifetime.CancelAsync();
        }
    }

    internal override async Task HandleGatewayAsync(HttpContext context, CancellationToken token)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token, context.RequestAborted);
        var peer = new Peer(lifetime);
        lock (_gatewaySync)
        {
            if (_ticket is null || !SecretEquals(context.Request.Query["ticket"], _ticket)) throw Unauthorized();
            if (_peers.Count >= 16) throw new BadHttpRequestException("Gateway is full.", StatusCodes.Status503ServiceUnavailable);
            _peers.Add(peer);
        }
        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync().ConfigureAwait(false);
            var writer = WritePacketsAsync(peer, socket);
            WebSocketCloseStatus status;
            try
            {
                status = await ReadPacketsAsync(peer, socket, lifetime.Token).ConfigureAwait(false);
            }
            finally
            {
                lock (_gatewaySync) _peers.Remove(peer);
                peer.Packets.Writer.TryComplete();
                await writer.ConfigureAwait(false);
            }
            RecordGatewayClose(context, status);
            await socket.CloseOutputAsync(status, null, lifetime.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
        catch (Exception error) when (error is WebSocketException or IOException)
        {
            if (!token.IsCancellationRequested)
                context.Features.Set(new ProtocolFailure(ProtocolFailureKind.Gateway, null, error));
        }
        finally
        {
            lock (_gatewaySync) _peers.Remove(peer);
        }
    }

    private static async Task WritePacketsAsync(Peer peer, WebSocket socket)
    {
        try
        {
            await foreach (var packet in peer.Packets.Reader.ReadAllAsync(peer.Lifetime.Token).ConfigureAwait(false))
            {
                if (socket.State != WebSocketState.Open) return;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(peer.Lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                await socket.SendAsync(packet.AsMemory(), WebSocketMessageType.Binary, true, timeout.Token).ConfigureAwait(false);
            }
        }
        catch
        {
            await peer.Lifetime.CancelAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async Task<WebSocketCloseStatus> ReadPacketsAsync(Peer peer, WebSocket socket, CancellationToken token)
    {
        var buffer = new byte[FeishuFrame.MaxInboundBytes + 1];
        var count = 0;
        while (true)
        {
            var part = await socket.ReceiveAsync(buffer.AsMemory(count), token).ConfigureAwait(false);
            if (part.MessageType == WebSocketMessageType.Close)
                return socket.CloseStatus ?? WebSocketCloseStatus.NormalClosure;
            if (part.MessageType != WebSocketMessageType.Binary) return WebSocketCloseStatus.InvalidMessageType;
            count += part.Count;
            if (count > FeishuFrame.MaxInboundBytes) return WebSocketCloseStatus.MessageTooBig;
            if (!part.EndOfMessage) continue;
            try
            {
                var packet = FeishuFrame.Decode(buffer.AsSpan(0, count));
                if (packet is { Method: 0, Type: "ping" })
                {
                    var pong = FeishuFrame.Encode(packet.Sequence, "pong", JsonSerializer.SerializeToUtf8Bytes(ClientConfig()));
                    await peer.Packets.Writer.WriteAsync(pong, token).ConfigureAwait(false);
                }
                else if (packet.Method != 1) return WebSocketCloseStatus.ProtocolError;
                // The SDK echoes data frames with its acknowledgement payload. ACKs have no response.
            }
            catch (Exception ex) when (ex is InvalidDataException or DecoderFallbackException)
            {
                return WebSocketCloseStatus.InvalidPayloadData;
            }
            count = 0;
        }
    }

    internal override Task DeliverAsync(OutboundFrame frame, CancellationToken token)
    {
        lock (_gatewaySync)
        {
            token.ThrowIfCancellationRequested();
            if (_peers.Count == 0) return Task.CompletedTask;
            if (frame.Payload["header"] is not JsonObject header || StringField(header, "event_id") is not { } id)
                throw new InvalidDataException("Feishu event has no event ID.");
            var packet = FeishuFrame.Encode(0, "event", JsonSerializer.SerializeToUtf8Bytes(frame.Payload), id);
            foreach (var peer in _peers.OrderBy(peer => peer.LastDelivery))
            {
                if (peer.Lifetime.IsCancellationRequested) continue;
                if (peer.Packets.Writer.TryWrite(packet))
                {
                    peer.LastDelivery = ++_deliverySequence;
                    break;
                }
                _ = peer.Lifetime.CancelAsync();
            }
        }
        return Task.CompletedTask;
    }
}
