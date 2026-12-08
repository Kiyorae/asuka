namespace Asuka.Core;

public sealed record MemberMuteUpdate(string UserId, DateTimeOffset? MutedUntil);

public sealed partial class PlatformService
{
    public Task SetMemberMutesAsync(string groupId, string operatorId, IReadOnlyList<MemberMuteUpdate> updates,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(updates);
        var targets = updates.ToArray();
        return MutateAsync(async token =>
        {
            var recipients = await Store.ModerateMembersAsync(groupId, operatorId, AsukaStore.MemberModeration.Mute,
                targets, RegisteredBotIds(), token).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            foreach (var target in targets)
            {
                var mute = new GroupMute(groupId, target.UserId, operatorId, target.MutedUntil.HasValue, target.MutedUntil - now);
                PublishToRecipients(recipients, new GroupMutedEvent(mute), operatorId);
            }
        }, cancellationToken);
    }

    public Task RemoveGroupMembersAsync(string groupId, string operatorId, IReadOnlyList<string> userIds, bool blacklist,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        var targets = userIds.Select(id => new MemberMuteUpdate(id, null)).ToArray();
        return MutateAsync(async token =>
        {
            var action = blacklist ? AsukaStore.MemberModeration.RemoveAndBlacklist : AsukaStore.MemberModeration.Remove;
            var recipients = await Store.ModerateMembersAsync(groupId, operatorId, action, targets, RegisteredBotIds(), token)
                .ConfigureAwait(false);
            var removedIds = targets.Select(target => target.UserId).ToHashSet(StringComparer.Ordinal);
            foreach (var target in targets)
            {
                var change = new GroupMemberChange(groupId, target.UserId, operatorId, GroupMemberChangeReason.Administrative);
                PublishToRecipients(recipients.Where(id => id == target.UserId || !removedIds.Contains(id)),
                    new GroupMemberRemovedEvent(change), operatorId);
            }
        }, cancellationToken);
    }

    public Task SetGroupBlacklistAsync(string groupId, string operatorId, IReadOnlyList<string> userIds, bool add,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(userIds);
        var targets = userIds.Select(id => new MemberMuteUpdate(id, null)).ToArray();
        var action = add ? AsukaStore.MemberModeration.Blacklist : AsukaStore.MemberModeration.Unblacklist;
        return MutateAsync(token => Store.ModerateMembersAsync(groupId, operatorId, action, targets, [], token), cancellationToken);
    }

    public Task ResolveGroupJoinAsync(string groupId, string operatorId, string memberId, string? requestId, bool approve,
        string reason, bool blacklist, CancellationToken cancellationToken = default) => MutateAsync(async token =>
    {
        var recipients = await Store.ResolveGroupJoinAsync(groupId, operatorId, memberId, requestId, approve, reason,
            blacklist, RegisteredBotIds(), token).ConfigureAwait(false);
        if (approve)
        {
            var change = new GroupMemberChange(groupId, memberId, operatorId, GroupMemberChangeReason.Administrative);
            PublishToRecipients(recipients, new GroupMemberAddedEvent(change), operatorId);
        }
    }, cancellationToken);
}
