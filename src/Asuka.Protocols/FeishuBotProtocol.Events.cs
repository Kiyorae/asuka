using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Asuka.Core;

namespace Asuka.Protocols;

public sealed partial class FeishuBotProtocol
{
    public override async Task<IReadOnlyList<OutboundFrame>> EncodeAsync(
        DomainEvent domainEvent, CancellationToken cancellationToken = default)
    {
        if (domainEvent.SelfId != SelfId) return [];
        JsonObject data;
        string name;
        switch (domainEvent.Payload)
        {
            case MessageEvent { Message: var message } when message.SelfId == SelfId
                && message.Anonymous is null && !message.IsRecalled && CanRepresentText(message):
                if (!await IsVisibleAsync(message.Chat, cancellationToken).ConfigureAwait(false)) return [];
                name = "im.message.receive_v1";
                // Bound work before building the nested, JSON-escaped text and the mention objects.
                if (message.Content.Count > FeishuFrame.MaxOutboundBytes / 8
                    || message.Content.Sum(s => (long)s.TextPreview.Length + 1) > FeishuFrame.MaxOutboundBytes)
                    throw new InvalidDataException("Feishu message exceeds the gateway frame limit.");
                var fields = await MessageFieldsAsync(message, null, explicitIdType: false, cancellationToken).ConfigureAwait(false);
                fields["chat_type"] = message.Scene.IsPrivate() ? "p2p" : "group";
                data = new JsonObject
                {
                    ["message"] = fields,
                    ["sender"] = new JsonObject
                    {
                        ["sender_id"] = Identity(message.SenderId),
                        ["sender_type"] = message.SenderId == SelfId ? "app" : "user",
                        ["tenant_key"] = TenantKey,
                    },
                };
                break;
            case MessageRecalledEvent { Detail: { Anonymous: null } detail }:
                var stored = await Platform.Store.GetMessageAsync(detail.MessageId, cancellationToken).ConfigureAwait(false);
                if (stored is not { IsRecalled: true, Anonymous: null } || stored.SelfId != SelfId
                    || !await IsVisibleAsync(stored.Chat, cancellationToken).ConfigureAwait(false)) return [];
                name = "im.message.recalled_v1";
                data = new JsonObject
                {
                    ["message_id"] = "om_" + stored.Id,
                    ["chat_id"] = ChatId(stored),
                    ["recall_time"] = Timestamp(stored.RecalledAt!.Value),
                    ["recall_type"] = stored.RecalledBy == stored.SenderId ? "message_owner" : "group_manager",
                };
                break;
            default:
                return [];
        }
        var payload = new JsonObject
        {
            ["schema"] = "2.0",
            ["header"] = new JsonObject
            {
                ["event_id"] = domainEvent.Id,
                ["event_type"] = name,
                ["app_id"] = ApplicationId,
                ["tenant_key"] = TenantKey,
                ["create_time"] = Timestamp(domainEvent.Time),
                ["token"] = "",
            },
            ["event"] = data,
        };
        return [new OutboundFrame(payload, name)];
    }

    private async Task<bool> IsVisibleAsync(Chat chat, CancellationToken token) => chat.Scene == ChatScene.Group
        ? await Platform.Store.GetMemberAsync(chat.PeerId, SelfId, token).ConfigureAwait(false) is not null
        : chat.PeerId != SelfId && await Platform.Store.GetUserAsync(chat.PeerId, token).ConfigureAwait(false) is not null;

    private async Task<JsonObject> RestMessageAsync(Message message, string idType, bool explicitIdType, CancellationToken token)
    {
        if (!CanRepresentText(message)) throw Invalid("Unsupported message content.");
        var fields = await MessageFieldsAsync(message, idType, explicitIdType, token).ConfigureAwait(false);
        fields["deleted"] = message.IsRecalled;
        fields["updated"] = false;
        var app = message.SenderId == SelfId;
        var sender = new JsonObject
        {
            ["id"] = app ? ApplicationId : UserId(message.SenderId, idType),
            ["id_type"] = app ? "app_id" : idType,
            ["sender_type"] = app ? "app" : "user",
            ["tenant_key"] = TenantKey,
        };
        if (app) sender["open_bot_id"] = "ou_" + SelfId;
        fields["sender"] = sender;
        return fields;
    }

    private static bool CanRepresentText(Message message) =>
        message.Content.All(s => s is TextSegment or MentionSegment or ReplySegment);

    [GeneratedRegex(@"@_user_[0-9]+", RegexOptions.CultureInvariant)]
    private static partial Regex MentionKey();

    private async Task<JsonObject> MessageFieldsAsync(Message message, string? idType, bool explicitIdType, CancellationToken token)
    {
        var forEvent = idType is null;
        var text = new StringBuilder();
        var mentions = new JsonArray();
        var nextMention = 1;
        HashSet<string>? reserved = null;
        Dictionary<string, string> names = new(StringComparer.Ordinal);
        foreach (var segment in message.Content)
        {
            if (segment is TextSegment part) text.Append(part.Text);
            if (segment is not MentionSegment mention) continue;
            if (mention.UserId is not { } id)
            {
                text.Append("@_all");
                continue;
            }
            // Reserve literal placeholders so SDKs only substitute the actual mention.
            reserved ??= MentionKey().Matches(message.Content.PlainText()).Select(m => m.Value).ToHashSet(StringComparer.Ordinal);
            string key;
            do { key = "@_user_" + (nextMention++).ToString(CultureInfo.InvariantCulture); }
            while (reserved.Contains(key));
            text.Append(key);
            if (!names.TryGetValue(id, out var displayName))
            {
                displayName = (await Platform.Store.GetUserAsync(id, token).ConfigureAwait(false))?.DisplayName ?? id;
                names.Add(id, displayName);
            }
            var botAppId = explicitIdType && id == SelfId;
            var reference = new JsonObject
            {
                ["key"] = key,
                ["id"] = idType is null ? Identity(id) : botAppId ? ApplicationId : UserId(id, idType),
                ["name"] = displayName,
                ["tenant_key"] = TenantKey,
            };
            if (idType is not null) reference["id_type"] = botAppId ? "app_id" : idType;
            mentions.Add(reference);
        }
        var time = Timestamp(message.Time);
        var content = new JsonObject { ["text"] = text.ToString() }.ToJsonString();
        var fields = new JsonObject
        {
            ["message_id"] = "om_" + message.Id,
            ["chat_id"] = ChatId(message),
            ["create_time"] = time,
            ["update_time"] = time,
            ["mentions"] = mentions,
            [forEvent ? "message_type" : "msg_type"] = "text",
        };
        if (forEvent) fields["content"] = content;
        else fields["body"] = new JsonObject { ["content"] = content };
        if (message.Content.ReplyTarget() is { } parent) fields["parent_id"] = "om_" + parent;
        return fields;
    }

    private static JsonObject Identity(string id) => new() { ["open_id"] = "ou_" + id, ["union_id"] = "on_" + id, ["user_id"] = id };
    private static string ChatId(Message message) => (message.Scene.IsPrivate() ? "oc_p2p_" : "oc_") + message.PeerId;
    private static string Timestamp(DateTimeOffset time) => time.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
}
