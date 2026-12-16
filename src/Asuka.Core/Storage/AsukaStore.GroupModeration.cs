using Microsoft.Data.Sqlite;

namespace Asuka.Core;

public sealed partial class AsukaStore
{
    private void ApplyVersion13()
    {
        using var transaction = _connection.BeginTransaction(deferred: false);
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA user_version;";
        if (Convert.ToInt32(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture) >= 13) return;
        command.CommandText = """
            ALTER TABLE groups ADD COLUMN whole_muted_until INTEGER NULL;
            CREATE TABLE group_member_blacklist (
                group_id TEXT NOT NULL REFERENCES groups(id) ON DELETE CASCADE,
                user_id TEXT NOT NULL REFERENCES users(id) ON DELETE CASCADE,
                banned_at INTEGER NOT NULL,
                PRIMARY KEY(group_id, user_id)
            );
            CREATE INDEX ix_pending_group_join_page ON pending_requests(self_id, group_id, id)
                WHERE kind='groupJoin' AND resolution_state IS NULL;
            PRAGMA user_version=13;
            """;
        command.ExecuteNonQuery();
        transaction.Commit();
    }

    private static PlatformException AdmissionDenied() =>
        new(PlatformError.NotPermitted, "This user is on the group's blacklist");

    private async Task RequireGroupAdmissionAsync(string groupId, string userId, SqliteTransaction transaction, CancellationToken token)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT 1 FROM group_member_blacklist WHERE group_id=$group AND user_id=$user;";
        Add(command, "$group", groupId);
        Add(command, "$user", userId);
        if (await command.ExecuteScalarAsync(token).ConfigureAwait(false) is not null) throw AdmissionDenied();
    }

    private async Task<GroupRole> ModeratorRoleAsync(string groupId, string actorId, SqliteTransaction transaction, CancellationToken token)
    {
        var role = await ReadNotificationMemberRoleAsync(groupId, actorId, transaction, token).ConfigureAwait(false);
        if (role is not (GroupRole.Admin or GroupRole.Owner))
            throw new PlatformException(PlatformError.NotPermitted, "Group moderator privileges are required");
        return role.Value;
    }

    private async Task CheckModerationTargetAsync(string groupId, string userId, GroupRole moderatorRole, bool memberRequired,
        SqliteTransaction transaction, CancellationToken token)
    {
        var role = await ReadNotificationMemberRoleAsync(groupId, userId, transaction, token).ConfigureAwait(false);
        if (role >= moderatorRole)
            throw new PlatformException(PlatformError.NotPermitted, "Cannot moderate a member with an equal or higher role");
        if (role is null && (memberRequired || !await ExistsAsync("users", userId, token, transaction).ConfigureAwait(false)))
            throw new PlatformException(PlatformError.UserNotFound, $"Moderation target not found: {userId}");
    }

    internal enum MemberModeration { NativeMute, Mute, Remove, RemoveAndBlacklist, Blacklist, Unblacklist }

    internal Task<IReadOnlyList<string>> ModerateMembersAsync(string groupId, string actorId, MemberModeration action,
        MemberMuteUpdate[] targets, IReadOnlyCollection<string> botIds, CancellationToken cancellationToken)
    {
        var removing = action is MemberModeration.Remove or MemberModeration.RemoveAndBlacklist;
        var muting = action is MemberModeration.NativeMute or MemberModeration.Mute;
        var changes = removing ? StoreChangeKind.Members | StoreChangeKind.Notifications | StoreChangeKind.Conversations
            : muting ? StoreChangeKind.Members : StoreChangeKind.Groups;
        if (action == MemberModeration.RemoveAndBlacklist) changes |= StoreChangeKind.Groups;
        return WriteAsync(async token =>
        {
            using var transaction = _connection.BeginTransaction(deferred: false);
            if (action == MemberModeration.NativeMute)
            {
                foreach (var id in new[] { targets[0].UserId, actorId })
                    if (await ReadNotificationMemberRoleAsync(groupId, id, transaction, token).ConfigureAwait(false) is null)
                        throw new PlatformException(PlatformError.NotAMember, "Group membership is required.") { GroupId = groupId, UserId = id };
            }
            var rank = await ModeratorRoleAsync(groupId, actorId, transaction, token).ConfigureAwait(false);
            var now = DateTimeOffset.UtcNow;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (targets.Length == 0) throw new PlatformException(PlatformError.InvalidParameter, "Expected at least one target");
            if (targets.Any(target => target is null || string.IsNullOrEmpty(target.UserId) || !seen.Add(target.UserId) || (action != MemberModeration.NativeMute && target.MutedUntil <= now)))
                throw new PlatformException(PlatformError.InvalidParameter, "Invalid or duplicate moderation target");
            foreach (var target in targets)
            {
                await CheckModerationTargetAsync(groupId, target.UserId, rank, removing || muting,
                    transaction, token).ConfigureAwait(false);
            }

            var recipients = await ReadGroupBotRecipientsAsync(groupId, botIds, transaction, token).ConfigureAwait(false);
            var removedIds = removing ? targets.Select(target => target.UserId).ToHashSet(StringComparer.Ordinal) : [];
            foreach (var target in targets)
            {
                if (action is MemberModeration.Blacklist or MemberModeration.Unblacklist or MemberModeration.RemoveAndBlacklist)
                    await SetBlacklistedAsync(groupId, target.UserId, action != MemberModeration.Unblacklist, now, transaction, token)
                        .ConfigureAwait(false);
                if (!removing && !muting) continue;
                using var command = _connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = removing
                    ? "DELETE FROM group_members WHERE group_id=$group AND user_id=$user;"
                    : "UPDATE group_members SET muted_until=$until WHERE group_id=$group AND user_id=$user;";
                Add(command, "$group", groupId);
                Add(command, "$user", target.UserId);
                if (!removing) Add(command, "$until", ToTimestamp(target.MutedUntil));
                _ = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
                if (removing)
                    await AppendMembershipHistoryAsync(groupId, target.UserId, actorId, GroupNotificationKind.Kick, null,
                        recipients.Where(id => id == target.UserId || !removedIds.Contains(id)).ToArray(), transaction, token).ConfigureAwait(false);
            }
            await transaction.CommitAsync(token).ConfigureAwait(false);
            return recipients;
        }, changes, cancellationToken);
    }

    private async Task SetBlacklistedAsync(string groupId, string userId, bool add, DateTimeOffset now,
        SqliteTransaction transaction, CancellationToken token)
    {
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = add
            ? """
              INSERT INTO group_member_blacklist(group_id,user_id,banned_at) VALUES($group,$user,$time)
              ON CONFLICT(group_id,user_id) DO NOTHING;
              """
            : "DELETE FROM group_member_blacklist WHERE group_id=$group AND user_id=$user;";
        Add(command, "$group", groupId);
        Add(command, "$user", userId);
        if (add) Add(command, "$time", ToTimestamp(now));
        _ = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<(User User, DateTimeOffset BannedAt)>> GetGroupBlacklistAsync(string groupId, string actorId,
        string after, int limit, CancellationToken cancellationToken = default) => WithGateAsync(async token =>
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        using var transaction = _connection.BeginTransaction(deferred: true);
        _ = await ModeratorRoleAsync(groupId, actorId, transaction, token).ConfigureAwait(false);
        using var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT u.id,u.name,u.nickname,u.avatar,u.sex,u.age,u.sign,u.created_at,b.banned_at
            FROM group_member_blacklist b JOIN users u ON u.id=b.user_id
            WHERE b.group_id=$group AND b.user_id>$after ORDER BY b.user_id LIMIT $limit;
            """;
        Add(command, "$group", groupId);
        Add(command, "$after", after);
        Add(command, "$limit", limit);
        using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var rows = new List<(User, DateTimeOffset)>();
        while (await reader.ReadAsync(token).ConfigureAwait(false))
            rows.Add((ReadUser(reader), FromTimestamp(reader.GetInt64(8))));
        return (IReadOnlyList<(User, DateTimeOffset)>)rows;
    }, cancellationToken);

    public Task<IReadOnlyList<PendingRequest>> GetGroupJoinRequestsAsync(string groupId, string actorId, string after, int limit,
        CancellationToken cancellationToken = default) => WithGateAsync(async token =>
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        using var transaction = _connection.BeginTransaction(deferred: true);
        _ = await ModeratorRoleAsync(groupId, actorId, transaction, token).ConfigureAwait(false);
        using var command = ScopedJoinRequestCommand(groupId, actorId, transaction);
        command.CommandText += " AND id>$after ORDER BY id LIMIT $limit;";
        Add(command, "$after", after);
        Add(command, "$limit", limit);
        using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        var rows = new List<PendingRequest>();
        while (await reader.ReadAsync(token).ConfigureAwait(false)) rows.Add(ReadRequest(reader));
        return (IReadOnlyList<PendingRequest>)rows;
    }, cancellationToken);

    private SqliteCommand ScopedJoinRequestCommand(string groupId, string actorId, SqliteTransaction transaction)
    {
        var command = _connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = RequestSelect + " WHERE self_id=$actor AND group_id=$group AND kind='groupJoin' AND resolution_state IS NULL";
        Add(command, "$actor", actorId);
        Add(command, "$group", groupId);
        return command;
    }

    internal Task<IReadOnlyList<string>> ResolveGroupJoinAsync(string groupId, string actorId, string memberId, string? requestId,
        bool approve, string reason, bool blacklist, IReadOnlyCollection<string> botIds, CancellationToken cancellationToken) =>
        WriteAsync(async token =>
        {
            using var transaction = _connection.BeginTransaction(deferred: false);
            var rank = await ModeratorRoleAsync(groupId, actorId, transaction, token).ConfigureAwait(false);
            PendingRequest request;
            using (var find = ScopedJoinRequestCommand(groupId, actorId, transaction))
            {
                find.CommandText += " AND requester_id=$member AND ($id IS NULL OR id=$id) ORDER BY time DESC, notification_seq DESC LIMIT 1;";
                Add(find, "$member", memberId);
                Add(find, "$id", requestId);
                using var reader = await find.ExecuteReaderAsync(token).ConfigureAwait(false);
                if (!await reader.ReadAsync(token).ConfigureAwait(false))
                    throw new PlatformException(PlatformError.RequestNotFound, "Pending group join request not found");
                request = ReadRequest(reader);
            }
            IReadOnlyList<string> recipients = [];
            if (approve)
            {
                if (blacklist) throw new PlatformException(PlatformError.InvalidParameter, "Cannot blacklist an approved applicant");
                (_, recipients) = await InsertGroupMemberAsync(groupId, memberId, actorId, request, botIds, transaction, token)
                    .ConfigureAwait(false);
            }
            else
            {
                if (blacklist)
                {
                    await CheckModerationTargetAsync(groupId, memberId, rank, false, transaction, token).ConfigureAwait(false);
                    await SetBlacklistedAsync(groupId, memberId, true, DateTimeOffset.UtcNow, transaction, token).ConfigureAwait(false);
                }
                using var command = _connection.CreateCommand();
                command.Transaction = transaction;
                command.CommandText = "UPDATE pending_requests SET resolution_state='rejected',resolution_reason=$reason,resolved_by=$actor WHERE id=$id;";
                Add(command, "$id", request.Id);
                Add(command, "$actor", actorId);
                Add(command, "$reason", reason);
                _ = await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
            }
            await transaction.CommitAsync(token).ConfigureAwait(false);
            return recipients;
        }, StoreChangeKind.Requests | (approve ? StoreChangeKind.Members : blacklist ? StoreChangeKind.Groups : StoreChangeKind.None),
            cancellationToken);
}
