using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Asuka.Core;
using Microsoft.AspNetCore.Http;
using JsonValue = System.Text.Json.Nodes.JsonValue;

namespace Asuka.Protocols;

public sealed partial class QqOfficialBotProtocol
{
    private async Task<JsonNode?> ModerationAsync(HttpContext context, string[] path, Group group, CancellationToken token)
    {
        var method = context.Request.Method;
        switch (path)
        {
            case ["v2", "groups", _, "join_request_list"] when method == "GET":
                return await JoinRequestListAsync(group.Id, context.Request.Query, token).ConfigureAwait(false);
            case ["v2", "groups", _, "approval_join_request", var applicant] when method == "POST":
                var decision = await ReadJsonAsync(context, token).ConfigureAwait(false);
                OnlyFields(decision, "op", "join_request_id", "reject_reason", "add_to_member_blacklist");
                var approve = RequiredString(decision, "op") switch
                {
                    "approve" => true,
                    "decline" => false,
                    _ => throw new JsonException("Invalid approval operation."),
                };
                var blacklist = BoolField(decision, "add_to_member_blacklist");
                if (approve && blacklist) throw new JsonException("Cannot blacklist an approved applicant.");
                var id = decision.ContainsKey("join_request_id") ? RequiredString(decision, "join_request_id") : null;
                var reason = decision.ContainsKey("reject_reason")
                    ? StringField(decision, "reject_reason") ?? throw new JsonException("Invalid reject_reason.") : "";
                await Platform.ResolveGroupJoinAsync(group.Id, SelfId, applicant, id, approve, reason, blacklist, token)
                    .ConfigureAwait(false);
                break;
            case ["v2", "groups", _, "batch_remove_members"] when method == "POST":
                var removal = await ReadJsonAsync(context, token).ConfigureAwait(false);
                OnlyFields(removal, "member_openids", "add_to_member_blacklist");
                await Platform.RemoveGroupMembersAsync(group.Id, SelfId, MemberOpenIds(removal),
                    BoolField(removal, "add_to_member_blacklist"), token).ConfigureAwait(false);
                return new JsonObject { ["add_to_member_blacklist_fail_openids"] = new JsonArray() };
            case ["v2", "groups", _, "member_blacklist"] when method == "GET":
                return await BlacklistPageAsync(group.Id, context.Request.Query, token).ConfigureAwait(false);
            case ["v2", "groups", _, "member_blacklist"] when method == "POST":
                var edit = await ReadJsonAsync(context, token).ConfigureAwait(false);
                OnlyFields(edit, "member_openids", "op");
                var add = RequiredString(edit, "op") switch
                {
                    "add" => true,
                    "del" => false,
                    _ => throw new JsonException("Invalid blacklist operation."),
                };
                await Platform.SetGroupBlacklistAsync(group.Id, SelfId, MemberOpenIds(edit), add, token).ConfigureAwait(false);
                return new JsonObject { ["fail_openids"] = new JsonArray() };
            case ["v2", "groups", _, "restrict_chat_setting"] when method == "GET":
                var roster = await Platform.Store.GetMemberRosterAsync(group.Id, token).ConfigureAwait(false);
                if (!roster.Any(row => row.Member.UserId == SelfId && row.Member.Role > GroupRole.Member))
                    throw new PlatformException(PlatformError.NotPermitted, "Group moderator privileges are required");
                var muted = roster.Where(r => r.Member.IsMuted).OrderBy(r => r.User.Id, StringComparer.Ordinal);
                return new JsonObject
                {
                    ["global_rule"] = new JsonObject
                    {
                        ["mode"] = group.WholeMuted ? "always" : "none",
                        ["schedule_rules"] = new JsonArray(),
                        ["recurring_rules"] = new JsonArray(),
                    },
                    ["members"] = new JsonArray(muted.Select(r => new JsonObject
                    {
                        ["member_openid"] = r.User.Id,
                        ["username"] = r.User.DisplayName,
                        ["mute_expire_at"] = Timestamp(r.Member.MutedUntil!.Value),
                    }).ToArray()),
                };
            case ["v2", "groups", _, "restrict_chat_setting"] when method == "POST":
                var settings = await ReadJsonAsync(context, token).ConfigureAwait(false);
                OnlyFields(settings, "members");
                if (settings["members"] is not JsonArray { Count: > 0 } members) throw new JsonException("Expected members.");
                await Platform.SetMemberMutesAsync(group.Id, SelfId, members.Select(ParseMemberMute).ToArray(), token)
                    .ConfigureAwait(false);
                break;
            default:
                throw Missing();
        }
        context.Response.StatusCode = StatusCodes.Status204NoContent;
        return null;
    }

    private async Task<JsonObject> JoinRequestListAsync(string groupId, IQueryCollection query, CancellationToken token)
    {
        var limit = QueryNumber(query, "limit", 100, 1, 100);
        var page = await Platform.Store.GetGroupJoinRequestsAsync(groupId, SelfId, query["cursor"].ToString(), limit + 1, token)
            .ConfigureAwait(false);
        var list = new JsonArray();
        var bots = Platform.Bots;
        foreach (var request in page.Take(limit))
        {
            var user = await UserAsync(request.RequesterId, token).ConfigureAwait(false);
            list.Add(new JsonObject
            {
                ["join_request_id"] = request.Id,
                ["member_openid"] = user.Id,
                ["username"] = user.DisplayName,
                ["apply_at"] = Timestamp(request.Time),
                ["apply_source"] = "self_apply",
                ["bot"] = bots.Contains(user.Id),
            });
        }
        return new JsonObject { ["list"] = list, ["next_cursor"] = page.Count > limit ? page[limit - 1].Id : "" };
    }

    private async Task<JsonObject> BlacklistPageAsync(string groupId, IQueryCollection query, CancellationToken token)
    {
        var limit = QueryNumber(query, "limit", 100, 1, 100);
        var cursor = query[query.ContainsKey("cursor") ? "cursor" : "after"].ToString();
        var page = await Platform.Store.GetGroupBlacklistAsync(groupId, SelfId, cursor, limit + 1, token).ConfigureAwait(false);
        var bots = Platform.Bots;
        var users = new JsonArray(page.Take(limit).Select(row => new JsonObject
        {
            ["member_openid"] = row.User.Id,
            ["username"] = row.User.DisplayName,
            ["banned_at"] = Timestamp(row.BannedAt),
            ["bot"] = bots.Contains(row.User.Id),
        }).ToArray());
        var result = new JsonObject { ["users"] = users };
        if (page.Count > limit) result["next_cursor"] = page[limit - 1].User.Id;
        return result;
    }

    private static string[] MemberOpenIds(JsonObject body)
    {
        if (body["member_openids"] is not JsonArray { Count: > 0 } ids) throw new JsonException("Expected member_openids.");
        return ids.Select(ModerationId).ToArray();
    }

    private static string ModerationId(JsonNode? node) =>
        node is JsonValue value && value.TryGetValue<string>(out var id) && id.Length > 0 && Encoding.UTF8.GetByteCount(id) <= 256
            ? id : throw new JsonException("Invalid member_openid.");

    private static MemberMuteUpdate ParseMemberMute(JsonNode? node)
    {
        if (node is not JsonObject entry) throw new JsonException("Expected a member mute object.");
        OnlyFields(entry, "member_openid", "op", "mute_expire_at");
        var id = ModerationId(entry["member_openid"]);
        DateTimeOffset? expiry = RequiredString(entry, "op") switch
        {
            "del" => null,
            "add" or "update" => ParseMuteExpiry(entry["mute_expire_at"]),
            _ => throw new JsonException("Invalid member mute operation."),
        };
        return new MemberMuteUpdate(id, expiry);
    }

    private static DateTimeOffset ParseMuteExpiry(JsonNode? node)
    {
        if (node is not JsonValue value) throw new JsonException("Expected mute_expire_at.");
        decimal seconds;
        if (value.TryGetValue<string>(out var text))
        {
            if (!decimal.TryParse(text, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out seconds))
            {
                if (text.Length >= 20 && text[10] == 'T' && (text.EndsWith('Z') || text.AsSpan(19).IndexOfAny('+', '-') >= 0)
                    && value.TryGetValue<DateTimeOffset>(out var date)) return date;
                throw new JsonException("Invalid mute_expire_at.");
            }
        }
        else if (!value.TryGetValue<decimal>(out seconds)) throw new JsonException("Invalid mute_expire_at.");
        if (seconds < 0 || seconds >= 253402300800m) throw new JsonException("Invalid mute_expire_at.");
        return DateTimeOffset.UnixEpoch.AddTicks((long)(seconds * TimeSpan.TicksPerSecond));
    }
}
