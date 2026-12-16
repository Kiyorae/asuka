using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Asuka.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;

namespace Asuka.Protocols;

public sealed partial class QqOfficialBotProtocol
{
    private sealed record Direct(Chat Chat, string? SourceGuild);
    private sealed record ReplyWindow(DateTimeOffset Expires, HashSet<int> Sequences);

    private byte[] _directKey = RandomNumberGenerator.GetBytes(32);
    private readonly Dictionary<string, ReplyWindow> _replies = new(StringComparer.Ordinal);
    private readonly object _replyLock = new();

    internal override void ResetSession()
    {
        base.ResetSession();
        Interlocked.Exchange(ref _directKey, RandomNumberGenerator.GetBytes(32));
        lock (_replyLock) _replies.Clear();
    }

    private async Task<JsonObject> CreateDirectAsync(HttpContext context, CancellationToken token)
    {
        var body = await ReadJsonAsync(context, token).ConfigureAwait(false);
        OnlyFields(body, "recipient_id", "source_guild_id");
        var peer = RequiredString(body, "recipient_id");
        var guild = RequiredString(body, "source_guild_id");
        await ScopedGroupAsync(guild, token).ConfigureAwait(false);
        await MemberAsync(guild, peer, token).ConfigureAwait(false);
        var chat = await GetChatAsync(peer, false, token).ConfigureAwait(false);
        var address = DirectAddress(chat with { Scene = ChatScene.Temp }, guild);
        return new JsonObject { ["guild_id"] = address, ["channel_id"] = address, ["create_time"] = Timestamp(DateTimeOffset.UtcNow) };
    }

    private string DirectAddress(Chat chat, string? guild)
    {
        var claims = WebEncoders.Base64UrlEncode(JsonSerializer.SerializeToUtf8Bytes(new Direct(chat, guild)));
        return $"dm.{claims}.{SignDirect(claims)}";
    }

    private string SignDirect(string claims) =>
        WebEncoders.Base64UrlEncode(HMACSHA256.HashData(Volatile.Read(ref _directKey), Encoding.UTF8.GetBytes(claims)));

    private async Task<Direct> OpenDirectAsync(string address, CancellationToken token)
    {
        if (address.Length > 8192 || address.Split('.') is not ["dm", var claims, var tag] || !SecretEquals(tag, SignDirect(claims)))
            throw Missing();
        var direct = JsonSerializer.Deserialize<Direct>(WebEncoders.Base64UrlDecode(claims)) ?? throw Missing();
        if (!direct.Chat.Scene.IsPrivate() || direct.Chat.SelfId != SelfId) throw Missing();
        await GetChatAsync(direct.Chat.PeerId, false, token).ConfigureAwait(false);
        if (direct.SourceGuild is { } guild)
        {
            await ScopedGroupAsync(guild, token).ConfigureAwait(false);
            await MemberAsync(guild, direct.Chat.PeerId, token).ConfigureAwait(false);
        }
        return direct;
    }

    private async Task<JsonNode?> MessagesAsync(HttpContext context, Chat chat, bool guild, string[] tail, string? sourceGuild,
        CancellationToken token)
    {
        var method = context.Request.Method;
        if (tail is [var id] && method is "GET" or "DELETE")
        {
            var message = await ScopedMessageAsync(id, chat, token).ConfigureAwait(false);
            if (method == "GET") return await WireMessageAsync(message, guild, sourceGuild, token).ConfigureAwait(false);
            if (context.Request.Query.TryGetValue("hidetip", out var hide) && hide != "false")
                throw hide == "true" ? Unsupported() : new JsonException("Invalid hidetip.");
            await Platform.RecallMessageAsync(id, SelfId, token).ConfigureAwait(false);
            return null;
        }
        if (tail.Length != 0 || method != "POST") throw Missing();
        var body = await ReadJsonAsync(context, token).ConfigureAwait(false);
        if (guild) OnlyFields(body, "content", "markdown", "msg_id", "message_reference");
        else OnlyFields(body, "content", "markdown", "msg_type", "msg_seq", "msg_id", "message_reference", "timestamp");
        var type = IntegerField(body, "msg_type", guild && body.ContainsKey("markdown") ? 2 : 0);
        if (type is not (0 or 2)) throw Unsupported();
        var sequence = IntegerField(body, "msg_seq", 1);
        var passive = body.ContainsKey("msg_id")
            ? await ScopedMessageAsync(RequiredString(body, "msg_id"), chat, allowC2c: !guild && !Settings.QqGuildEvents, token).ConfigureAwait(false) : null;
        chat = passive?.Chat ?? chat;
        var segments = await ParseContentAsync(body, chat, guild, type, token).ConfigureAwait(false);
        if (sequence < 1 || (body.ContainsKey("msg_seq") && passive is null)) throw new JsonException("Invalid reply sequence.");
        var limitReply = !guild || chat.Scene == ChatScene.Group;
        if (passive is not null)
        {
            var expires = passive.Time.AddMinutes(!guild && chat.Scene.IsPrivate() ? 60 : 5);
            if (passive.SenderId == SelfId || expires <= DateTimeOffset.UtcNow) throw new JsonException("Invalid reply target.");
            if (limitReply) ReserveReply(passive.Id, sequence, expires);
        }
        Message stored;
        try
        {
            stored = await Platform.SendMessageAsync(chat.Scene, chat.PeerId, SelfId, SelfId, segments, token).ConfigureAwait(false);
        }
        catch
        {
            if (limitReply && passive is not null)
            {
                lock (_replyLock)
                {
                    if (_replies.TryGetValue(passive.Id, out var window))
                    {
                        window.Sequences.Remove(sequence);
                        if (window.Sequences.Count == 0) _replies.Remove(passive.Id);
                    }
                }
            }
            throw;
        }
        return guild ? await WireMessageAsync(stored, true, sourceGuild, token).ConfigureAwait(false)
            : new JsonObject
            {
                ["id"] = stored.Id,
                ["timestamp"] = Timestamp(stored.Time),
                ["ext_info"] = new JsonObject { ["ref_idx"] = "REFIDX" + stored.Id },
            };
    }

    private Task<Message> ScopedMessageAsync(string id, Chat chat, CancellationToken token) =>
        ScopedMessageAsync(id, chat, allowC2c: false, token);

    private async Task<Message> ScopedMessageAsync(string id, Chat chat, bool allowC2c, CancellationToken token)
    {
        var message = await GetMessageAsync(id, token).ConfigureAwait(false);
        if (message.Chat == chat || (allowC2c && chat.Scene == ChatScene.Friend && message.Scene == ChatScene.Temp
            && message.PeerId == chat.PeerId && message.SenderId != SelfId))
            return message;
        throw new PlatformException(PlatformError.MessageNotFound, "Message not found.");
    }

    private void ReserveReply(string id, int sequence, DateTimeOffset expires)
    {
        lock (_replyLock)
        {
            if (!_replies.TryGetValue(id, out var window))
            {
                if (_replies.Count >= 4096)
                {
                    foreach (var item in _replies.Where(p => p.Value.Expires <= DateTimeOffset.UtcNow).ToArray()) _replies.Remove(item.Key);
                    if (_replies.Count >= 4096) throw new BadHttpRequestException("Too many active reply windows.", 429);
                }
                _replies[id] = window = new ReplyWindow(expires, []);
            }
            if (window.Sequences.Contains(sequence)) throw new JsonException("Duplicate reply sequence.");
            if (window.Sequences.Count >= 5) throw new BadHttpRequestException("Reply limit reached.", 429);
            window.Sequences.Add(sequence);
        }
    }

    private async Task<List<MessageSegment>> ParseContentAsync(JsonObject body, Chat chat, bool guild, int type, CancellationToken token)
    {
        var segments = new List<MessageSegment>();
        if (body.ContainsKey("message_reference"))
        {
            var reference = body["message_reference"] as JsonObject ?? throw new JsonException("Invalid message reference.");
            OnlyFields(reference, "message_id", "ignore_get_message_error");
            var id = RequiredString(reference, "message_id");
            if (!guild && id.StartsWith("REFIDX", StringComparison.Ordinal)) id = id[6..];
            var ignoreMissing = BoolField(reference, "ignore_get_message_error");
            try
            {
                var target = await ScopedMessageAsync(id, chat, token).ConfigureAwait(false);
                segments.Add(new ReplySegment(target.Id));
            }
            catch (PlatformException e) when (ignoreMissing && e.Error == PlatformError.MessageNotFound) { }
        }
        if (body.ContainsKey("content"))
        {
            var text = StringField(body, "content") ?? throw new JsonException("Invalid content.");
            ParseText(text, guild, segments);
        }
        if (type == 2)
        {
            var markdown = body["markdown"] as JsonObject ?? throw new JsonException("Expected markdown.");
            OnlyFields(markdown, "content");
            segments.Add(new TextSegment(RequiredString(markdown, "content")));
        }
        else if (body.ContainsKey("markdown")) throw new JsonException("Unexpected markdown.");
        if (!segments.Any(s => s is not ReplySegment)) throw new JsonException("Empty message.");
        foreach (var id in segments.Mentions().Distinct(StringComparer.Ordinal))
        {
            if (chat.Scene == ChatScene.Group)
            {
                if (id is not null) await MemberAsync(chat.PeerId, id, token).ConfigureAwait(false);
            }
            else if (id != SelfId && id != chat.PeerId) throw new JsonException("Invalid private mention.");
        }
        return segments;
    }

    [GeneratedRegex("""<@!?(?<user>[\w-]+)>|<qqbot-at-user id="(?<user>[\w-]+)"\s*/>|<qqbot-at-everyone\s*/>|@everyone|<emoji:(?<face>\d+)>""", RegexOptions.CultureInvariant)]
    private static partial Regex TextTokens();

    private static void ParseText(string text, bool guild, List<MessageSegment> segments)
    {
        var start = 0;
        foreach (Match match in TextTokens().Matches(text))
        {
            AppendText(text[start..match.Index]);
            var user = match.Groups["user"];
            segments.Add(match.Groups["face"] is { Success: true } face ? new FaceSegment(face.Value)
                : new MentionSegment(user.Success && user.Value != "all" ? user.Value : null));
            start = match.Index + match.Length;
        }
        AppendText(text[start..]);

        void AppendText(string value)
        {
            if (value.Length != 0) segments.Add(new TextSegment(guild ? value.Replace("&lt;", "<", StringComparison.Ordinal)
                .Replace("&gt;", ">", StringComparison.Ordinal).Replace("&amp;", "&", StringComparison.Ordinal) : value));
        }
    }

    private async Task<JsonObject> WireMessageAsync(Message message, bool guild, string? sourceGuild, CancellationToken token)
    {
        if (message.Anonymous is not null || message.SelfId != SelfId) throw Missing();
        var author = await UserAsync(message.SenderId, token).ConfigureAwait(false);
        var account = Account(author);
        var member = message.Scene == ChatScene.Group
            ? await Platform.Store.GetMemberAsync(message.PeerId, message.SenderId, token).ConfigureAwait(false) : null;
        var mentions = message.Content.Mentions().Distinct(StringComparer.Ordinal).ToArray();
        var result = new JsonObject
        {
            ["id"] = message.Id,
            ["timestamp"] = Timestamp(message.Time),
            ["content"] = WireText(message, guild),
            ["author"] = account,
            ["attachments"] = new JsonArray(),
            ["mentions"] = await WireMentionsAsync(message.Chat, mentions, guild, token).ConfigureAwait(false),
        };
        var replyId = message.Content.ReplyTarget();
        var quoted = replyId is null ? null : await Platform.Store.GetMessageAsync(replyId, token).ConfigureAwait(false);
        if (quoted?.Chat != message.Chat || quoted.IsRecalled || quoted.Anonymous is not null) quoted = null;
        if (guild)
        {
            var address = message.Scene.IsPrivate() ? DirectAddress(message.Chat, sourceGuild) : message.PeerId;
            result["guild_id"] = address;
            result["channel_id"] = address;
            if (sourceGuild is not null) result["src_guild_id"] = sourceGuild;
            if (member is not null) result["member"] = Member(member, author, true);
            result["seq_in_channel"] = message.Seq.ToString(CultureInfo.InvariantCulture);
            result["mention_everyone"] = mentions.Contains(null);
            if (quoted is not null) result["message_reference"] = new JsonObject { ["message_id"] = quoted.Id };
        }
        else
        {
            AddOpenId(account, message, member);
            if (message.Scene == ChatScene.Group)
            {
                result["group_id"] = message.PeerId;
                result["group_openid"] = message.PeerId;
            }
            result["msg_idx"] = "REFIDX" + message.Id;
            var indices = new JsonArray("msg_idx=REFIDX" + message.Id);
            if (quoted is not null)
            {
                var quotedAuthor = Account(await UserAsync(quoted.SenderId, token).ConfigureAwait(false));
                var quotedMember = quoted.Scene == ChatScene.Group
                    ? await Platform.Store.GetMemberAsync(quoted.PeerId, quoted.SenderId, token).ConfigureAwait(false) : null;
                AddOpenId(quotedAuthor, quoted, quotedMember);
                indices.Add("ref_msg_idx=REFIDX" + quoted.Id);
                result["message_type"] = 103;
                result["msg_elements"] = new JsonArray(new JsonObject
                {
                    ["msg_idx"] = "REFIDX" + quoted.Id,
                    ["content"] = WireText(quoted, false),
                    ["author"] = quotedAuthor,
                    ["attachments"] = new JsonArray(),
                });
            }
            result["message_scene"] = new JsonObject { ["source"] = "default", ["ext"] = indices };
        }
        return result;
    }

    private static void AddOpenId(JsonObject account, Message message, GroupMember? member)
    {
        if (message.Scene.IsPrivate()) account["user_openid"] = message.SenderId;
        else
        {
            account["member_openid"] = message.SenderId;
            account["member_role"] = (member?.Role ?? GroupRole.Member).ToString().ToLowerInvariant();
        }
    }

    private static string WireText(Message message, bool guild) => string.Concat(message.Content.Select(segment => segment switch
    {
        TextSegment text => text.Text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal),
        MentionSegment { UserId: { } id } => $"<@{id}>",
        MentionSegment => guild ? "@everyone" : "<@all>",
        FaceSegment face => $"<emoji:{face.Id}>",
        _ => segment.TextPreview,
    }));

    private async Task<JsonArray> WireMentionsAsync(Chat chat, string?[] mentions, bool guild, CancellationToken token)
    {
        var result = new JsonArray();
        foreach (var mention in mentions)
        {
            if (mention is null)
            {
                if (!guild) result.Add(new JsonObject { ["scope"] = "all", ["is_you"] = true, ["username"] = "everyone" });
                continue;
            }
            if (chat.Scene == ChatScene.Group
                ? await Platform.Store.GetMemberAsync(chat.PeerId, mention, token).ConfigureAwait(false) is null
                : mention != SelfId && mention != chat.PeerId) continue;
            if (await Platform.Store.GetUserAsync(mention, token).ConfigureAwait(false) is not { } user) continue;
            var info = Account(user);
            if (!guild)
            {
                info["scope"] = "single";
                info["is_you"] = mention == SelfId;
                info["member_openid"] = mention;
            }
            result.Add(info);
        }
        return result;
    }
}
