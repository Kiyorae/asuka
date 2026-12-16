using Asuka.Core;
using Asuka.Protocols;

namespace Asuka.App;

public sealed record GroupManagementPolicy(
    ProtocolCapabilities Capabilities,
    GroupMember? Actor,
    GroupMember? Target)
{
    public bool IsSelf => Actor is not null && Target?.UserId == Actor.UserId;
    private bool HasAuthority => Actor is not null && Target is not null
        && Actor.Role > GroupRole.Member && Actor.Role > Target.Role;

    public bool CanRename => Actor is { Role: > GroupRole.Member };
    public bool CanSetWholeMute => Capabilities.MemberModeration && CanRename;
    public bool CanSetAnonymous => Capabilities.AnonymousMessages && CanRename;
    public bool CanEditCard => Capabilities.MemberProfiles && (IsSelf || HasAuthority);
    public bool CanEditTitle => Capabilities.MemberProfiles && Actor?.Role == GroupRole.Owner && Target is not null;
    public bool CanManageAdmin => Capabilities.MemberModeration && Actor?.Role == GroupRole.Owner
        && Target is not null && Target.Role != GroupRole.Owner;
    public bool CanMute => Capabilities.MemberModeration && HasAuthority;
    public bool CanRemove => IsSelf ? Actor!.Role != GroupRole.Owner : HasAuthority;
    public bool CanNudge => Capabilities.SupportsNudges(ChatScene.Group) && Actor is not null && Target is not null;

    public GroupProfileChanges GetProfileChanges(string card, string title) => new(
        CanEditCard && Target!.Card != card ? card : null,
        CanEditTitle && Target!.Title != title ? title : null);
}

internal sealed record GroupManagementRoster(Group Group, IReadOnlyList<MemberRosterItem> Members,
    GroupMember? Actor, IReadOnlyList<User> Candidates)
{
    public bool HasRoom => Members.Count < Group.MaxMemberCount;
    public bool CanAddMember => Actor is not null && HasRoom;

    public static async Task<GroupManagementRoster> LoadAsync(AsukaStore store, string groupId, string actorId,
        CancellationToken cancellationToken = default)
    {
        var group = await store.GetGroupAsync(groupId, cancellationToken)
            ?? throw new InvalidOperationException("This group no longer exists.");
        var members = await store.GetMemberRosterAsync(groupId, cancellationToken);
        var users = await store.GetAllUsersAsync(cancellationToken);
        var memberIds = members.Select(item => item.Member.UserId).ToHashSet(StringComparer.Ordinal);
        return new(group, members, members.FirstOrDefault(item => item.Member.UserId == actorId)?.Member,
            users.Where(user => !memberIds.Contains(user.Id)).ToList());
    }
}

public sealed record GroupProfileChanges(string? Card, string? Title)
{
    public bool HasChanges => Card is not null || Title is not null;
}
