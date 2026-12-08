using System.Text.Json.Nodes;
using Asuka.Core;

namespace Asuka.Protocols;

public sealed partial class QqOfficialBotProtocol
{
    public override async Task<IReadOnlyList<OutboundFrame>> EncodeAsync(DomainEvent domainEvent, CancellationToken cancellationToken = default)
    {
        if (domainEvent.SelfId != SelfId) return [];
        string name;
        JsonObject data;
        switch (domainEvent.Payload)
        {
            case MessageEvent { Message: { Anonymous: null } message } when message.SelfId == SelfId:
                if (message.Scene == ChatScene.Group && !await IsGroupMemberAsync(message.PeerId, cancellationToken).ConfigureAwait(false)) return [];
                name = (Settings.QqGuildEvents, message.Scene.IsPrivate()) switch
                {
                    (false, true) => "C2C_MESSAGE_CREATE",
                    (false, false) => "GROUP_AT_MESSAGE_CREATE",
                    (true, true) => "DIRECT_MESSAGE_CREATE",
                    _ => message.Content.Mentions().Contains(SelfId) ? "AT_MESSAGE_CREATE" : "MESSAGE_CREATE",
                };
                data = await WireMessageAsync(message, Settings.QqGuildEvents, null, cancellationToken).ConfigureAwait(false);
                break;
            case MessageRecalledEvent { Detail: { Anonymous: null } recall } when Settings.QqGuildEvents:
                var original = await Platform.Store.GetMessageAsync(recall.MessageId, cancellationToken).ConfigureAwait(false);
                if (original is null || original.Anonymous is not null || original.SelfId != SelfId
                    || original.Scene != recall.Scene || original.PeerId != recall.PeerId
                    || (original.Scene == ChatScene.Group && !await IsGroupMemberAsync(original.PeerId, cancellationToken).ConfigureAwait(false))) return [];
                name = original.Scene.IsPrivate() ? "DIRECT_MESSAGE_DELETE" : "MESSAGE_DELETE";
                data = new JsonObject
                {
                    ["message"] = await WireMessageAsync(original, true, null, cancellationToken).ConfigureAwait(false),
                    ["op_user"] = Account(await UserAsync(recall.OperatorId, cancellationToken).ConfigureAwait(false)),
                };
                break;
            case FriendAddedEvent added:
                name = "FRIEND_ADD";
                data = new JsonObject { ["openid"] = added.UserId, ["timestamp"] = domainEvent.Time.ToUnixTimeSeconds() };
                break;
            case FriendRemovedEvent removed:
                name = "FRIEND_DEL";
                data = new JsonObject { ["openid"] = removed.UserId, ["timestamp"] = domainEvent.Time.ToUnixTimeSeconds() };
                break;
            case GroupMemberAddedEvent:
            case GroupMemberRemovedEvent:
                var joined = domainEvent.Payload is GroupMemberAddedEvent;
                var change = domainEvent.Payload is GroupMemberAddedEvent add ? add.Change : ((GroupMemberRemovedEvent)domainEvent.Payload).Change;
                if (change.UserId != SelfId && !await IsGroupMemberAsync(change.GroupId, cancellationToken).ConfigureAwait(false)) return [];
                if (Settings.QqGuildEvents)
                {
                    name = joined ? "GUILD_MEMBER_ADD" : "GUILD_MEMBER_REMOVE";
                    data = new JsonObject
                    {
                        ["guild_id"] = change.GroupId,
                        ["user"] = Account(await UserAsync(change.UserId, cancellationToken).ConfigureAwait(false)),
                        ["op_user_id"] = change.OperatorId,
                        ["joined_at"] = Timestamp(domainEvent.Time),
                        ["roles"] = new JsonArray(),
                    };
                }
                else if (change.UserId == SelfId)
                {
                    name = joined ? "GROUP_ADD_ROBOT" : "GROUP_DEL_ROBOT";
                    data = new JsonObject
                    {
                        ["group_openid"] = change.GroupId,
                        ["op_member_openid"] = change.OperatorId,
                        ["timestamp"] = domainEvent.Time.ToUnixTimeSeconds(),
                    };
                }
                else
                {
                    name = joined ? "GROUP_MEMBER_ADD" : "GROUP_MEMBER_REMOVE";
                    data = new JsonObject { ["group_openid"] = change.GroupId, ["member_openid"] = change.UserId, ["timestamp"] = Timestamp(domainEvent.Time) };
                }
                break;
            default:
                return [];
        }
        return [new OutboundFrame(new JsonObject { ["t"] = name, ["d"] = data }, name)];
    }

    private async Task<bool> IsGroupMemberAsync(string groupId, CancellationToken token) =>
        await Platform.Store.GetMemberAsync(groupId, SelfId, token).ConfigureAwait(false) is not null;
}
