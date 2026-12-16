using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Asuka.Core;
using Microsoft.AspNetCore.Http;

namespace Asuka.Protocols;

public sealed partial class QqOfficialBotProtocol
{
    private async Task<JsonArray> GuildListAsync(IQueryCollection query, CancellationToken token)
    {
        var before = query["before"].ToString();
        var after = query["after"].ToString();
        if (query.ContainsKey("before") && query.ContainsKey("after")) throw new JsonException("Conflicting guild cursors.");
        var limit = QueryNumber(query, "limit", 100, 1, 100);
        var groups = await Platform.Store.GetGroupsContainingAsync(SelfId, token).ConfigureAwait(false);
        var ordered = groups.OrderBy(g => g.Id, StringComparer.Ordinal);
        var page = query.ContainsKey("before") ? ordered.Where(g => string.CompareOrdinal(g.Id, before) < 0).TakeLast(limit)
            : ordered.Where(g => string.CompareOrdinal(g.Id, after) > 0).Take(limit);
        var result = new JsonArray();
        foreach (var group in page) result.Add(await GuildAsync(group, token).ConfigureAwait(false));
        return result;
    }

    private async Task<JsonObject> GuildAsync(Group group, CancellationToken token)
    {
        var members = await Platform.Store.GetMembersAsync(group.Id, token).ConfigureAwait(false);
        var me = members.FirstOrDefault(m => m.UserId == SelfId) ?? throw new BadHttpRequestException("Missing membership.", 403);
        var owner = members.FirstOrDefault(m => m.Role == GroupRole.Owner)?.UserId;
        return new JsonObject
        {
            ["id"] = group.Id,
            ["name"] = group.Name,
            ["icon"] = "",
            ["description"] = group.Intro,
            ["owner_id"] = owner ?? "",
            ["owner"] = me.Role == GroupRole.Owner,
            ["member_count"] = members.Count,
            ["max_members"] = group.MaxMemberCount,
            ["joined_at"] = Timestamp(me.JoinedAt),
        };
    }

    private static JsonObject Channel(Group group) => new()
    {
        ["id"] = group.Id,
        ["guild_id"] = group.Id,
        ["name"] = group.Name,
        ["type"] = 0,
        ["sub_type"] = 0,
        ["position"] = 0,
        ["parent_id"] = "0",
        ["private_type"] = 0,
        ["speak_permission"] = group.WholeMuted ? 2 : 1,
    };

    private JsonObject Member(GroupMember member, User user, bool guild)
    {
        var account = Account(user);
        return guild
            ? new JsonObject
            {
                ["user"] = account,
                ["nick"] = member.Card.Length > 0 ? member.Card : user.DisplayName,
                ["roles"] = new JsonArray(RoleId(member.Role)),
                ["joined_at"] = Timestamp(member.JoinedAt),
            }
            : new JsonObject
            {
                ["member_openid"] = user.Id,
                ["member_role"] = member.Role.ToString().ToLowerInvariant(),
                ["username"] = user.DisplayName,
                ["bot"] = account["bot"]!.GetValue<bool>(),
                ["joined_at"] = Timestamp(member.JoinedAt),
            };
    }

    private static string RoleId(GroupRole role) => role switch { GroupRole.Owner => "4", GroupRole.Admin => "2", _ => "1" };

    private static GroupRole ParseRole(string role) => role switch
    {
        "1" => GroupRole.Member,
        "2" => GroupRole.Admin,
        "4" => GroupRole.Owner,
        _ => throw Missing(),
    };

    private async Task<JsonNode?> GroupRouteAsync(HttpContext context, string[] path, Group group, CancellationToken token)
    {
        var method = context.Request.Method;
        switch (path)
        {
            case ["guilds", _] when method == "GET":
                return await GuildAsync(group, token).ConfigureAwait(false);
            case ["guilds", _, "channels"] when method == "GET":
                return new JsonArray(Channel(group));
            case ["channels", _] when method == "GET":
                return Channel(group);
            case ["channels", _] when method == "PATCH":
                var rename = await ReadJsonAsync(context, token).ConfigureAwait(false);
                OnlyFields(rename, "name");
                await Platform.SetGroupNameAsync(group.Id, SelfId, RequiredString(rename, "name"), token).ConfigureAwait(false);
                return Channel(await ScopedGroupAsync(group.Id, token).ConfigureAwait(false));
            case ["v2", "groups", _, "info"] when method == "GET":
                return new JsonObject
                {
                    ["group_openid"] = group.Id,
                    ["group_name"] = group.Name,
                    ["group_finger_memo"] = group.Intro,
                    ["group_class_text"] = "",
                    ["group_tags"] = new JsonArray(),
                    ["group_member_num"] = await Platform.Store.GetMemberCountAsync(group.Id, token).ConfigureAwait(false),
                };
            case ["guilds", _, "members", _] when method == "GET":
            case ["v2", "groups", _, "members", _] when method == "GET":
                return Member(await MemberAsync(group.Id, path[^1], token).ConfigureAwait(false),
                    await UserAsync(path[^1], token).ConfigureAwait(false), guild: path[0] == "guilds");
            case ["guilds", _, "members"] when method == "GET":
            case ["guilds", _, "roles", _, "members"] when method == "GET":
            case ["v2", "groups", _, "members"] when method is "GET" or "POST":
                return await RosterPageAsync(context, path, group.Id, token).ConfigureAwait(false);
            case ["channels", _, "roles" or "members", var subject, "permissions"] when method == "GET":
                var member = path[2] == "members" ? await MemberAsync(group.Id, subject, token).ConfigureAwait(false) : null;
                var role = member?.Role ?? ParseRole(subject);
                var manages = role > GroupRole.Member;
                var speaks = member?.IsMuted != true && (!group.WholeMuted || manages);
                return new JsonObject
                {
                    ["channel_id"] = group.Id,
                    [member is null ? "role_id" : "user_id"] = subject,
                    ["permissions"] = (1 | (manages ? 2 : 0) | (speaks ? 4 : 0)).ToString(CultureInfo.InvariantCulture),
                };
            case ["guilds", _, "members", var userId, "roles", "2"] when method is "PUT" or "DELETE":
                OnlyFields(await OptionalBodyAsync(context, token).ConfigureAwait(false));
                await Platform.SetAdminAsync(group.Id, userId, SelfId, method == "PUT", token).ConfigureAwait(false);
                break;
            case ["guilds", _, "members", var removed] when method == "DELETE":
                var options = await OptionalBodyAsync(context, token).ConfigureAwait(false);
                OnlyFields(options, "delete_history_msg_days", "add_blacklist");
                if (IntegerField(options, "delete_history_msg_days", 0) != 0) throw Unsupported();
                await Platform.RemoveGroupMembersAsync(group.Id, SelfId, [removed], BoolField(options, "add_blacklist"), token)
                    .ConfigureAwait(false);
                break;
            case ["guilds", _, "members", var muted, "mute"] when method == "PATCH":
                var mute = await ReadJsonAsync(context, token).ConfigureAwait(false);
                OnlyFields(mute, "mute_seconds", "mute_end_timestamp");
                await Platform.SetMemberMutesAsync(group.Id, SelfId, [new MemberMuteUpdate(muted, MuteExpiry(mute))], token).ConfigureAwait(false);
                break;
            case ["guilds", _, "mute"] when method == "PATCH":
                var batch = await ReadJsonAsync(context, token).ConfigureAwait(false);
                OnlyFields(batch, "mute_seconds", "mute_end_timestamp", "user_ids");
                var expiry = MuteExpiry(batch);
                if (batch.ContainsKey("user_ids"))
                {
                    var targets = batch["user_ids"] as JsonArray ?? throw new JsonException("Invalid user_ids.");
                    var updates = targets.Select(node => node is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<string>(out var id)
                        && id.Length > 0 ? new MemberMuteUpdate(id, expiry) : throw new JsonException("Invalid user_id.")).ToArray();
                    await Platform.SetMemberMutesAsync(group.Id, SelfId, updates, token).ConfigureAwait(false);
                    return new JsonArray(updates.Select(update => JsonExtensions.NumericId(update.UserId)).ToArray());
                }
                await Platform.SetWholeMuteUntilAsync(group.Id, SelfId, expiry, token).ConfigureAwait(false);
                break;
            case ["v2", "groups", _, ..]:
                return await ModerationAsync(context, path, group, token).ConfigureAwait(false);
            default:
                throw Missing();
        }
        context.Response.StatusCode = 204;
        return null;
    }

    private async Task<JsonNode> RosterPageAsync(HttpContext context, string[] path, string groupId, CancellationToken token)
    {
        var ordered = (await Platform.Store.GetMemberRosterAsync(groupId, token).ConfigureAwait(false))
            .OrderBy(m => m.User.Id, StringComparer.Ordinal);
        var query = context.Request.Query;
        var guild = path[0] == "guilds";
        if (path is ["guilds", _, "roles", var id, "members"])
        {
            var role = ParseRole(id);
            var start = QueryNumber(query, "start_index", 0, 0, int.MaxValue);
            var size = QueryNumber(query, "limit", 1, 1, 400);
            var page = ordered.Where(m => role == GroupRole.Member || m.Member.Role == role).Skip(start).Take(size + 1).ToArray();
            return new JsonObject
            {
                ["data"] = new JsonArray(page.Take(size).Select(m => Member(m.Member, m.User, true)).ToArray()),
                ["next"] = page.Length > size ? (start + size).ToString(CultureInfo.InvariantCulture) : "0",
            };
        }
        if (context.Request.Method == "POST")
        {
            var body = await ReadJsonAsync(context, token).ConfigureAwait(false);
            OnlyFields(body, "start_index", "limit");
            var start = IntegerField(body, "start_index", 0);
            var size = IntegerField(body, "limit", 100);
            if (size is < 1 or > 400) throw new JsonException("Invalid limit.");
            var page = ordered.Skip(start).Take(size + 1).ToArray();
            var result = new JsonObject
            {
                ["members"] = new JsonArray(page.Take(size).Select(m => new JsonObject
                {
                    ["member_openid"] = m.User.Id,
                    ["join_timestamp"] = Timestamp(m.Member.JoinedAt),
                }).ToArray())
            };
            if (page.Length > size) result["next_index"] = start + size;
            return result;
        }
        var limit = guild ? QueryNumber(query, "limit", 1, 1, 400) : 100;
        var cursor = query[guild ? "after" : "cursor"].ToString();
        var entries = ordered.Where(m => string.CompareOrdinal(m.User.Id, cursor) > 0).Take(limit + 1).ToArray();
        var members = new JsonArray(entries.Take(limit).Select(m => Member(m.Member, m.User, guild)).ToArray());
        if (guild) return members;
        var response = new JsonObject { ["members"] = members };
        if (entries.Length > limit) response["next_cursor"] = entries[limit - 1].User.Id;
        return response;
    }

    private static int QueryNumber(IQueryCollection query, string key, int fallback, int min, int max) =>
        !query.TryGetValue(key, out var field) ? fallback :
        int.TryParse(field, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n >= min && n <= max
            ? n : throw new JsonException($"Invalid {key}.");

    private static bool BoolField(JsonObject body, string key) => body.ContainsKey(key)
        ? body[key] is System.Text.Json.Nodes.JsonValue field && field.TryGetValue<bool>(out var b)
            ? b : throw new JsonException($"Invalid {key}.")
        : false;

    private static DateTimeOffset? MuteExpiry(JsonObject body)
    {
        var now = DateTimeOffset.UtcNow;
        var hasEnd = body.ContainsKey("mute_end_timestamp") && StringField(body, "mute_end_timestamp") != "None";
        var value = body.GetFlexibleInt64(hasEnd ? "mute_end_timestamp" : "mute_seconds");
        if (value is null or < 0 || value > DateTimeOffset.MaxValue.ToUnixTimeSeconds() - (hasEnd ? 0 : now.ToUnixTimeSeconds()))
            throw new JsonException("Invalid mute duration.");
        var end = hasEnd ? DateTimeOffset.FromUnixTimeSeconds(value.Value) : now.AddSeconds(value.Value);
        return end > now ? end : null;
    }

    private static Task<JsonObject> OptionalBodyAsync(HttpContext context, CancellationToken token) =>
        context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>()?.CanHaveBody == false
            ? Task.FromResult(new JsonObject()) : ReadJsonAsync(context, token);
}
