using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Asuka.Core;
using Microsoft.AspNetCore.Http;

namespace Asuka.Protocols;

public sealed partial class FeishuBotProtocol : BotApiProtocol
{
    private const string TenantKey = "asuka";
    private const string BootstrapPath = "/callback/ws/endpoint";
    private const string TokenPath = "/open-apis/auth/v3/tenant_access_token/internal";

    public FeishuBotProtocol(string selfId, PlatformService platform, ConnectionSettings settings)
        : base(ProtocolKind.Feishu, selfId, platform, settings) { }

    protected override bool Authorized(string? authorization) => HasIssuedToken(authorization, "Bearer");

    internal override async Task HandleHttpAsync(HttpContext context, CancellationToken token)
    {
        var request = context.Request;
        var path = request.Path.Value?.TrimEnd('/');
        if (path is BootstrapPath or TokenPath)
        {
            if (!HttpMethods.IsPost(request.Method))
                throw new BadHttpRequestException("Expected POST.", StatusCodes.Status405MethodNotAllowed);
            var bootstrap = path == BootstrapPath;
            var body = await ReadJsonAsync(context, allowMissingContentType: bootstrap, token).ConfigureAwait(false);
            if (StringField(body, bootstrap ? "AppID" : "app_id") != ApplicationId
                || !SecretEquals(StringField(body, bootstrap ? "AppSecret" : "app_secret"), Settings.AccessToken))
                throw Unauthorized();
            var response = bootstrap
                ? Success(new JsonObject { ["URL"] = GetTicketUrl(), ["ClientConfig"] = ClientConfig() })
                : new JsonObject
                {
                    ["code"] = 0,
                    ["msg"] = "ok",
                    ["tenant_access_token"] = IssueToken(),
                    ["expire"] = TokenExpiresIn,
                };
            await WriteJsonAsync(context, response, StatusCodes.Status200OK, token).ConfigureAwait(false);
            return;
        }

        if (path == "/bot/avatar.svg" && HttpMethods.IsGet(request.Method))
        {
            context.Response.ContentType = "image/svg+xml";
            await context.Response.WriteAsync("""<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 64 64"><rect width="64" height="64" rx="32" fill="#586578"/><circle cx="32" cy="24" r="10" fill="white"/><path d="M12 58a20 20 0 0 1 40 0" fill="white"/></svg>""", token).ConfigureAwait(false);
            return;
        }
        if (!Authorized(request.Headers.Authorization)) throw Unauthorized();
        if (path == "/open-apis/bot/v3/info" && HttpMethods.IsGet(request.Method))
        {
            var bot = await Platform.Store.GetUserAsync(SelfId, token).ConfigureAwait(false) ?? throw Missing();
            var avatar = Uri.TryCreate(bot.Avatar, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http"
                ? uri.AbsoluteUri : new UriBuilder(GatewayUrl) { Scheme = "http", Path = "/bot/avatar.svg" }.Uri.AbsoluteUri;
            await WriteJsonAsync(context, new JsonObject
            {
                ["code"] = 0,
                ["msg"] = "ok",
                ["bot"] = new JsonObject
                {
                    ["activate_status"] = 2,
                    ["app_name"] = bot.DisplayName,
                    ["open_id"] = "ou_" + SelfId,
                    ["avatar_url"] = avatar,
                    ["ip_white_list"] = new JsonArray(),
                },
            }, StatusCodes.Status200OK, token).ConfigureAwait(false);
            return;
        }
        const string imPrefix = "/open-apis/im/v1/";
        if (path?.StartsWith(imPrefix, StringComparison.Ordinal) != true) throw Missing();
        var parts = path[imPrefix.Length..].Split('/');
        JsonObject data = (parts, request.Method) switch
        {
            (["chats"], "GET") => await ListChatsAsync(request, token).ConfigureAwait(false),
            (["chats", var id], "GET") => await ChatInfoAsync(id, token).ConfigureAwait(false),
            (["chats", var id, "members"], "GET") => await MembersAsync(id, request, token).ConfigureAwait(false),
            (["messages"], "POST") => await SendAsync(context, null, token).ConfigureAwait(false),
            (["messages", var id, "reply"], "POST") => await SendAsync(context, await FindMessageAsync(id, token).ConfigureAwait(false), token).ConfigureAwait(false),
            (["messages", var id], "GET") => new JsonObject
            {
                ["items"] = new JsonArray(await RestMessageAsync(await FindMessageAsync(id, token).ConfigureAwait(false),
                    IdType(request, "user_id_type"), request.Query.ContainsKey("user_id_type"), token).ConfigureAwait(false)),
            },
            (["messages", var id], "DELETE") => await RecallAsync(id, token).ConfigureAwait(false),
            _ => throw Missing(),
        };
        await WriteJsonAsync(context, Success(data), StatusCodes.Status200OK, token).ConfigureAwait(false);
    }

    private async Task<JsonObject> ListChatsAsync(HttpRequest request, CancellationToken token)
    {
        var groups = await Platform.Store.GetGroupsContainingAsync(SelfId, token).ConfigureAwait(false);
        var sort = request.Query["sort_type"].ToString();
        if (sort is "" or "ByCreateTimeAsc")
            return Page(request, groups.OrderBy(g => g.CreatedAt).ThenBy(g => g.Id, StringComparer.Ordinal).Select(GroupInfo));
        if (sort != "ByActiveTimeDesc") throw Invalid("Unsupported chat sort order.");
        var chats = await Platform.Store.GetActiveChatsAsync(SelfId, token).ConfigureAwait(false);
        var activity = chats.Where(c => c.Chat.Scene == ChatScene.Group).ToDictionary(c => c.Chat.PeerId, c => c.LastMessage.Time);
        return Page(request, groups.OrderByDescending(g => activity.GetValueOrDefault(g.Id, g.CreatedAt))
            .ThenByDescending(g => g.Id, StringComparer.Ordinal).Select(GroupInfo));
    }

    private async Task<JsonObject> ChatInfoAsync(string id, CancellationToken token)
    {
        var chat = await FindChatAsync(id, token).ConfigureAwait(false);
        if (chat.Scene == ChatScene.Group)
            return GroupInfo(await Platform.Store.GetGroupAsync(chat.PeerId, token).ConfigureAwait(false) ?? throw Missing());
        var peer = await Platform.Store.GetUserAsync(chat.PeerId, token).ConfigureAwait(false) ?? throw Missing();
        return new JsonObject { ["chat_id"] = id, ["chat_mode"] = "p2p", ["name"] = peer.DisplayName };
    }

    private static JsonObject GroupInfo(Group group) => new()
    {
        ["chat_id"] = "oc_" + group.Id,
        ["chat_mode"] = "group",
        ["name"] = group.Name,
        ["description"] = group.Intro,
    };

    private async Task<JsonObject> MembersAsync(string id, HttpRequest request, CancellationToken token)
    {
        var chat = await FindChatAsync(id, token).ConfigureAwait(false);
        if (chat.Scene != ChatScene.Group) throw Invalid("Expected a group chat.");
        var type = IdType(request, "member_id_type");
        var members = await Platform.Store.GetMemberRosterAsync(chat.PeerId, token).ConfigureAwait(false);
        return Page(request, members.Select(m => new JsonObject
        {
            ["member_id_type"] = type,
            ["member_id"] = UserId(m.User.Id, type),
            ["name"] = m.User.DisplayName,
            ["tenant_key"] = TenantKey,
        }));
    }

    private static JsonObject Page(HttpRequest request, IEnumerable<JsonObject> items)
    {
        var size = ReadInteger("page_size", 20);
        var start = ReadInteger("page_token", 0);
        if (size is < 1 or > 100) throw Invalid("Invalid page size.");
        var page = items.Skip(start).Take(size + 1).ToArray();
        if (start > 0 && page.Length == 0) throw Invalid("Invalid page token.");
        var more = page.Length > size;
        var result = new JsonObject { ["items"] = new JsonArray(page.Take(size).ToArray()), ["has_more"] = more };
        if (more) result["page_token"] = (start + size).ToString(CultureInfo.InvariantCulture);
        return result;

        int ReadInteger(string key, int fallback) => !request.Query.TryGetValue(key, out var value) ? fallback
            : int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ? parsed
            : throw Invalid("Invalid pagination parameter.");
    }

    private async Task<JsonObject> SendAsync(HttpContext context, Message? parent, CancellationToken token)
    {
        var body = await ReadJsonAsync(context, token).ConfigureAwait(false);
        if (StringField(body, "msg_type") != "text" || StringField(body, "content") is not { } content
            || JsonNode.Parse(content, documentOptions: new() { AllowDuplicateProperties = false }) is not JsonObject inner
            || StringField(inner, "text") is not { Length: > 0 } text)
            throw Invalid("Expected text message content.");
        if (parent is not null && body.ContainsKey("reply_in_thread")
            && body["reply_in_thread"]?.GetValueKind() != JsonValueKind.False)
            throw Invalid("Threaded replies are unsupported.");
        var chat = parent?.Chat ?? await RecipientAsync(StringField(body, "receive_id") ?? "",
            context.Request.Query["receive_id_type"].ToString(), token).ConfigureAwait(false);
        List<MessageSegment> segments = [];
        if (parent is not null) segments.Add(new ReplySegment(parent.Id));
        segments.Add(new TextSegment(text));
        var sent = await Platform.SendMessageAsync(chat.Scene, chat.PeerId, SelfId, SelfId, segments, token).ConfigureAwait(false);
        return await RestMessageAsync(sent, "open_id", explicitIdType: false, token).ConfigureAwait(false);
    }

    private Task<Chat> RecipientAsync(string id, string type, CancellationToken token) => type switch
    {
        "chat_id" => FindChatAsync(id, token),
        "open_id" => GetChatAsync(Unprefix(id, "ou_"), false, token),
        "union_id" => GetChatAsync(Unprefix(id, "on_"), false, token),
        "user_id" when id.Length > 0 => GetChatAsync(id, false, token),
        _ => throw Invalid("Invalid recipient."),
    };

    private Task<Chat> FindChatAsync(string id, CancellationToken token) => id.StartsWith("oc_p2p_", StringComparison.Ordinal)
        ? GetChatAsync(Unprefix(id, "oc_p2p_"), false, token) : GetChatAsync(Unprefix(id, "oc_"), true, token);

    private Task<Message> FindMessageAsync(string id, CancellationToken token) => GetMessageAsync(Unprefix(id, "om_"), token);

    private async Task<JsonObject> RecallAsync(string id, CancellationToken token)
    {
        var message = await FindMessageAsync(id, token).ConfigureAwait(false);
        if (message.Scene == ChatScene.Group && message.SenderId != SelfId && message.Time < DateTimeOffset.UtcNow.AddYears(-1))
            throw new BadHttpRequestException("The group message is too old to recall.", StatusCodes.Status403Forbidden);
        await Platform.RecallMessageAsync(message.Id, SelfId, token).ConfigureAwait(false);
        return new JsonObject();
    }

    private static string IdType(HttpRequest request, string key) => request.Query[key].ToString() switch
    {
        "" => "open_id",
        "open_id" or "union_id" or "user_id" => request.Query[key].ToString(),
        _ => throw Invalid("Invalid user ID type."),
    };

    private static string UserId(string id, string type) => type switch
    {
        "open_id" => "ou_" + id,
        "union_id" => "on_" + id,
        _ => id,
    };

    private static string Unprefix(string id, string prefix) =>
        id.StartsWith(prefix, StringComparison.Ordinal) && id.Length > prefix.Length ? id[prefix.Length..] : throw Invalid("Invalid ID.");

    private static string? StringField(JsonObject obj, string name) =>
        obj[name] is System.Text.Json.Nodes.JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;

    private static JsonObject Success(JsonObject data) => new() { ["code"] = 0, ["msg"] = "ok", ["data"] = data };
    private static BadHttpRequestException Invalid(string message) => new(message);
    private static BadHttpRequestException Unauthorized() => new("Invalid credentials.", StatusCodes.Status401Unauthorized);
    private static BadHttpRequestException Missing() => new("Resource not found.", StatusCodes.Status404NotFound);
}
