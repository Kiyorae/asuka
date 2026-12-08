using Asuka.Core;

namespace Asuka.Tests.Core;

[TestClass]
public sealed class TimedWholeMuteTests
{
    [TestMethod]
    public async Task PersistedMuteExpiresForBothSnapshotAndTransactionalMessageChecks()
    {
        var folder = Directory.CreateTempSubdirectory("asuka-timed-whole-mute-");
        var path = Path.Combine(folder.FullName, "group.db");
        try
        {
            DateTimeOffset until;
            await using (var store = new AsukaStore(path))
            await using (var platform = new PlatformService(store))
            {
                await store.SaveAsync(new User("Bot", id: "bot"));
                await store.SaveAsync(new User("Member", id: "member"));
                await store.SaveAsync(new Group("Group", id: "group", anonymousEnabled: true));
                await store.SaveAsync(new GroupMember("group", "bot", role: GroupRole.Admin));
                await store.SaveAsync(new GroupMember("group", "member"));
                until = DateTimeOffset.UtcNow.AddSeconds(3);
                await platform.SetWholeMuteUntilAsync("group", "bot", until);
                await platform.SetGroupNameAsync("group", "bot", "Renamed");
            }
            await using var reopened = new AsukaStore(path);
            await using var service = new PlatformService(reopened);
            var group = (await reopened.GetGroupsContainingAsync("bot")).Single();
            Assert.AreEqual(until, group.WholeMutedUntil);
            Assert.IsTrue(group.WholeMuted);
            var blocked = await Assert.ThrowsExactlyAsync<PlatformException>(() => SendAsync("member"));
            Assert.AreEqual(PlatformError.WholeGroupMuted, blocked.Error);
            var anonymous = new Message(ChatScene.Group, "group", "member", "bot",
                [new AnonymousSegment(), new TextSegment("anonymous")], MessageDirection.Outgoing);
            var blockedAnonymous = await Assert.ThrowsExactlyAsync<PlatformException>(() => reopened.AppendLiveMessageAsync(anonymous));
            Assert.AreEqual(PlatformError.WholeGroupMuted, blockedAnonymous.Error);
            await SendAsync("bot");

            var remaining = until - DateTimeOffset.UtcNow;
            if (remaining > TimeSpan.Zero) await Task.Delay(remaining + TimeSpan.FromMilliseconds(50));
            Assert.IsFalse(group.WholeMuted);
            await using (var afterExpiry = new AsukaStore(path))
                Assert.IsFalse((await afterExpiry.GetAllGroupsAsync()).Single().WholeMuted);
            await SendAsync("member");
            Assert.IsNotNull((await reopened.AppendLiveMessageAsync(anonymous)).Anonymous);

            await service.SetWholeMuteUntilAsync("group", "bot", DateTimeOffset.UtcNow.AddDays(1));
            await service.SetWholeMuteAsync("group", "bot", true);
            var indefinite = (await reopened.GetGroupAsync("group"))!;
            Assert.IsTrue(indefinite.WholeMuted);
            Assert.IsNull(indefinite.WholeMutedUntil);
            await service.SetWholeMuteAsync("group", "bot", false);
            await SendAsync("member");

            Task<Message> SendAsync(string sender) => service.SendMessageAsync(ChatScene.Group, "group", sender, "bot", [new TextSegment("normal")]);
        }
        finally { folder.Delete(recursive: true); }
    }
}
