using System.Text.Json.Nodes;
using Asuka.Core;

namespace Asuka.Protocols;

public sealed partial class DiscordBotProtocol
{
    public override async Task<IReadOnlyList<OutboundFrame>> EncodeAsync(
        DomainEvent domainEvent, CancellationToken cancellationToken = default)
    {
        if (domainEvent.SelfId != SelfId) return [];
        string name;
        JsonObject data;
        switch (domainEvent.Payload)
        {
            case MessageEvent { Message: { Anonymous: null, IsRecalled: false } message } when message.SelfId == SelfId:
                if (!await CanSeeChannelAsync(message.Scene, message.PeerId, cancellationToken).ConfigureAwait(false)) return [];
                name = "MESSAGE_CREATE";
                data = await MessageObjectAsync(message, cancellationToken).ConfigureAwait(false);
                break;
            case MessageRecalledEvent { Detail: { Anonymous: null } detail }:
                if (!await VisibleEventMessageAsync(detail.MessageId, detail.Scene, detail.PeerId, cancellationToken).ConfigureAwait(false)) return [];
                name = "MESSAGE_DELETE";
                data = ChannelFields(detail.Scene, detail.PeerId);
                data["id"] = detail.MessageId;
                break;
            case MessageReactionEvent { Reaction: { ReactionType: DiscordReaction.StorageType } reaction }
                when DiscordReaction.TryParse(reaction.Reaction, out var emojiName, out var emojiId):
                if (!await VisibleEventMessageAsync(reaction.MessageId, reaction.Scene, reaction.PeerId, cancellationToken).ConfigureAwait(false)) return [];
                name = reaction.Added ? "MESSAGE_REACTION_ADD" : "MESSAGE_REACTION_REMOVE";
                data = ChannelFields(reaction.Scene, reaction.PeerId);
                data["message_id"] = reaction.MessageId;
                data["user_id"] = reaction.UserId;
                data["emoji"] = EmojiObject(emojiName, emojiId);
                data["burst"] = false;
                data["type"] = 0;
                break;
            case GroupMemberAddedEvent { Change: var selfJoin } when selfJoin.UserId == SelfId:
                if (!await CanSeeChannelAsync(ChatScene.Group, selfJoin.GroupId, cancellationToken).ConfigureAwait(false)) return [];
                name = "GUILD_CREATE";
                data = await GetGuildAsync(selfJoin.GroupId, cancellationToken).ConfigureAwait(false);
                break;
            case GroupMemberRemovedEvent { Change: var selfLeave } when selfLeave.UserId == SelfId:
                name = "GUILD_DELETE";
                data = new JsonObject { ["id"] = selfLeave.GroupId };
                break;
            case GroupMemberAddedEvent { Change: var joined }:
                if (!await CanSeeChannelAsync(ChatScene.Group, joined.GroupId, cancellationToken).ConfigureAwait(false)
                    || await Platform.Store.GetMemberAsync(joined.GroupId, joined.UserId, cancellationToken).ConfigureAwait(false) is not { } member)
                    return [];
                name = "GUILD_MEMBER_ADD";
                data = MemberObject(member, await GetUserObjectAsync(joined.UserId, cancellationToken).ConfigureAwait(false));
                data["guild_id"] = joined.GroupId;
                break;
            case GroupMemberRemovedEvent { Change: var left }:
                if (!await CanSeeChannelAsync(ChatScene.Group, left.GroupId, cancellationToken).ConfigureAwait(false)) return [];
                name = "GUILD_MEMBER_REMOVE";
                data = new JsonObject
                {
                    ["guild_id"] = left.GroupId,
                    ["user"] = await GetUserObjectAsync(left.UserId, cancellationToken).ConfigureAwait(false),
                };
                break;
            case GroupNameChangedEvent renamed:
                if (!await CanSeeChannelAsync(ChatScene.Group, renamed.GroupId, cancellationToken).ConfigureAwait(false)) return [];
                name = "GUILD_UPDATE";
                data = await GetGuildAsync(renamed.GroupId, cancellationToken).ConfigureAwait(false);
                break;
            case GroupDisbandedEvent disbanded:
                name = "GUILD_DELETE";
                data = new JsonObject { ["id"] = disbanded.GroupId, ["unavailable"] = false };
                break;
            default:
                return [];
        }

        return [new OutboundFrame(new JsonObject { ["t"] = name, ["d"] = data }, name)];
    }

    private async Task<bool> CanSeeChannelAsync(ChatScene scene, string peerId, CancellationToken token) =>
        scene == ChatScene.Friend || scene == ChatScene.Group
        && await Platform.Store.GetMemberAsync(peerId, SelfId, token).ConfigureAwait(false) is not null;

    private async Task<bool> VisibleEventMessageAsync(string id, ChatScene scene, string peerId, CancellationToken token)
    {
        var stored = await Platform.Store.GetMessageAsync(id, token).ConfigureAwait(false);
        return stored is { Anonymous: null } && stored.SelfId == SelfId && stored.Scene == scene && stored.PeerId == peerId
            && await CanSeeChannelAsync(scene, peerId, token).ConfigureAwait(false);
    }
}
