using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Asuka.Core;
using Microsoft.AspNetCore.Http;

namespace Asuka.Protocols;

public sealed partial class DiscordBotProtocol : BotApiProtocol
{
    public DiscordBotProtocol(string selfId, PlatformService platform, ConnectionSettings settings)
        : base(ProtocolKind.Discord, selfId, platform, settings)
    {
    }

    protected override bool Authorized(string? authorization) =>
        Settings.AccessToken.Length > 0 && SecretEquals(authorization, $"Bot {Settings.AccessToken}");

    internal override async Task HandleHttpAsync(HttpContext context, CancellationToken token)
    {
        var request = context.Request;
        if (!request.Path.StartsWithSegments("/api/v10", StringComparison.Ordinal, out var remainder))
            throw UnknownRoute();

        var path = (remainder.Value ?? "").Trim('/').Split('/');
        JsonNode? result;
        if (path is ["gateway"] && HttpMethods.IsGet(request.Method))
        {
            result = new JsonObject { ["url"] = GatewayUrl };
        }
        else
        {
            if (!Authorized(request.Headers.Authorization))
                throw new BadHttpRequestException("Invalid bot credentials", StatusCodes.Status401Unauthorized);

            result = (request.Method, path) switch
            {
                ("GET", ["gateway", "bot"]) => new JsonObject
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
                },
                ("GET", ["oauth2", "applications", "@me"]) => await GetApplicationAsync(token).ConfigureAwait(false),
                ("GET", ["users", "@me", "guilds"]) => await ListGuildsAsync(token).ConfigureAwait(false),
                ("POST", ["users", "@me", "channels"]) => await OpenDmAsync(context, token).ConfigureAwait(false),
                ("GET", ["users", var id]) => await GetUserObjectAsync(id == "@me" ? SelfId : id, token).ConfigureAwait(false),
                ("GET", ["guilds", var id]) => await GetGuildAsync(id, token).ConfigureAwait(false),
                ("GET", ["guilds", var id, "channels"]) => new JsonArray(
                    GroupChannel(await GetAccessibleGroupAsync(id, token).ConfigureAwait(false))),
                ("GET", ["guilds", var id, "members"]) => await ListMembersAsync(id, token).ConfigureAwait(false),
                ("GET", ["guilds", var id, "members", var user]) => await GetGuildMemberAsync(id, user, token).ConfigureAwait(false),
                (_, ["channels", var id, ..]) => await ChannelRequestAsync(context, id, path, token).ConfigureAwait(false),
                _ => throw UnknownRoute(),
            };
        }

        if (result is null)
            context.Response.StatusCode = StatusCodes.Status204NoContent;
        else
            await WriteJsonAsync(context, result, StatusCodes.Status200OK, token).ConfigureAwait(false);
    }

    private async Task<JsonObject> GetApplicationAsync(CancellationToken token)
    {
        var bot = await GetUserObjectAsync(SelfId, token).ConfigureAwait(false);
        return new JsonObject
        {
            ["id"] = ApplicationId,
            ["name"] = (string?)bot["username"],
            ["icon"] = null,
            ["description"] = "",
            ["summary"] = "",
            ["bot_public"] = false,
            ["bot_require_code_grant"] = false,
            ["bot"] = bot,
            ["owner"] = bot.DeepClone(),
            ["team"] = null,
            ["flags"] = 0,
            // Local applications have no signed interaction endpoint.
            ["verify_key"] = new string('0', 64),
        };
    }

    private async Task<JsonObject> OpenDmAsync(HttpContext context, CancellationToken token)
    {
        var body = await ReadJsonAsync(context, token).ConfigureAwait(false);
        if (body.Any(field => field.Key != "recipient_id" && field.Value is not null))
            throw new BadHttpRequestException("Only one-to-one DMs are supported", StatusCodes.Status501NotImplemented);
        var recipient = RequiredString(body, "recipient_id");
        var chat = await GetChatAsync(recipient, false, token).ConfigureAwait(false);
        return await DmChannelAsync(chat.PeerId, token).ConfigureAwait(false);
    }

    private async Task<JsonNode?> ChannelRequestAsync(HttpContext context, string id, string[] path, CancellationToken token)
    {
        var group = await Platform.Store.GetGroupAsync(id, token).ConfigureAwait(false);
        var chat = await GetChatAsync(id, group is not null, token).ConfigureAwait(false);
        var method = context.Request.Method;
        if (path is [_, _] && method == "GET")
            return group is null ? await DmChannelAsync(id, token).ConfigureAwait(false) : GroupChannel(group);
        if (path is [_, _, "messages"])
        {
            return method switch
            {
                "POST" => await CreateMessageAsync(context, chat, token).ConfigureAwait(false),
                "GET" => await ListMessagesAsync(context.Request.Query, chat, token).ConfigureAwait(false),
                _ => throw UnknownRoute(),
            };
        }
        if (path is [_, _, "messages", var messageId, ..])
        {
            var message = await GetChannelMessageAsync(chat, messageId, token).ConfigureAwait(false);
            if (path.Length == 4 && method == "GET")
                return await MessageObjectAsync(message, token).ConfigureAwait(false);
            if (path.Length == 4 && method == "PATCH")
                throw new BadHttpRequestException("Message edits are unsupported", StatusCodes.Status501NotImplemented);
            if (path.Length == 4 && method == "DELETE")
            {
                await Platform.RecallMessageAsync(message.Id, SelfId, token).ConfigureAwait(false);
                return null;
            }
            if (path is [_, _, _, _, "reactions", var emoji, "@me"] && method is "PUT" or "DELETE")
            {
                if (!DiscordReaction.TryParse(emoji, out _, out _))
                    throw new BadHttpRequestException("Expected a Unicode emoji or custom name:id");
                await Platform.ReactAsync(message.Id, SelfId, emoji, method == "PUT", DiscordReaction.StorageType, token).ConfigureAwait(false);
                return null;
            }
        }
        throw UnknownRoute();
    }

    private async Task<Group> GetAccessibleGroupAsync(string id, CancellationToken token)
    {
        await GetChatAsync(id, true, token).ConfigureAwait(false);
        return await Platform.Store.GetGroupAsync(id, token).ConfigureAwait(false) ?? throw UnknownRoute();
    }

    internal async Task<JsonObject> GetGuildAsync(string guildId, CancellationToken token)
    {
        var group = await GetAccessibleGroupAsync(guildId, token).ConfigureAwait(false);
        var roster = await Platform.Store.GetMemberRosterAsync(guildId, token).ConfigureAwait(false);
        var self = roster.FirstOrDefault(item => item.Member.UserId == SelfId)
            ?? throw new PlatformException(PlatformError.NotAMember, "Missing guild membership");
        return new JsonObject
        {
            ["id"] = group.Id,
            ["name"] = group.Name,
            ["description"] = group.Intro,
            ["owner_id"] = roster.FirstOrDefault(item => item.Member.Role == GroupRole.Owner)?.User.Id,
            ["channels"] = new JsonArray(GroupChannel(group)),
            ["members"] = Members(roster),
            ["member_count"] = roster.Count,
            ["max_members"] = group.MaxMemberCount,
            ["joined_at"] = self.Member.JoinedAt,
            ["large"] = false,
            ["unavailable"] = false,
            ["icon"] = null,
            ["splash"] = null,
            ["afk_channel_id"] = null,
            ["afk_timeout"] = 300,
            ["verification_level"] = 0,
            ["default_message_notifications"] = 0,
            ["explicit_content_filter"] = 0,
            ["roles"] = new JsonArray(),
            ["emojis"] = new JsonArray(),
            ["features"] = new JsonArray(),
            ["mfa_level"] = 0,
            ["application_id"] = null,
            ["system_channel_id"] = null,
            ["system_channel_flags"] = 0,
            ["rules_channel_id"] = null,
            ["max_presences"] = null,
            ["vanity_url_code"] = null,
            ["banner"] = null,
            ["premium_tier"] = 0,
            ["premium_subscription_count"] = 0,
            ["preferred_locale"] = "en-US",
            ["public_updates_channel_id"] = null,
            ["nsfw_level"] = 0,
            ["premium_progress_bar_enabled"] = false,
            ["voice_states"] = new JsonArray(),
            ["presences"] = new JsonArray(),
            ["threads"] = new JsonArray(),
            ["stage_instances"] = new JsonArray(),
            ["guild_scheduled_events"] = new JsonArray(),
            ["soundboard_sounds"] = new JsonArray(),
        };
    }

    private async Task<JsonArray> ListGuildsAsync(CancellationToken token)
    {
        var guilds = new JsonArray();
        foreach (var group in await Platform.Store.GetGroupsContainingAsync(SelfId, token).ConfigureAwait(false))
        {
            var self = await Platform.Store.GetMemberAsync(group.Id, SelfId, token).ConfigureAwait(false);
            if (self is null) continue;
            // VIEW_CHANNEL, READ_MESSAGE_HISTORY and ADD_REACTIONS are available to every member.
            var permissions = (1 << 10) | (1 << 16) | (1 << 6);
            if (!self.IsMuted && (!group.WholeMuted || self.Role != GroupRole.Member)) permissions |= 1 << 11;
            if (self.Role >= GroupRole.Admin) permissions |= 1 << 13;
            guilds.Add(new JsonObject
            {
                ["id"] = group.Id,
                ["name"] = group.Name,
                ["icon"] = null,
                ["owner"] = self.Role == GroupRole.Owner,
                ["permissions"] = permissions.ToString(CultureInfo.InvariantCulture),
                ["features"] = new JsonArray(),
            });
        }
        return guilds;
    }

    private async Task<JsonArray> ListMembersAsync(string id, CancellationToken token)
    {
        await GetChatAsync(id, true, token).ConfigureAwait(false);
        return Members(await Platform.Store.GetMemberRosterAsync(id, token).ConfigureAwait(false));
    }

    private async Task<JsonObject> GetGuildMemberAsync(string guildId, string userId, CancellationToken token)
    {
        await GetChatAsync(guildId, true, token).ConfigureAwait(false);
        var member = await Platform.Store.GetMemberAsync(guildId, userId, token).ConfigureAwait(false) ?? throw UnknownRoute();
        return MemberObject(member, await GetUserObjectAsync(userId, token).ConfigureAwait(false));
    }

    private JsonArray Members(IReadOnlyList<MemberRosterItem> roster) =>
        new(roster.Select(item => MemberObject(item.Member, UserObject(item.User))).ToArray());

    private static JsonObject MemberObject(GroupMember member, JsonObject user) => new()
    {
        ["user"] = user,
        ["nick"] = member.Card,
        ["roles"] = new JsonArray(),
        ["joined_at"] = member.JoinedAt,
        ["deaf"] = false,
        ["mute"] = member.IsMuted,
        ["flags"] = 0,
    };

    private static JsonObject GroupChannel(Group group) => new()
    {
        ["id"] = group.Id,
        ["type"] = 0,
        ["guild_id"] = group.Id,
        ["name"] = group.Name,
        ["position"] = 0,
        ["permission_overwrites"] = new JsonArray(),
    };

    private async Task<JsonObject> DmChannelAsync(string id, CancellationToken token) => new()
    {
        ["id"] = id,
        ["type"] = 1,
        ["recipients"] = new JsonArray(await GetUserObjectAsync(id, token).ConfigureAwait(false)),
    };

    private async Task<JsonObject> GetUserObjectAsync(string id, CancellationToken token) =>
        UserObject(await Platform.Store.GetUserAsync(id, token).ConfigureAwait(false) ?? throw UnknownRoute());

    private JsonObject UserObject(User user) => new()
    {
        ["id"] = user.Id,
        ["username"] = user.DisplayName,
        ["discriminator"] = "0",
        ["avatar"] = null,
        ["bot"] = user.Id == SelfId,
    };

    private static string RequiredString(JsonObject body, string key) =>
        body[key] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var text)
            && !string.IsNullOrWhiteSpace(text) ? text : throw new BadHttpRequestException($"Expected a nonempty {key}");

    private static BadHttpRequestException UnknownRoute() => new("Unknown resource or route", StatusCodes.Status404NotFound);

    internal static bool OptionalBoolean(JsonObject body, string key) => body[key]?.GetValueKind() switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False or null => false,
        _ => throw new BadHttpRequestException($"Expected a boolean {key}"),
    };
}
