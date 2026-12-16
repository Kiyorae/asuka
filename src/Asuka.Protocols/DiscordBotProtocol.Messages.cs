using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Asuka.Core;
using Microsoft.AspNetCore.Http;

namespace Asuka.Protocols;

public sealed partial class DiscordBotProtocol
{
    private static readonly ConditionalWeakTable<AsukaStore, DiscordMessageNonces> StoreNonces = new();
    private DiscordMessageNonces Nonces => StoreNonces.GetValue(Platform.Store, static _ => new(TimeProvider.System));

    private async Task<JsonObject> CreateMessageAsync(HttpContext context, Chat chat, CancellationToken token)
    {
        var body = await ReadJsonAsync(context, token).ConfigureAwait(false);
        var text = RequiredString(body, "content");
        if (text.Length > 2000) throw new BadHttpRequestException("Message content exceeds 2000 characters");
        foreach (var (field, value) in body)
        {
            if (value is null || field is "content" or "message_reference" or "nonce" or "enforce_nonce" or "allowed_mentions") continue;
            if (field is "attachments" or "embeds" or "components" or "sticker_ids" && value is JsonArray { Count: 0 }) continue;
            if (field == "tts" && value.GetValueKind() == JsonValueKind.False) continue;
            if (field == "flags" && value.GetValueKind() == JsonValueKind.Number && value.ToJsonString() == "0") continue;
            throw new BadHttpRequestException($"Unsupported message field {field}", StatusCodes.Status501NotImplemented);
        }

        var nonce = body["nonce"];
        if (nonce is not null && (nonce.GetValueKind() is not (JsonValueKind.Number or JsonValueKind.String)
            || nonce.ToString().Length > 25
            || nonce.GetValueKind() == JsonValueKind.Number && nonce.ToJsonString().IndexOfAny(['.', 'e', 'E']) >= 0))
            throw new BadHttpRequestException("Expected a string or integer nonce of up to 25 characters");
        var enforceNonce = OptionalBoolean(body, "enforce_nonce");
        var mentions = DiscordAllowedMentions.Parse(body["allowed_mentions"]);
        var segments = new List<MessageSegment>();
        if (body["message_reference"] is { } node)
        {
            if (node is not JsonObject reference
                || reference["channel_id"] is not null && RequiredString(reference, "channel_id") != chat.PeerId
                || reference["guild_id"] is not null && (chat.Scene != ChatScene.Group || RequiredString(reference, "guild_id") != chat.PeerId))
                throw new BadHttpRequestException("Invalid message reference");
            if (reference["type"] is not null && reference.GetFlexibleInt64("type") != 0)
                throw new BadHttpRequestException("Unsupported message reference type", StatusCodes.Status501NotImplemented);
            var target = await GetChannelMessageAsync(chat, RequiredString(reference, "message_id"), token).ConfigureAwait(false);
            segments.Add(new ReplySegment(target.Id, target.SenderId) { MentionAuthor = mentions.RepliedUser });
        }
        var offset = 0;
        foreach (Match match in MentionPattern().Matches(text))
        {
            var userId = match.Groups[1].Success ? match.Groups[1].Value : null;
            if (!(userId is null ? mentions.Everyone : mentions.AllowsUser(userId))) continue;
            if (match.Index > offset) segments.Add(new TextSegment(text[offset..match.Index]));
            segments.Add(new MentionSegment(userId) { HereOnly = match.Value == "@here" });
            offset = match.Index + match.Length;
        }
        if (offset < text.Length) segments.Add(new TextSegment(text[offset..]));
        Task<Message> SendAsync() => Platform.SendMessageAsync(chat.Scene, chat.PeerId, SelfId, SelfId, segments, token);
        Message sent;
        if (nonce is null) sent = await SendAsync().ConfigureAwait(false);
        else
        {
            var recent = Nonces;
            await recent.Gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (enforceNonce && recent.FindMessage(SelfId, nonce) is { } original)
                    sent = await GetMessageAsync(original, token).ConfigureAwait(false);
                else
                {
                    sent = await SendAsync().ConfigureAwait(false);
                    recent.Record(SelfId, nonce, sent.Id);
                }
            }
            finally { recent.Gate.Release(); }
        }
        return await MessageObjectAsync(sent, token).ConfigureAwait(false);
    }

    [GeneratedRegex(@"<@!?([0-9]+)>|@(?:everyone|here)\b", RegexOptions.CultureInvariant)]
    private static partial Regex MentionPattern();

    private async Task<Message> GetChannelMessageAsync(Chat chat, string id, CancellationToken token)
    {
        var message = await GetMessageAsync(id, token).ConfigureAwait(false);
        return message.Chat == chat ? message : throw UnknownRoute();
    }

    private async Task<JsonArray> ListMessagesAsync(IQueryCollection query, Chat chat, CancellationToken token)
    {
        var limit = 50;
        if (query.TryGetValue("limit", out var requested) && (!int.TryParse(requested, NumberStyles.None,
            CultureInfo.InvariantCulture, out limit) || limit is < 1 or > 100))
            throw new BadHttpRequestException("Expected a limit from 1 through 100");
        var before = query["before"];
        var after = query["after"];
        if (before.Count + after.Count > 1 || query.ContainsKey("around"))
            throw new BadHttpRequestException("Use one before or after cursor");

        long? last = before.Count == 0 ? null : (await GetChannelMessageAsync(chat, before.ToString(), token).ConfigureAwait(false)).Seq - 1;
        long? first = after.Count == 0 ? null : (await GetChannelMessageAsync(chat, after.ToString(), token).ConfigureAwait(false)).Seq;
        var messages = new Queue<Message>(limit);
        // The store reads backward by sequence and includes tombstones. Keep the nearest visible rows
        // on the requested side of the cursor and serialize them newest first.
        while (last is null || last > (first ?? 0))
        {
            var rows = await Platform.Store.GetHistoryAsync(chat.Scene, chat.PeerId, chat.SelfId, last, 100, token).ConfigureAwait(false);
            if (rows.Count == 0) break;
            for (var index = rows.Count - 1; index >= 0; index--)
            {
                var row = rows[index];
                if (row.Seq <= first) break;
                if (row.Anonymous is not null || row.IsRecalled) continue;
                if (messages.Count == limit) messages.Dequeue();
                messages.Enqueue(row);
                if (first is null && messages.Count == limit) break;
            }
            if (rows.Count < 100 || first is null && messages.Count == limit) break;
            last = rows[0].Seq - 1;
        }
        var result = new JsonArray();
        foreach (var message in messages)
            result.Add(await MessageObjectAsync(message, token).ConfigureAwait(false));
        return result;
    }

    private async Task<JsonObject> MessageObjectAsync(Message message, CancellationToken token)
    {
        var mentions = new JsonArray();
        var mentionedIds = message.Content.Mentions();
        var repliedUsers = message.Content.OfType<ReplySegment>().Where(reply => reply.MentionAuthor).Select(reply => reply.UserId);
        foreach (var id in mentionedIds.Concat(repliedUsers).OfType<string>().Distinct(StringComparer.Ordinal))
        {
            if (await Platform.Store.GetUserAsync(id, token).ConfigureAwait(false) is { } user)
                mentions.Add(UserObject(user));
        }
        var data = ChannelFields(message.Scene, message.PeerId);
        if (message.SenderId == SelfId)
        {
            var recent = Nonces;
            await recent.Gate.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (recent.FindNonce(message.Id) is { } nonce) data["nonce"] = nonce;
            }
            finally { recent.Gate.Release(); }
        }
        data["id"] = message.Id;
        data["author"] = await GetUserObjectAsync(message.SenderId, token).ConfigureAwait(false);
        data["content"] = string.Concat(message.Content.Select(segment => segment switch
        {
            MentionSegment { UserId: { } id } => $"<@{id}>",
            _ => segment.TextPreview,
        }));
        data["timestamp"] = message.Time;
        data["edited_timestamp"] = null;
        data["tts"] = false;
        data["mention_everyone"] = mentionedIds.Contains(null);
        data["mentions"] = mentions;
        data["mention_roles"] = new JsonArray();
        data["attachments"] = new JsonArray();
        data["embeds"] = new JsonArray();
        data["pinned"] = false;
        data["type"] = 0;
        if (message.Content.ReplyTarget() is { } replyId
            && await Platform.Store.GetMessageAsync(replyId, token).ConfigureAwait(false) is { Anonymous: null, IsRecalled: false } reply
            && reply.Chat == message.Chat)
        {
            data["type"] = 19;
            data["message_reference"] = new JsonObject { ["message_id"] = replyId, ["channel_id"] = message.PeerId };
        }
        var reactions = await Platform.Store.GetMessageReactionsAsync(message.Id, token).ConfigureAwait(false);
        var summaries = new JsonArray();
        foreach (var group in reactions.Where(item => item.ReactionType == DiscordReaction.StorageType)
            .GroupBy(item => item.Reaction, StringComparer.Ordinal))
        {
            if (!DiscordReaction.TryParse(group.Key, out var name, out var id)) continue;
            summaries.Add(new JsonObject
            {
                ["emoji"] = EmojiObject(name, id),
                ["count"] = group.Count(),
                ["me"] = group.Any(item => item.UserId == SelfId),
            });
        }
        if (summaries.Count != 0) data["reactions"] = summaries;
        return data;
    }

    private static JsonObject EmojiObject(string name, string? id) => new() { ["name"] = name, ["id"] = id };

    private static JsonObject ChannelFields(ChatScene scene, string peerId)
    {
        var data = new JsonObject { ["channel_id"] = peerId };
        if (scene == ChatScene.Group) data["guild_id"] = peerId;
        return data;
    }
}
