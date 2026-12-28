using System.Text.Json.Nodes;
using JsonValue = System.Text.Json.Nodes.JsonValue;
using Asuka.Core;
using Asuka.Mcp;
using Asuka.Protocols;

namespace Asuka.App;

public sealed partial class AppEnvironment
{
    private async Task<object> InvokeMcpSimulationAsync(
        string tool, JsonObject args, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var input = new SimulationInput(args);
        var kind = input.Required("kind");
        var actor = input.Required("actorId");
        var group = input.Optional("groupId");
        var bot = BotPersona?.Id ?? throw new McpInputException("Select a bot before simulating activity.");
        if (actor == bot) throw new McpInputException("Choose a persona other than the active bot.");
        var capabilities = Capabilities;

        try
        {
            return tool switch
            {
                "simulate_request" => await CreateRequestAsync(),
                "simulate_event" => await SimulateEventAsync(),
                _ => throw new McpInputException("Unknown simulation tool."),
            };
        }
        catch (PlatformException ex)
        {
            throw new McpInputException(ex.Error switch
            {
                PlatformError.UserNotFound => "The specified persona does not exist.",
                PlatformError.GroupNotFound => "The specified group does not exist.",
                PlatformError.MessageNotFound => "The specified message does not exist.",
                PlatformError.NotAMember => "A required participant is not a group member.",
                PlatformError.AlreadyExists => "The relationship or request already exists.",
                PlatformError.Muted or PlatformError.WholeGroupMuted => "The sender is muted.",
                _ => "The platform does not permit this simulation for these participants.",
            });
        }

        async Task<object> CreateRequestAsync()
        {
            var requestKind = kind switch
            {
                "friend" => RequestKind.Friend,
                "groupJoin" => RequestKind.GroupJoin,
                "groupInvite" => RequestKind.GroupInvite,
                "groupInvitedJoin" => RequestKind.GroupInvitedJoin,
                _ => throw new McpInputException("Unknown request kind."),
            };
            if (!capabilities.SupportsRequest(requestKind))
                throw new McpInputException("The selected protocol does not support this request.");
            if ((requestKind == RequestKind.Friend) != (group is null))
                throw new McpInputException("Group requests require groupId. Friend requests must omit it.");

            var milky = capabilities.Protocol == ProtocolKind.Milky;
            var filtered = milky && requestKind != RequestKind.GroupInvite && input.Boolean("filtered", false);
            var comment = requestKind is RequestKind.Friend or RequestKind.GroupJoin
                || (requestKind == RequestKind.GroupInvite && capabilities.Protocol == ProtocolKind.OneBotV11)
                ? input.Optional("comment", 1024) ?? "" : "";
            var via = milky && requestKind == RequestKind.Friend ? input.Optional("via") ?? "asuka" : "asuka";
            var source = milky && requestKind == RequestKind.GroupInvite ? input.Optional("sourceGroupId") : null;
            var invitee = requestKind == RequestKind.GroupInvitedJoin ? input.Required("inviteeId") : null;
            input.CheckComplete();

            var request = requestKind switch
            {
                RequestKind.Friend => await Platform.RequestFriendAsync(actor, bot, comment, filtered, via, cancellationToken),
                RequestKind.GroupJoin => await Platform.RequestJoinGroupAsync(group!, actor, bot, comment, filtered, cancellationToken),
                RequestKind.GroupInvite => await Platform.InviteToGroupAsync(group!, actor, bot, comment, source, cancellationToken),
                RequestKind.GroupInvitedJoin => await Platform.RequestInvitedJoinGroupAsync(group!, actor, invitee!, bot, filtered, cancellationToken),
                _ => throw new McpInputException("Unknown request kind."),
            };
            return new { ok = true, kind, requestId = request.Id };
        }

        async Task<object> SimulateEventAsync()
        {
            if (kind is not ("message" or "nudge" or "reaction" or "recall" or "luckyKing"))
                throw new McpInputException("Unknown event kind.");
            var scene = ChatScene.Group;
            if (group is not null)
            {
                if (await Store.GetMemberAsync(group, bot, cancellationToken) is null)
                    throw new McpInputException("The active bot must belong to this group.");
            }
            else if (kind is "message" or "nudge")
            {
                scene = await Store.GetFriendshipAsync(bot, actor, cancellationToken) is null
                    ? ChatScene.Temp : ChatScene.Friend;
            }

            // Message IDs are global. Never change another bot's or peer's history.
            Message? message = null;
            if (kind is "reaction" or "recall")
            {
                message = await Store.GetMessageAsync(input.Required("messageId"), cancellationToken);
                if (message is null || message.IsRecalled || message.SelfId != bot
                    || message.PeerId != (group ?? actor) || message.Scene.IsPrivate() != (group is null)
                    || (message.Anonymous is not null && !capabilities.SupportsAnonymous(message.Scene)))
                    throw new McpInputException("Choose an active message in the specified conversation.");
                scene = message.Scene;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (BotPersona?.Id != bot || Preferences.Protocol != capabilities.Protocol || !HasReadyMessageContext || !IsBotOnline)
                throw new McpInputException("A ready session with the same online bot and protocol is required.");

            switch (kind)
            {
                case "message":
                    var text = input.Required("text", 4096);
                    input.CheckComplete();
                    var sent = await Platform.SendMessageAsync(scene, group ?? actor, actor, bot,
                        [new TextSegment(text)], cancellationToken);
                    return new { ok = true, kind, messageId = sent.Id };
                case "nudge":
                    var target = input.Optional("targetId") ?? bot;
                    input.CheckComplete();
                    if (!capabilities.SupportsNudges(scene) || (group is null && target != bot))
                        throw new McpInputException("Nudges require a supported group or a direct nudge to the bot from a friend.");
                    await Platform.PokeAsync(scene, group ?? bot, actor, target, cancellationToken);
                    break;
                case "luckyKing":
                    var winner = input.Required("targetId");
                    input.CheckComplete();
                    if (!capabilities.GroupHonors || group is null)
                        throw new McpInputException("Lucky king requires a OneBot v11 group.");
                    await Platform.PublishGroupLuckyKingAsync(group, actor, winner, actor, cancellationToken);
                    break;
                case "reaction":
                    var reaction = input.Required("reaction");
                    var type = input.Optional("reactionType")
                        ?? (capabilities.Protocol == ProtocolKind.Discord ? DiscordReaction.StorageType : "face");
                    var added = input.Boolean("added", true);
                    input.CheckComplete();
                    if (!capabilities.SupportsReactions(scene, type)
                        || (type == DiscordReaction.StorageType && !DiscordReaction.TryParse(reaction, out _, out _)))
                        throw new McpInputException("Unsupported reaction for the protocol or conversation.");
                    await Platform.ReactAsync(message!.Id, actor, reaction, added, type, cancellationToken);
                    break;
                case "recall":
                    input.CheckComplete();
                    if (capabilities.Protocol == ProtocolKind.QqOfficial && !Preferences.QqGuildEvents)
                        throw new McpInputException("QQ Official recall events require guild mode.");
                    await Platform.RecallMessageAsync(message!.Id, actor, cancellationToken);
                    break;
            }
            return new { ok = true, kind };
        }
    }

    // Only fields consumed by the chosen kind and protocol are accepted.
    private sealed class SimulationInput(JsonObject args)
    {
        private int _consumed;

        public string Required(string key, int limit = 128) =>
            Optional(key, limit) ?? throw new McpInputException("A required simulation argument is missing.");

        public string? Optional(string key, int limit = 128)
        {
            if (!args.TryGetPropertyValue(key, out var node)) return null;
            if (node is not JsonValue value || !value.TryGetValue<string>(out var text)
                || string.IsNullOrWhiteSpace(text) || text.Length > limit || text.Contains('\0'))
                throw new McpInputException("A simulation string is blank, invalid or too long.");
            _consumed++;
            return text;
        }

        public bool Boolean(string key, bool fallback)
        {
            if (!args.TryGetPropertyValue(key, out var node)) return fallback;
            if (node is not JsonValue value || !value.TryGetValue<bool>(out var result))
                throw new McpInputException("Expected a boolean simulation argument.");
            _consumed++;
            return result;
        }

        public void CheckComplete()
        {
            if (_consumed != args.Count)
                throw new McpInputException("Unexpected argument for this simulation kind or protocol.");
        }
    }
}
