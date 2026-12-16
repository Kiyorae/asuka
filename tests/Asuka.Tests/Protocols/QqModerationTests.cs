using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Asuka.Core;
using Asuka.Protocols;
using Asuka.Tests.Core;
using Microsoft.Data.Sqlite;

namespace Asuka.Tests.Protocols;

[TestClass]
public sealed class QqModerationTests
{
    private const string Group = "studio";
    private const string Bot = "bot";
    private const string Prefix = "/v2/groups/studio/";
    private static readonly string[] RemovalTargets = ["member", "1001"];
    private static readonly string[] SortedTargets = ["1001", "member"];
    private static readonly string[] BlacklistTargets = ["applicant", "member"];

    [TestMethod]
    public async Task JoinPagesAndDecisionsUseAccountGroupApplicantAndPendingId()
    {
        await using var host = new Host();
        await host.StartAsync();
        var store = host.Store;
        foreach (var request in new[]
        {
            new PendingRequest(RequestKind.GroupJoin, "applicant", Bot, Group, id: "b", flag: "shared"),
            new PendingRequest(RequestKind.GroupJoin, "next", Bot, Group, id: "a"),
            new PendingRequest(RequestKind.GroupJoin, "applicant", "admin", Group, id: "c", flag: "shared"),
            new PendingRequest(RequestKind.GroupJoin, "applicant", Bot, "other", id: "d", flag: "shared"),
            new PendingRequest(RequestKind.GroupInvitedJoin, "member", Bot, Group, id: "e", targetUserId: "applicant"),
            new PendingRequest(RequestKind.GroupJoin, "next", Bot, Group, id: "f", resolution: RequestResolution.Ignored),
        }) await store.SaveAsync(request);
        host.Platform.RegisterBot("next");
        var first = await host.GetAsync("join_request_list?limit=1");
        Assert.AreEqual("a", (string?)first["next_cursor"]);
        Assert.AreEqual("next", (string?)first["list"]![0]!["member_openid"]);
        Assert.IsTrue((bool)first["list"]![0]!["bot"]!);
        var second = await host.GetAsync("join_request_list?limit=1&cursor=a");
        Assert.AreEqual("", (string?)second["next_cursor"]);
        Assert.AreEqual("b", (string?)second["list"]![0]!["join_request_id"]);
        Assert.AreEqual("self_apply", (string?)second["list"]![0]!["apply_source"]);
        await host.GetAsync("join_request_list?limit=101", HttpStatusCode.BadRequest);
        const string path = "approval_join_request/applicant";
        foreach (var id in new[] { "a", "c", "d", "e", "f" })
            await host.PostAsync(path, new { op = "approve", join_request_id = id }, HttpStatusCode.NotFound);
        await host.PostAsync(path, new { op = "approve", join_request_id = 42 }, HttpStatusCode.BadRequest);
        await host.PostAsync(path, new { op = "approve", add_to_member_blacklist = true }, HttpStatusCode.BadRequest);
        await store.SaveAsync(new GroupMember(Group, Bot, role: GroupRole.Member));
        await host.GetAsync("join_request_list", HttpStatusCode.Forbidden);
        await host.PostAsync(path, new { op = "approve" }, HttpStatusCode.Forbidden);
        await store.SaveAsync(new GroupMember(Group, Bot, role: GroupRole.Admin));
        host.Platform.RegisterBot("admin");
        var events = CollectAsync(host.Platform);
        var attempts = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ =>
            host.PostStatusAsync(path, new { op = "approve", join_request_id = "b" })));
        CollectionAssert.AreEquivalent(new[] { HttpStatusCode.NoContent, HttpStatusCode.NotFound }, attempts);
        Assert.AreEqual(RequestResolution.Accepted, (await store.GetRequestAsync("b"))!.Resolution);
        Assert.AreEqual(Bot, (await store.GetRequestAsync("b"))!.ResolvedBy);
        foreach (var id in new[] { "c", "d", "e" }) Assert.IsNull((await store.GetRequestAsync(id))!.Resolution);
        Assert.IsNotNull(await store.GetMemberAsync(Group, "applicant"));
        await host.PostAsync("approval_join_request/next", new { op = "decline", reject_reason = "declined" }, HttpStatusCode.NoContent);
        Assert.AreEqual(RequestResolution.Rejected("declined"), (await store.GetRequestAsync("a"))!.Resolution);
        Assert.IsEmpty((await host.GetAsync("join_request_list"))["list"]!.AsArray());
        await host.Platform.DisposeAsync();
        var added = (await events).Single();
        Assert.AreEqual("admin", added.SelfId);
        Assert.AreEqual(new GroupMemberAddedEvent(new GroupMemberChange(Group, "applicant", Bot, GroupMemberChangeReason.Administrative)),
            added.Payload);
    }

    [TestMethod]
    public async Task BatchRemovalCommitsKickHistoryBlacklistAndScopedEventsTogether()
    {
        await using var host = new Host();
        await host.StartAsync();
        var events = CollectAsync(host.Platform);
        host.Platform.RegisterBot("member");
        host.Platform.RegisterBot("1001");
        host.Platform.RegisterBot("admin");
        host.Platform.RegisterBot("foreign");
        var store = host.Store;
        await store.SaveAsync(new GroupMember(Group, Bot, role: GroupRole.Admin));
        foreach (var (last, status) in new[]
        {
            ("admin", HttpStatusCode.Forbidden), (Bot, HttpStatusCode.Forbidden),
            ("member", HttpStatusCode.BadRequest), ("foreign", HttpStatusCode.NotFound),
        })
        {
            await host.PostAsync("batch_remove_members", new { member_openids = new[] { "member", last }, add_to_member_blacklist = true }, status);
            Assert.IsNotNull(await store.GetMemberAsync(Group, "member"));
            Assert.IsEmpty((await store.GetGroupNotificationPageAsync("member")).Notifications);
            Assert.IsEmpty((await host.GetAsync("member_blacklist"))["users"]!.AsArray());
        }
        var response = await host.PostAsync("batch_remove_members", new { member_openids = RemovalTargets, add_to_member_blacklist = true });
        Assert.IsEmpty(response["add_to_member_blacklist_fail_openids"]!.AsArray());
        var first = await host.GetAsync("member_blacklist?limit=1");
        Assert.AreEqual("1001", (string?)first["next_cursor"]);
        var lastPage = await host.GetAsync("member_blacklist?limit=1&cursor=1001");
        Assert.AreEqual("member", (string?)lastPage["users"]![0]!["member_openid"]);
        Assert.IsTrue((bool)lastPage["users"]![0]!["bot"]!);
        Assert.IsFalse(lastPage.AsObject().ContainsKey("next_cursor"));
        await host.Platform.DisposeAsync();
        var received = await events;
        Assert.HasCount(4, received);
        foreach (var id in new[] { "member", "1001" })
        {
            Assert.IsNull(await store.GetMemberAsync(Group, id));
            var departure = new GroupMemberRemovedEvent(new GroupMemberChange(Group, id, Bot, GroupMemberChangeReason.Administrative));
            CollectionAssert.AreEquivalent(new[] { id, "admin" },
                received.Where(e => e.Payload == departure).Select(e => e.SelfId).ToArray());
        }
        var history = (await store.GetGroupNotificationPageAsync("member")).Notifications;
        Assert.HasCount(1, history);
        Assert.IsTrue(history.All(h => h.Kind == GroupNotificationKind.Kick && h.OperatorId == Bot));
        Assert.IsEmpty((await store.GetGroupNotificationPageAsync("foreign")).Notifications);
    }

    [TestMethod]
    public async Task MuteBatchEnforcesHierarchyExpiryAndSendPermissions()
    {
        await using var host = new Host();
        await host.StartAsync();
        var store = host.Store;
        var platform = host.Platform;
        await store.SaveAsync(new GroupMember(Group, Bot, role: GroupRole.Admin));
        await store.SaveAsync(new GroupMember(Group, "1001", mutedUntil: DateTimeOffset.UtcNow.AddSeconds(-1)));
        Assert.IsEmpty((await host.GetAsync("restrict_chat_setting"))["members"]!.AsArray());
        await platform.SetWholeMuteAsync(Group, Bot, true);
        Assert.AreEqual("always", (string?)(await host.GetAsync("restrict_chat_setting"))["global_rule"]!["mode"]);
        await platform.SetWholeMuteAsync(Group, Bot, false);
        var end = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 300);
        var first = new { op = "add", member_openid = "member", mute_expire_at = end.ToUnixTimeSeconds() };
        const string path = "restrict_chat_setting";
        platform.RegisterBot("admin");
        platform.RegisterBot("foreign");
        var events = CollectAsync(platform);
        foreach (var (target, status) in new[]
        {
            ("admin", HttpStatusCode.Forbidden), (Bot, HttpStatusCode.Forbidden),
            ("member", HttpStatusCode.BadRequest), ("missing", HttpStatusCode.NotFound),
        })
            await host.PostAsync(path, new { members = new object[] { first, new { op = "del", member_openid = target } } }, status);
        foreach (var expiry in new object[] { 0, "None", "tomorrow", 253402300800M, false })
            await host.PostAsync(path, new { members = new object[] { first, new { op = "update", member_openid = "1001", mute_expire_at = expiry } } }, HttpStatusCode.BadRequest);
        Assert.IsFalse((await store.GetMemberAsync(Group, "member"))!.IsMuted);
        var second = new { op = "update", member_openid = "1001", mute_expire_at = end.ToString("O", System.Globalization.CultureInfo.InvariantCulture) };
        await host.PostAsync(path, new { members = new object[] { first, second } }, HttpStatusCode.NoContent);
        var setting = await host.GetAsync(path);
        Assert.AreEqual("none", (string?)setting["global_rule"]!["mode"]);
        CollectionAssert.AreEqual(SortedTargets, setting["members"]!.AsArray().Select(m => (string)m!["member_openid"]!).ToArray());
        Assert.AreEqual(end, (await store.GetMemberAsync(Group, "1001"))!.MutedUntil);
        var denied = await Assert.ThrowsExactlyAsync<PlatformException>(() =>
            platform.SendMessageAsync(ChatScene.Group, Group, "member", Bot, [new TextSegment("muted")]));
        Assert.AreEqual(PlatformError.Muted, denied.Error);
        await host.PostAsync(path, new { members = new[] { new { op = "del", member_openid = "member" } } }, HttpStatusCode.NoContent);
        Assert.IsNull((await store.GetMemberAsync(Group, "member"))!.MutedUntil);
        await platform.DisposeAsync();
        var received = await events;
        Assert.HasCount(3, received);
        Assert.IsTrue(received.All(e => e.SelfId == "admin" && e.Payload is GroupMutedEvent { Mute.OperatorId: Bot, Mute.GroupId: Group }));
        var mutes = received.Select(e => ((GroupMutedEvent)e.Payload).Mute).ToArray();
        Assert.IsTrue(mutes[0].Muted && mutes[0].Duration > TimeSpan.Zero);
        Assert.AreEqual("member", mutes[0].UserId);
        Assert.AreEqual("1001", mutes[1].UserId);
        Assert.IsFalse(mutes[2].Muted);
    }

    [TestMethod]
    public async Task BlacklistGuardsExistingAndFutureAdmissionsAcrossReopen()
    {
        var directory = Directory.CreateTempSubdirectory("asuka-qq-blacklist-");
        var path = Path.Combine(directory.FullName, "workspace.db");
        try
        {
            PendingRequest invitation, invitedJoin, join;
            await using (var host = new Host(path))
            {
                await host.StartAsync();
                var platform = host.Platform;
                invitation = await platform.InviteToGroupAsync(Group, "member", "applicant");
                invitedJoin = await platform.RequestInvitedJoinGroupAsync(Group, "member", "applicant", Bot);
                join = await platform.RequestJoinGroupAsync(Group, "applicant", Bot);
                await platform.RequestJoinGroupAsync(Group, "next", Bot);
                await host.PostAsync("approval_join_request/next", new { op = "decline", add_to_member_blacklist = true }, HttpStatusCode.NoContent);
                await host.PostAsync("member_blacklist", new { op = "add", member_openids = BlacklistTargets });
                Assert.IsNotNull(await host.Store.GetMemberAsync(Group, "member"));
                await host.PostAsync("approval_join_request/applicant", new { op = "approve" }, HttpStatusCode.Forbidden);
                await host.PostAsync("member_blacklist", new { op = "del", member_openids = new[] { "member", Bot } }, HttpStatusCode.Forbidden);
            }
            await using var reopened = new AsukaStore(path);
            await using var service = new PlatformService(reopened);
            Assert.HasCount(3, await reopened.GetGroupBlacklistAsync(Group, Bot, "", 100));
            foreach (var request in new[] { invitation, invitedJoin, join })
            {
                await AssertBlockedAsync(() => service.ResolveRequestAsync(request.Flag, true, expectedSelfId: request.SelfId, expectedRequestId: request.Id));
                Assert.IsNull((await reopened.GetRequestAsync(request.Id))!.Resolution);
            }
            await AssertBlockedAsync(() => service.AddMemberAsync(Group, "applicant", Bot));
            await AssertBlockedAsync(() => reopened.SaveAsync(new GroupMember(Group, "applicant")));
            await AssertBlockedAsync(() => service.RequestJoinGroupAsync(Group, "applicant", Bot));
            await AssertBlockedAsync(() => service.InviteToGroupAsync(Group, "member", "applicant"));
            await AssertBlockedAsync(() => service.RequestInvitedJoinGroupAsync(Group, "member", "applicant", Bot));
            await service.AddMemberAsync("other", "applicant", Bot);
            await service.SetGroupBlacklistAsync(Group, Bot, ["applicant"], false);
            await service.ResolveRequestAsync(invitedJoin.Flag, true, expectedSelfId: Bot, expectedRequestId: invitedJoin.Id);
            Assert.IsNotNull(await reopened.GetMemberAsync(Group, "applicant"));
        }
        finally { directory.Delete(recursive: true); }
    }

    [TestMethod]
    public async Task SavedVersionTwelveWorkspaceMigratesAndModerationRollsBackALateStorageFailure()
    {
        var directory = Directory.CreateTempSubdirectory("asuka-qq-v12-");
        var path = Path.Combine(directory.FullName, "old.db");
        var connectionString = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false }.ToString();
        try
        {
            using (var db = new SqliteConnection(connectionString))
            {
                db.Open();
                VersionElevenStoreSchema.Create(db);
                using var seed = db.CreateCommand();
                seed.CommandText = """
                    ALTER TABLE groups ADD COLUMN anonymous_enabled INTEGER NOT NULL DEFAULT 0 CHECK(anonymous_enabled IN (0,1));
                    ALTER TABLE messages ADD COLUMN anonymous_id INTEGER NULL;
                    ALTER TABLE messages ADD COLUMN anonymous_name TEXT NULL;
                    ALTER TABLE messages ADD COLUMN anonymous_flag TEXT NULL;
                    CREATE TABLE group_anonymous_identities (
                        group_id TEXT NOT NULL, sender_id TEXT NOT NULL, anonymous_id INTEGER NOT NULL UNIQUE CHECK(anonymous_id > 0),
                        name TEXT NOT NULL, flag TEXT NOT NULL UNIQUE, muted_until INTEGER NULL, PRIMARY KEY(group_id,sender_id),
                        FOREIGN KEY(group_id,sender_id) REFERENCES group_members(group_id,user_id) ON DELETE CASCADE);
                    INSERT INTO groups VALUES('studio','Legacy',NULL,'',0,20,1,0,1);
                    INSERT INTO users VALUES('bot','Bot','',NULL,'unknown',NULL,'',0),
                        ('member','Member','',NULL,'unknown',NULL,'',0),('1001','Other','',NULL,'unknown',NULL,'',0);
                    INSERT INTO group_members VALUES('studio','bot','','owner','',0,NULL,NULL),
                        ('studio','member','legacy card','member','',0,NULL,NULL),('studio','1001','','member','',0,NULL,NULL);
                    INSERT INTO group_anonymous_identities VALUES('studio','member',17,'mask','legacy',NULL);
                    PRAGMA user_version=12;
                    """;
                seed.ExecuteNonQuery();
            }
            await using var store = new AsukaStore(path);
            await using var platform = new PlatformService(store);
            Assert.IsTrue((await store.GetGroupAsync(Group))!.WholeMuted);
            Assert.AreEqual("legacy card", (await store.GetMemberAsync(Group, "member"))!.Card);
            using var connection = new SqliteConnection(connectionString);
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA user_version;";
            Assert.AreEqual((long)AsukaStore.CurrentSchemaVersion, command.ExecuteScalar());
            command.CommandText = """
                CREATE TRIGGER fail_second_history BEFORE INSERT ON group_notification_history WHEN NEW.target_user_id='1001'
                BEGIN SELECT RAISE(ABORT, 'simulated history failure'); END;
                """;
            command.ExecuteNonQuery();
            platform.RegisterBot("member");
            platform.RegisterBot("1001");
            var events = CollectAsync(platform);
            await Assert.ThrowsExactlyAsync<SqliteException>(() => platform.RemoveGroupMembersAsync(Group, Bot, RemovalTargets, true));
            Assert.AreEqual(3, await store.GetMemberCountAsync(Group));
            Assert.IsEmpty(await store.GetGroupBlacklistAsync(Group, Bot, "", 20));
            Assert.IsEmpty((await store.GetGroupNotificationPageAsync("member")).Notifications);
            command.CommandText = "SELECT flag FROM group_anonymous_identities WHERE anonymous_id=17;";
            Assert.AreEqual("legacy", command.ExecuteScalar());
            command.CommandText = "DROP TRIGGER fail_second_history;";
            command.ExecuteNonQuery();
            await platform.RemoveGroupMembersAsync(Group, Bot, RemovalTargets, true);
            await platform.DisposeAsync();
            Assert.HasCount(2, await events);
            Assert.HasCount(2, await store.GetGroupBlacklistAsync(Group, Bot, "", 20));
            Assert.HasCount(1, (await store.GetGroupNotificationPageAsync("member")).Notifications);
            Assert.HasCount(1, (await store.GetGroupNotificationPageAsync("1001")).Notifications);
        }
        finally { directory.Delete(recursive: true); }
    }

    private static async Task AssertBlockedAsync(Func<Task> action)
    {
        var error = await Assert.ThrowsExactlyAsync<PlatformException>(action);
        Assert.AreEqual(PlatformError.NotPermitted, error.Error);
        StringAssert.Contains(error.Message, "blacklist");
    }

    private static async Task<List<DomainEvent>> CollectAsync(PlatformService platform)
    {
        var events = new List<DomainEvent>();
        await foreach (var item in platform.Events()) events.Add(item);
        return events;
    }

    private sealed class Host(string? path = null) : IAsyncDisposable
    {
        public AsukaStore Store { get; } = new(path);
        public PlatformService Platform { get; private set; } = null!;
        private ProtocolSession _session = null!;
        private readonly HttpClient _client = new();

        public async Task StartAsync()
        {
            Platform = new PlatformService(Store);
            foreach (var id in new[] { Bot, "member", "1001", "admin", "foreign", "applicant", "next" })
                await Store.SaveAsync(new User(id, id));
            await Platform.CreateGroupAsync(new Group(Group, Group), Bot);
            await Platform.CreateGroupAsync(new Group("Other", "other"), Bot);
            foreach (var id in new[] { "member", "1001", "admin" }) await Platform.AddMemberAsync(Group, id);
            await Platform.SetAdminAsync(Group, "admin", Bot, true);
            Platform.RegisterBot(Bot);
            var settings = new ConnectionSettings
            {
                Port = ProtocolTestFixture.ReserveEphemeralPort(),
                ApplicationId = "app",
                AccessToken = "secret",
                Transport = TransportMode.BotApiService,
            };
            _session = new ProtocolSession(new QqOfficialBotProtocol(Bot, Platform, settings), Platform, settings);
            await _session.StartAsync();
            _client.BaseAddress = new Uri($"http://127.0.0.1:{settings.Port}");
            using var login = await _client.PostAsJsonAsync("/app/getAppAccessToken", new { appId = "app", clientSecret = "secret" });
            login.EnsureSuccessStatusCode();
            var body = await login.Content.ReadFromJsonAsync<JsonObject>();
            _client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("QQBot", (string)body!["access_token"]!);
        }

        public async Task<HttpStatusCode> PostStatusAsync(string path, object body)
        {
            using var response = await _client.PostAsJsonAsync(Prefix + path, body);
            return response.StatusCode;
        }

        public Task<JsonNode> PostAsync(string path, object body, HttpStatusCode status = HttpStatusCode.OK) =>
            ReadAsync(_client.PostAsJsonAsync(Prefix + path, body), status);

        public Task<JsonNode> GetAsync(string path, HttpStatusCode status = HttpStatusCode.OK) =>
            ReadAsync(_client.GetAsync(Prefix + path), status);

        private static async Task<JsonNode> ReadAsync(Task<HttpResponseMessage> call, HttpStatusCode status)
        {
            using var response = await call;
            var text = await response.Content.ReadAsStringAsync();
            Assert.AreEqual(status, response.StatusCode, $"{response.RequestMessage?.RequestUri}: {text}");
            return text.Length == 0 ? new JsonObject() : JsonNode.Parse(text)!;
        }

        public async ValueTask DisposeAsync()
        {
            _client.Dispose();
            if (_session is not null) await _session.DisposeAsync();
            if (Platform is not null) await Platform.DisposeAsync();
            await Store.DisposeAsync();
        }
    }
}
