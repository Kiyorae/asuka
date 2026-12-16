using Asuka.Core;

namespace Asuka.Tests.Core;

[TestClass]
public sealed class GroupMemberManagementTests
{
    private const string GroupId = "500";
    private const string Owner = "101";
    private const string Member = "102";
    private const string Candidate = "103";
    private const string Outsider = "104";

    [TestMethod]
    public async Task NativeAddAndAdminActionsPersistAndEmitOnlyActualChanges()
    {
        var directory = Directory.CreateTempSubdirectory("asuka-member-roles-");
        var path = Path.Combine(directory.FullName, "data.sqlite3");
        try
        {
            GroupMember joined;
            await using (var store = new AsukaStore(path))
            await using (var platform = new PlatformService(store))
            {
                await SeedAsync(platform);
                platform.RegisterBot(Candidate);
                platform.RegisterBot(Outsider);
                var events = CollectEventsAsync(platform);

                joined = await platform.AddMemberAsync(GroupId, Candidate, Member, GroupMemberChangeReason.Administrative);
                Assert.AreEqual(GroupRole.Member, joined.Role);
                var denied = await Assert.ThrowsExactlyAsync<PlatformException>(
                    () => platform.SetAdminAsync(GroupId, Candidate, Member, true));
                Assert.AreEqual(PlatformError.NotPermitted, denied.Error);
                await platform.SetAdminAsync(GroupId, Candidate, Owner, true);
                await platform.SetAdminAsync(GroupId, Candidate, Owner, true);
                var duplicate = await Assert.ThrowsExactlyAsync<PlatformException>(
                    () => platform.AddMemberAsync(GroupId, Candidate, Member));
                Assert.AreEqual(PlatformError.AlreadyExists, duplicate.Error);
                await platform.DisposeAsync();

                var received = await events;
                Assert.HasCount(2, received);
                Assert.IsTrue(received.All(e => e.SelfId == Candidate));
                Assert.AreEqual(new GroupMemberAddedEvent(new GroupMemberChange(GroupId, Candidate, Member,
                    GroupMemberChangeReason.Administrative)), received[0].Payload);
                Assert.AreEqual(new GroupAdminChangedEvent(new GroupAdminChange(GroupId, Candidate, Owner, true)), received[1].Payload);
            }

            await using var reopened = new AsukaStore(path);
            await using var service = new PlatformService(reopened);
            var roster = await reopened.GetMemberRosterAsync(GroupId);
            Assert.AreEqual(joined with { Role = GroupRole.Admin }, roster.Single(m => m.User.Id == Candidate).Member);
            var history = (await service.GetGroupNotificationsAsync(Candidate)).Notifications.Single();
            Assert.AreEqual(GroupNotificationKind.AdminChange, history.Kind);
            Assert.IsNotNull(history.IsSet);
            Assert.IsTrue(history.IsSet.Value);
            Assert.IsEmpty((await service.GetGroupNotificationsAsync(Outsider)).Notifications);

            service.RegisterBot(Candidate);
            var revokeEvents = CollectEventsAsync(service);
            await service.SetAdminAsync(GroupId, Candidate, Owner, false);
            await service.SetAdminAsync(GroupId, Candidate, Owner, false);
            await service.DisposeAsync();
            Assert.AreEqual(new GroupAdminChangedEvent(new GroupAdminChange(GroupId, Candidate, Owner, false)),
                (await revokeEvents).Single().Payload);
            Assert.AreEqual(joined, await reopened.GetMemberAsync(GroupId, Candidate));
        }
        finally { directory.Delete(recursive: true); }
    }

    [TestMethod]
    [DataRow("999", Candidate, Member, PlatformError.GroupNotFound)]
    [DataRow(GroupId, "999", Member, PlatformError.UserNotFound)]
    [DataRow(GroupId, Candidate, Outsider, PlatformError.NotAMember)]
    public async Task InvalidDirectAddDoesNotWriteOrEmit(string groupId, string userId, string operatorId, PlatformError error)
    {
        await using var store = new AsukaStore();
        await using var platform = new PlatformService(store);
        await SeedAsync(platform);
        platform.RegisterBot(Owner);
        var events = CollectEventsAsync(platform);

        var denied = await Assert.ThrowsExactlyAsync<PlatformException>(() => platform.AddMemberAsync(groupId, userId, operatorId));
        Assert.AreEqual(error, denied.Error);
        Assert.AreEqual(2, await store.GetMemberCountAsync(GroupId));
        await platform.DisposeAsync();
        Assert.IsEmpty(await events);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BotRegisteredByACommitObserverDoesNotReceiveThePriorMutation(bool changeRole)
    {
        await using var store = new AsukaStore();
        await using var platform = new PlatformService(store);
        await SeedAsync(platform);
        if (changeRole) await platform.AddMemberAsync(GroupId, Candidate);
        platform.RegisterBot(Candidate);
        var events = CollectEventsAsync(platform);
        store.Changed += (_, _) => platform.RegisterBot(Member);

        if (changeRole)
            await platform.SetAdminAsync(GroupId, Candidate, Owner, true);
        else
            await platform.AddMemberAsync(GroupId, Candidate, Owner, GroupMemberChangeReason.Invited);

        await platform.DisposeAsync();
        var received = (await events).Single();
        Assert.AreEqual(Candidate, received.SelfId);
        if (changeRole)
        {
            Assert.IsEmpty((await store.GetGroupNotificationPageAsync(Member)).Notifications);
            Assert.HasCount(1, (await store.GetGroupNotificationPageAsync(Candidate)).Notifications);
        }
        else
        {
            Assert.AreEqual(new GroupMemberAddedEvent(new GroupMemberChange(GroupId, Candidate, Owner,
                GroupMemberChangeReason.Invited, Owner)), received.Payload);
        }
    }

    [TestMethod]
    public async Task IndependentServicesCompetingForTheLastSlotAdmitOneMember()
    {
        var directory = Directory.CreateTempSubdirectory("asuka-member-capacity-");
        var path = Path.Combine(directory.FullName, "data.sqlite3");
        try
        {
            await using var firstStore = new AsukaStore(path);
            await using var secondStore = new AsukaStore(path);
            await using var first = new PlatformService(firstStore);
            await using var second = new PlatformService(secondStore);
            await SeedAsync(first);
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<PlatformError?> TryAddAsync(PlatformService platform, string userId)
            {
                await start.Task;
                try
                {
                    await platform.AddMemberAsync(GroupId, userId, Member);
                    return null;
                }
                catch (PlatformException error) { return error.Error; }
            }

            var attempts = Task.WhenAll(TryAddAsync(first, Candidate), TryAddAsync(second, Outsider));
            start.SetResult();
            CollectionAssert.AreEquivalent(new PlatformError?[] { null, PlatformError.NotPermitted }, await attempts);
            Assert.AreEqual(3, await firstStore.GetMemberCountAsync(GroupId));
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task SeedAsync(PlatformService platform)
    {
        foreach (var id in new[] { Owner, Member, Candidate, Outsider })
            await platform.SaveUserAsync(new User(id, id));
        await platform.CreateGroupAsync(new Group("Group", GroupId, maxMemberCount: 3), Owner);
        await platform.AddMemberAsync(GroupId, Member);
    }

    private static async Task<List<DomainEvent>> CollectEventsAsync(PlatformService platform)
    {
        var events = new List<DomainEvent>();
        await foreach (var evt in platform.Events()) events.Add(evt);
        return events;
    }
}
