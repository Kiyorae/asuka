using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Asuka.Core;
using Microsoft.AspNetCore.Http;

namespace Asuka.Protocols;

/// <summary>Shared account, token lifetime and conversation access for the REST and gateway simulators.</summary>
public abstract class BotApiProtocol : IProtocolImplementation
{
    private readonly object _tokenLock = new();
    private string? _issuedToken;
    private DateTimeOffset _expiresAt;

    protected BotApiProtocol(ProtocolKind kind, string selfId, PlatformService platform, ConnectionSettings settings)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(selfId);
        Kind = kind;
        SelfId = selfId;
        Platform = platform;
        Settings = settings;
    }

    public ProtocolKind Kind { get; }
    public string SelfId { get; }
    public string Identifier => Kind.ToString();
    public string DisplayName => Kind.DisplayName();
    protected PlatformService Platform { get; }
    protected ConnectionSettings Settings { get; }
    protected string ApplicationId => string.IsNullOrWhiteSpace(Settings.ApplicationId) ? SelfId : Settings.ApplicationId;
    protected string GatewayUrl
    {
        get
        {
            var host = Settings.AdvertisedHost ?? Settings.Host;
            if (host is "0.0.0.0" or "::" or "[::]") host = "127.0.0.1";
            return new UriBuilder("ws", host, Settings.Port, "/gateway").Uri.AbsoluteUri;
        }
    }

    public IReadOnlySet<TransportMode> SupportedTransports { get; } = new HashSet<TransportMode> { TransportMode.BotApiService };
    WebSocketClientHandshake IProtocolImplementation.ClientHandshake => WebSocketClientHandshake.Default;
    TimeSpan? IProtocolImplementation.HeartbeatInterval => null;
    Task<ProtocolReply> IProtocolImplementation.HandleAsync(ProtocolCall request, CancellationToken cancellationToken) =>
        throw new NotSupportedException("Bot APIs dispatch by HTTP method and route.");
    JsonObject IProtocolImplementation.CreateEnvelope(ProtocolReply reply, JsonNode? echo) =>
        throw new NotSupportedException("Bot APIs return route-specific responses.");

    internal abstract Task HandleHttpAsync(HttpContext context, CancellationToken token);
    public abstract Task<IReadOnlyList<OutboundFrame>> EncodeAsync(DomainEvent domainEvent, CancellationToken cancellationToken = default);
    internal abstract Task HandleGatewayAsync(HttpContext context, CancellationToken token);
    internal abstract Task DeliverAsync(OutboundFrame frame, CancellationToken token);
    internal abstract void ResetSession();
    protected abstract bool Authorized(string? authorization);

    protected static bool SecretEquals(string? actual, string expected) =>
        !string.IsNullOrEmpty(expected) && TokenAuthentication.FixedEquals(expected, actual);

    protected string IssueToken()
    {
        lock (_tokenLock)
        {
            if (_issuedToken is null || _expiresAt <= DateTimeOffset.UtcNow)
            {
                _issuedToken = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
                _expiresAt = DateTimeOffset.UtcNow.AddHours(2);
            }
            return _issuedToken;
        }
    }

    protected int TokenExpiresIn
    {
        get { lock (_tokenLock) return Math.Max(0, (int)Math.Ceiling((_expiresAt - DateTimeOffset.UtcNow).TotalSeconds)); }
    }

    protected bool HasIssuedToken(string? authorization, string scheme)
    {
        lock (_tokenLock)
        {
            return _issuedToken is not null && _expiresAt > DateTimeOffset.UtcNow
                && SecretEquals(authorization, $"{scheme} {_issuedToken}");
        }
    }

    internal void EndSession()
    {
        lock (_tokenLock) _issuedToken = null;
        ResetSession();
    }

    protected static Task<JsonObject> ReadJsonAsync(HttpContext context, CancellationToken token) =>
        ReadJsonAsync(context, allowMissingContentType: false, token);

    protected static async Task<JsonObject> ReadJsonAsync(HttpContext context, bool allowMissingContentType, CancellationToken token)
    {
        if (!context.Request.HasJsonContentType()
            && !(allowMissingContentType && !context.Request.Headers.ContainsKey("Content-Type")))
            throw new BadHttpRequestException("Expected application/json.", StatusCodes.Status415UnsupportedMediaType);
        return await JsonNode.ParseAsync(context.Request.Body, documentOptions: new() { AllowDuplicateProperties = false },
            cancellationToken: token).ConfigureAwait(false) as JsonObject
            ?? throw new JsonException("Expected a JSON object.");
    }

    protected static Task WriteJsonAsync(HttpContext context, JsonNode payload, int status, CancellationToken token)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(payload, cancellationToken: token);
    }

    protected async Task<Chat> GetChatAsync(string peerId, bool group, CancellationToken token)
    {
        if (group)
        {
            if (await Platform.Store.GetMemberAsync(peerId, SelfId, token).ConfigureAwait(false) is null)
                throw new PlatformException(PlatformError.NotAMember, "Bot is not a member of this group.");
        }
        else if (peerId == SelfId || await Platform.Store.GetUserAsync(peerId, token).ConfigureAwait(false) is null)
        {
            throw new PlatformException(PlatformError.UserNotFound, "Peer not found.");
        }
        return new Chat(group ? ChatScene.Group : ChatScene.Friend, peerId, SelfId);
    }

    protected async Task<Message> GetMessageAsync(string id, CancellationToken token)
    {
        var message = await Platform.Store.GetMessageAsync(id, token).ConfigureAwait(false);
        if (message is null || message.SelfId != SelfId || message.IsRecalled || message.Anonymous is not null)
            throw new PlatformException(PlatformError.MessageNotFound, "Message not found.");
        await GetChatAsync(message.PeerId, message.Scene == ChatScene.Group, token).ConfigureAwait(false);
        return message;
    }

    internal Task WriteErrorAsync(HttpContext context, int status, CancellationToken token)
    {
        var message = status switch
        {
            400 => "Invalid request",
            401 => "Invalid credentials",
            403 => "Permission denied",
            404 => "Resource not found",
            405 => "Method not allowed",
            409 => "Already exists",
            413 => "Request too large",
            415 => "Unsupported media type",
            429 => "Rate limit reached",
            501 => "Unsupported operation",
            _ => "Request failed",
        };
        var payload = new JsonObject { ["code"] = status, [Kind == ProtocolKind.Feishu ? "msg" : "message"] = message };
        return WriteJsonAsync(context, payload, status, token);
    }
}
