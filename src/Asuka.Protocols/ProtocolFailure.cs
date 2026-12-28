using System.Globalization;
using System.Text.Json.Nodes;

namespace Asuka.Protocols;

public enum ProtocolFailureKind
{
    None, Start, Stop, Connect, Reconnect, Parse, Request, HttpClient, HttpServer, Reply, Delivery, Deferred,
    Gateway, EventPump, Heartbeat,
}

public sealed record ProtocolFailure(ProtocolFailureKind Kind, TrafficDirection? Direction, Exception? Error = null)
{
    public static long? ResponseCode(TrafficEntry entry) =>
        entry.Direction == TrafficDirection.Reply && entry.Payload is JsonObject reply
            ? reply.GetFlexibleInt64("http_status") ?? reply.GetFlexibleInt64("retcode") : null;

    public static ProtocolFailureKind Classify(TrafficEntry entry)
    {
        if (entry.Summary == "Unparseable frame") return ProtocolFailureKind.Parse;
        if (entry.Direction != TrafficDirection.Reply || entry.Payload is not JsonObject payload)
            return ProtocolFailureKind.None;

        if (payload["http_status"] is JsonValue http && http.TryGetValue<int>(out var status) && status >= 400)
            return status >= 500 ? ProtocolFailureKind.HttpServer : ProtocolFailureKind.HttpClient;

        var state = payload["status"]?.ToString();
        if (string.Equals(state, "failed", StringComparison.OrdinalIgnoreCase))
            return ProtocolFailureKind.Reply;
        if (int.TryParse(payload["retcode"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var code)
            && code != 0 && !(code == 1 && string.Equals(state, "async", StringComparison.OrdinalIgnoreCase)))
            return ProtocolFailureKind.Reply;
        return ProtocolFailureKind.None;
    }
}
