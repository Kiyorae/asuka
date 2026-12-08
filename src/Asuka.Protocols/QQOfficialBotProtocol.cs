using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Asuka.Core;
using Microsoft.AspNetCore.Http;

namespace Asuka.Protocols;

public sealed partial class QqOfficialBotProtocol(string selfId, PlatformService platform, ConnectionSettings settings)
    : BotApiProtocol(ProtocolKind.QqOfficial, selfId, platform, settings)
{
    protected override bool Authorized(string? authorization) => HasIssuedToken(authorization, "QQBot");

    internal override async Task HandleHttpAsync(HttpContext context, CancellationToken token)
    {
        var request = context.Request;
        var path = (request.Path.Value ?? "").Trim('/').Split('/');
        JsonNode? result;
        if (path is ["app", "getAppAccessToken"])
        {
            if (!HttpMethods.IsPost(request.Method)) throw Missing();
            var body = await ReadJsonAsync(context, token).ConfigureAwait(false);
            if (!SecretEquals(StringField(body, "appId"), ApplicationId)
                || !SecretEquals(StringField(body, "clientSecret"), Settings.AccessToken))
                throw new BadHttpRequestException("Invalid credentials.", 401);
            result = new JsonObject
            {
                ["access_token"] = IssueToken(),
                ["expires_in"] = TokenExpiresIn.ToString(CultureInfo.InvariantCulture),
            };
        }
        else
        {
            if (!Authorized(request.Headers.Authorization.ToString())
                || (request.Headers.TryGetValue("X-Union-Appid", out var appIds)
                    && (appIds.Count != 1 || appIds[0] != ApplicationId)))
                throw new BadHttpRequestException("Invalid credentials.", 401);
            result = await RouteAsync(context, path, token).ConfigureAwait(false);
        }

        if (result is not null)
            await WriteJsonAsync(context, result, 200, token).ConfigureAwait(false);
    }

    private async Task<JsonNode?> RouteAsync(HttpContext context, string[] path, CancellationToken token)
    {
        var method = context.Request.Method;
        switch (path)
        {
            case ["gateway"] when method == "GET":
                return new JsonObject { ["url"] = GatewayUrl };
            case ["gateway", "bot"] when method == "GET":
                return new JsonObject
                {
                    ["url"] = GatewayUrl,
                    ["shards"] = 1,
                    ["session_start_limit"] = new JsonObject
                    {
                        ["total"] = 1000,
                        ["remaining"] = 1000,
                        ["reset_after"] = 86_400_000,
                        ["max_concurrency"] = 1,
                    },
                };
            case ["users", "@me"] when method == "GET":
                return Account(await UserAsync(SelfId, token).ConfigureAwait(false));
            case ["users", "@me", "guilds"] when method == "GET":
                return await GuildListAsync(context.Request.Query, token).ConfigureAwait(false);
            case ["users", "@me", "dms"] when method == "POST":
                return await CreateDirectAsync(context, token).ConfigureAwait(false);
            case ["dms", _, "messages", ..]:
            case ["channels", var channel, "messages", ..] when channel.StartsWith("dm.", StringComparison.Ordinal):
                if (path[0] == "channels" && method != "GET") throw Missing();
                var direct = await OpenDirectAsync(path[1], token).ConfigureAwait(false);
                return await MessagesAsync(context, direct.Chat, true, path[3..], direct.SourceGuild, token).ConfigureAwait(false);
            case ["channels", _, "messages", ..]:
            case ["v2", "groups" or "users", _, "messages", ..]:
                var guild = path[0] == "channels";
                var group = guild || path[1] == "groups";
                var peer = guild ? path[1] : path[2];
                var chat = group
                    ? new Chat(ChatScene.Group, (await ScopedGroupAsync(peer, token).ConfigureAwait(false)).Id, SelfId)
                    : await GetChatAsync(peer, false, token).ConfigureAwait(false);
                return await MessagesAsync(context, chat, guild, path[(guild ? 3 : 4)..], null, token).ConfigureAwait(false);
            case ["channels" or "guilds", _, ..]:
            case ["v2", "groups", _, ..]:
                var groupId = path[0] == "v2" ? path[2] : path[1];
                var entity = await ScopedGroupAsync(groupId, token).ConfigureAwait(false);
                return await GroupRouteAsync(context, path, entity, token).ConfigureAwait(false);
            default:
                throw Missing();
        }
    }

    private async Task<Group> ScopedGroupAsync(string id, CancellationToken token)
    {
        var group = await Platform.Store.GetGroupAsync(id, token).ConfigureAwait(false) ?? throw Missing();
        await GetChatAsync(id, true, token).ConfigureAwait(false);
        return group;
    }

    private async Task<GroupMember> MemberAsync(string groupId, string userId, CancellationToken token) =>
        await Platform.Store.GetMemberAsync(groupId, userId, token).ConfigureAwait(false) ?? throw Missing();

    private async Task<User> UserAsync(string id, CancellationToken token) =>
        await Platform.Store.GetUserAsync(id, token).ConfigureAwait(false) ?? throw Missing();

    private JsonObject Account(User user) => new()
    {
        ["id"] = user.Id,
        ["username"] = user.DisplayName,
        ["bot"] = user.Id == SelfId || Platform.Bots.Contains(user.Id),
    };

    private static string? StringField(JsonObject body, string key) =>
        body[key] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static string RequiredString(JsonObject body, string key) =>
        StringField(body, key) is { Length: > 0 } text ? text : throw new JsonException($"Expected {key}.");

    private static void OnlyFields(JsonObject body, params ReadOnlySpan<string> fields)
    {
        foreach (var field in body)
            if (!fields.Contains(field.Key)) throw Unsupported();
    }

    private static int IntegerField(JsonObject body, string key, int fallback) =>
        !body.ContainsKey(key) ? fallback : body.GetFlexibleInt64(key) is long n && n is >= 0 and <= int.MaxValue
            ? (int)n : throw new JsonException($"Invalid {key}.");

    private static BadHttpRequestException Missing() => new("Resource not found.", 404);
    private static BadHttpRequestException Unsupported() => new("Unsupported QQ operation.", 501);
    private static string Timestamp(DateTimeOffset value) => value.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);
}
