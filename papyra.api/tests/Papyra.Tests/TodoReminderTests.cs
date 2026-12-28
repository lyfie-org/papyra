using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Papyra.Api.Models;
using Papyra.Api.Storage;
using Papyra.Api.Storage.Channels;
using static Papyra.Tests.JournalEndpointsTests;

namespace Papyra.Tests;

public sealed class TodoReminderTests
{
    private sealed class RecordingSink : ITodoReminderSink
    {
        public List<(int UserId, string EventId, string Subject, string Body)> Sent { get; } = [];
        public void Send(User user, string eventId, string subject, string body) => Sent.Add((user.Id, eventId, subject, body));
        public string[] Events => Sent.Select(s => s.EventId).ToArray();
    }

    private static DateTimeOffset Utc(string iso) => DateTimeOffset.Parse(iso, null, System.Globalization.DateTimeStyles.AssumeUniversal);

    private static DueTodo Item(string text, string due, string? time = null, bool done = false, string note = "n", int index = 0) =>
        new(note, "List", index, text, done, due, time);

    private static TodoPlan Plan(DueTodo[] items, ReminderState state, string local, string today, string digest = "08:00") =>
        TodoReminderPlanner.Plan(items, state, DateTime.Parse(local), DateOnly.Parse(today), digest, Utc("2026-11-20T00:00:00Z"));

    [Fact]
    public void TheDigest_WaitsForItsTime_ThenGoesOnceADay()
    {
        var state = new ReminderState();
        var items = new[] { Item("rent", "2026-11-20"), Item("later", "2026-11-25") };
        Assert.Empty(Plan(items, state, "2026-11-20T07:59:00", "2026-11-20").Notices);
        Assert.Null(state.DigestDay);

        var morning = Plan(items, state, "2026-11-20T08:00:00", "2026-11-20");
        var notice = Assert.Single(morning.Notices);
        Assert.Equal(NotificationCatalog.TodoDueToday, notice.EventId);
        Assert.Equal("1 to-do due today", notice.Subject);
        Assert.Contains("• rent", notice.Body);
        Assert.Equal("2026-11-20", state.DigestDay);

        Assert.Empty(Plan(items, state, "2026-11-20T12:00:00", "2026-11-20").Notices);
        var next = Plan(new[] { Item("a", "2026-11-21"), Item("b", "2026-11-21") }, state, "2026-11-21T08:30:00", "2026-11-21");
        Assert.Equal("2 to-dos due today", Assert.Single(next.Notices).Subject);
    }

    [Fact]
    public void ADayWithNothingDue_SendsNothing_ButStillCountsAsDone()
    {
        var state = new ReminderState();
        var plan = Plan([Item("later", "2026-12-24")], state, "2026-11-20T09:00:00", "2026-11-20");
        Assert.Empty(plan.Notices);
        Assert.Equal("2026-11-20", state.DigestDay);
        Assert.True(plan.Changed);
    }

    [Fact]
    public void ALateStart_StillSendsTheDigest_ButOnlyForTheDayItIsFor()
    {
        var state = new ReminderState { DigestDay = "2026-11-19" };
        var plan = Plan([Item("rent", "2026-11-20")], state, "2026-11-20T15:00:00", "2026-11-20");
        Assert.Equal(NotificationCatalog.TodoDueToday, Assert.Single(plan.Notices).EventId);
    }

    [Fact]
    public void TickedItems_NeverRemind()
    {
        var state = new ReminderState();
        var items = new[] { Item("done", "2026-11-20", done: true), Item("done too", "2026-11-18", done: true), Item("timed", "2026-11-20", "08:00", done: true) };
        Assert.Empty(Plan(items, state, "2026-11-20T08:10:00", "2026-11-20").Notices);
    }

    [Fact]
    public void ATimedItem_GetsOneNudge_AtItsTime_AndNeverAgain()
    {
        var state = new ReminderState { DigestDay = "2026-11-20" };
        var items = new[] { Item("Call the bank", "2026-11-20", "14:30") };
        Assert.Empty(Plan(items, state, "2026-11-20T14:29:00", "2026-11-20").Notices);

        var at = Plan(items, state, "2026-11-20T14:30:00", "2026-11-20");
        var nudge = Assert.Single(at.Notices);
        Assert.Equal(NotificationCatalog.TodoDueNow, nudge.EventId);
        Assert.Equal("A to-do is due now", nudge.Subject);
        Assert.Contains("Call the bank (14:30)", nudge.Body);

        Assert.Empty(Plan(items, state, "2026-11-20T14:31:00", "2026-11-20").Notices);
        Assert.Empty(Plan(items, state, "2026-11-20T15:00:00", "2026-11-20").Notices);
    }

    [Fact]
    public void ANudge_ComesLateOnlyWithinTheGrace_AndNotAfterIt()
    {
        var items = new[] { Item("Call the bank", "2026-11-20", "14:30") };
        var withinGrace = Plan(items, new ReminderState { DigestDay = "2026-11-20" }, "2026-11-20T15:29:00", "2026-11-20");
        Assert.Single(withinGrace.Notices);
        var stale = new ReminderState { DigestDay = "2026-11-20" };
        Assert.Empty(Plan(items, stale, "2026-11-20T15:30:00", "2026-11-20").Notices);
        Assert.Empty(stale.Sent);
    }

    [Fact]
    public void ChangingTheTime_ArmsANewNudge()
    {
        var state = new ReminderState { DigestDay = "2026-11-20" };
        Assert.Single(Plan([Item("x", "2026-11-20", "10:00")], state, "2026-11-20T10:00:00", "2026-11-20").Notices);
        Assert.Single(Plan([Item("x", "2026-11-20", "10:30")], state, "2026-11-20T10:30:00", "2026-11-20").Notices);
    }

    [Fact]
    public void Overdue_IsToldOnce_AtTheDigest_AndOnlyForTheLastThirtyDays()
    {
        var state = new ReminderState();
        var items = new[] { Item("recent", "2026-11-18"), Item("ancient", "2026-10-10"), Item("edge", "2026-10-21"), Item("today", "2026-11-20") };
        var first = Plan(items, state, "2026-11-20T08:00:00", "2026-11-20");
        Assert.Equal([NotificationCatalog.TodoDueToday, NotificationCatalog.TodoOverdue], first.Notices.Select(n => n.EventId));
        var overdue = first.Notices[1];
        Assert.Equal("2 overdue to-dos", overdue.Subject);
        Assert.Contains("recent (was due 2026-11-18)", overdue.Body);
        Assert.Contains("edge (was due 2026-10-21)", overdue.Body);
        Assert.DoesNotContain("ancient", overdue.Body);

        var tomorrow = Plan(items, state, "2026-11-21T08:00:00", "2026-11-21");
        var late = Assert.Single(tomorrow.Notices, n => n.EventId == NotificationCatalog.TodoOverdue);
        Assert.Equal("1 overdue to-do", late.Subject);
        Assert.Contains("today (was due 2026-11-20)", late.Body);
        var again = Plan(items, state, "2026-11-22T08:00:00", "2026-11-22");
        Assert.Empty(again.Notices.Where(n => n.EventId == NotificationCatalog.TodoOverdue));

        var more = Plan([.. items, Item("newly late", "2026-11-22")], state, "2026-11-23T08:00:00", "2026-11-23");
        Assert.Contains("newly late", Assert.Single(more.Notices, n => n.EventId == NotificationCatalog.TodoOverdue).Body);
    }

    [Fact]
    public void ABigList_CollapsesToACountAndALink()
    {
        var items = Enumerable.Range(1, 12).Select(i => Item("task " + i, "2026-11-20", index: i)).ToArray();
        var notice = Assert.Single(Plan(items, new ReminderState(), "2026-11-20T08:00:00", "2026-11-20").Notices);
        Assert.Equal("12 to-dos due today", notice.Subject);
        Assert.Equal(8, notice.Body.Split('\n').Count(l => l.StartsWith("• ")));
        Assert.Contains("…and 4 more.", notice.Body);
        Assert.Contains("Open To Do in Papyra", notice.Body);
    }

    [Fact]
    public void TheSubject_NeverCarriesAnItemsWords_BecauseChatServicesGetIt()
    {
        var items = new[] { Item("Call the oncologist", "2026-11-20", "08:00"), Item("Pay the lawyer", "2026-11-18") };
        var plan = Plan(items, new ReminderState(), "2026-11-20T08:00:00", "2026-11-20");
        Assert.Equal(3, plan.Notices.Count);
        foreach (var notice in plan.Notices)
        {
            Assert.DoesNotContain("oncologist", notice.Subject);
            Assert.DoesNotContain("lawyer", notice.Subject);
            Assert.DoesNotContain("List", notice.Subject);
        }
        Assert.Contains(plan.Notices, n => n.Body.Contains("Call the oncologist"));
    }

    [Fact]
    public void TheLedger_ForgetsWhatIsTooOldToMatter()
    {
        var state = new ReminderState();
        state.Sent[ReminderLedger.Key("n", "old", "2026-08-01", "o")] = "x";
        state.Sent[ReminderLedger.Key("n", "recent", "2026-11-10", "o")] = "x";
        Plan([Item("today", "2026-11-20")], state, "2026-11-20T08:00:00", "2026-11-20");
        Assert.Single(state.Sent);
        Assert.Contains("|2026-11-10|", state.Sent.Keys.Single());
    }

    [Fact]
    public void TheNewEvents_HaveSaneDefaults_AndTheirChatLineNamesNothing()
    {
        var user = new User { Username = "u", Email = "u@x.y" };
        Assert.True(NotificationPrefs.Wants(user, NotificationCatalog.TodoDueToday));
        Assert.True(NotificationPrefs.Wants(user, NotificationCatalog.TodoDueNow));
        Assert.False(NotificationPrefs.Wants(user, NotificationCatalog.TodoOverdue));
        Assert.False(NotificationPrefs.Wants(user, NotificationCatalog.TodoOverdue, NotificationCatalog.Ntfy));
        foreach (var id in new[] { NotificationCatalog.TodoDueToday, NotificationCatalog.TodoOverdue, NotificationCatalog.TodoDueNow })
        {
            var ev = NotificationCatalog.Find(id)!;
            Assert.False(ev.Critical);
            Assert.True(ev.Listed);
            Assert.True(NotificationCatalog.Groups.ContainsKey(ev.Group));
            Assert.DoesNotContain("Call the bank", ChannelCopy.Headline(id));
        }
    }

    // ── the sweep, over a real vault and ledger file ─────────────────────────────

    private static (TodoReminderService Service, RecordingSink Sink) Sweeper(App app)
    {
        var sp = app.Factory.Services;
        var sink = new RecordingSink();
        var service = new TodoReminderService(
            sp.GetRequiredService<VaultState>(), sp.GetRequiredService<TodoDueIndex>(), sp.GetRequiredService<ReminderLedger>(),
            sp.GetRequiredService<TodoSettings>(), sp.GetRequiredService<JournalSettings>(), sp.GetRequiredService<IServiceScopeFactory>(),
            sink, NullLogger<TodoReminderService>.Instance);
        return (service, sink);
    }

    private static Task<HttpResponseMessage> Put(HttpClient c, string id, string title, string body, bool? secure = null) =>
        c.PutAsJsonAsync($"/api/notes/{id}", new NoteWrite(title, null, null, false, false, body, Kind: "todo", Secure: secure));

    [Fact]
    public Task TheSweep_SendsTheMorningDigestOnce_AndRemembersAcrossARestart() => WithAppAsync(async app =>
    {
        await Put(app.Client, "bills", "Bills", "- [ ] rent 📅 2026-11-20\n- [ ] phone 📅 2026-11-20 ⏰ 09:00");
        var (svc, sink) = Sweeper(app);

        Assert.Equal(0, await svc.SweepAsync(Utc("2026-11-20T07:59:00Z"), default));
        Assert.Equal(1, await svc.SweepAsync(Utc("2026-11-20T08:00:00Z"), default));
        var mail = Assert.Single(sink.Sent);
        Assert.Equal(NotificationCatalog.TodoDueToday, mail.EventId);
        Assert.Equal("2 to-dos due today", mail.Subject);
        Assert.Contains("phone (09:00)", mail.Body);

        var file = Path.Combine(app.Dir, "users", app.Uid, ".papyra", "reminders.json");
        Assert.True(File.Exists(file));
        Assert.Contains("2026-11-20", await File.ReadAllTextAsync(file));

        app.Factory.Services.GetRequiredService<ReminderLedger>().Forget(app.Uid);
        Assert.Equal(0, await svc.SweepAsync(Utc("2026-11-20T08:05:00Z"), default));
        Assert.Equal(1, await svc.SweepAsync(Utc("2026-11-20T09:00:00Z"), default));
        Assert.Equal(NotificationCatalog.TodoDueNow, sink.Sent[1].EventId);
        app.Factory.Services.GetRequiredService<ReminderLedger>().Forget(app.Uid);
        Assert.Equal(0, await svc.SweepAsync(Utc("2026-11-20T09:01:00Z"), default));
        Assert.Equal(2, sink.Sent.Count);
    });

    [Fact]
    public Task TheDigestTimeSetting_MovesTheMorningAndIsTheirOwn() => WithAppAsync(async app =>
    {
        await Put(app.Client, "bills", "Bills", "- [ ] rent 📅 2026-11-20");
        var saved = await app.Client.PutAsJsonAsync("/api/todos/settings", new { digestTime = "6:30" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, saved.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Client.PutAsJsonAsync("/api/todos/settings", new { digestTime = "09:30" })).StatusCode);
        Assert.Equal("09:30", (await Json(await app.Client.GetAsync("/api/todos/settings"))).GetProperty("digestTime").GetString());

        var (svc, sink) = Sweeper(app);
        Assert.Equal(0, await svc.SweepAsync(Utc("2026-11-20T09:29:00Z"), default));
        Assert.Equal(1, await svc.SweepAsync(Utc("2026-11-20T09:30:00Z"), default));

        var key = KeyClient(app, await NewKeyAsync(app, "notes"));
        Assert.Equal(HttpStatusCode.Forbidden, (await key.PutAsJsonAsync("/api/todos/settings", new { digestTime = "05:00" })).StatusCode);
        Assert.Equal("09:30", (await Json(await app.Client.GetAsync("/api/todos/settings"))).GetProperty("digestTime").GetString());
    });

    [Fact]
    public Task ThePersonsOwnTimeZone_DecidesTheMorning() => WithAppAsync(async app =>
    {
        await Put(app.Client, "bills", "Bills", "- [ ] rent 📅 2026-11-20");
        var (svc, sink) = Sweeper(app);
        Assert.Equal(0, await svc.SweepAsync(Utc("2026-11-20T02:29:00Z"), default));
        Assert.Equal(1, await svc.SweepAsync(Utc("2026-11-20T02:30:00Z"), default));
        Assert.Single(sink.Sent);
    }, timeZone: "Asia/Kolkata");

    [Fact]
    public Task LockedArchivedTrashedAndTickedLists_NeverRemind() => WithAppAsync(async app =>
    {
        await Put(app.Client, "locked", "Locked", "- [ ] secret 📅 2026-11-20", secure: true);
        await app.Client.PutAsJsonAsync("/api/notes/shelved", new NoteWrite("Shelved", null, null, false, true, "- [ ] shelved 📅 2026-11-20", Kind: "todo"));
        await Put(app.Client, "binned", "Binned", "- [ ] binned 📅 2026-11-20");
        await app.Client.PostAsync("/api/notes/binned/trash", null);
        await Put(app.Client, "ticked", "Ticked", "- [x] ticked 📅 2026-11-20");
        var (svc, sink) = Sweeper(app);
        Assert.Equal(0, await svc.SweepAsync(Utc("2026-11-20T12:00:00Z"), default));
        Assert.Empty(sink.Sent);
    });

    private static async Task<(HttpClient Client, int Id)> Grantee(App app, string username, string name)
    {
        await app.Client.PostAsJsonAsync("/api/auth/users", new ProvisionRequest(username, name, $"{username}@x.y", "hunter2!", Role: "User"));
        var client = app.Factory.CreateClient();
        await client.LoginAsync(username, "hunter2!");
        await TestAuth.CompleteForcedPasswordChangeAsync(client, "hunter2!");
        var me = await Json(await client.GetAsync("/api/auth/me"));
        return (client, me.GetProperty("id").GetInt32());
    }

    private static async Task Share(App app, string noteId, string username, string access = "edit", DateTime? expires = null)
    {
        var made = await app.Client.PostAsJsonAsync($"/api/notes/{noteId}/shares",
            new ShareWrite(Kind: "user", Access: access, GranteeUsername: username, ExpiresUtc: expires, MaxViews: null));
        Assert.Equal(HttpStatusCode.OK, made.StatusCode);
    }

    [Fact]
    public Task ASharedList_RemindsEveryoneOnIt_EachSeparately() => WithAppAsync(async app =>
    {
        await Put(app.Client, "family", "Family", "- [ ] cake 📅 2026-11-20\n- [ ] candles 📅 2026-11-20 ⏰ 09:00");
        await Put(app.Client, "private", "Private", "- [ ] surprise 📅 2026-11-20");
        var bea = await Grantee(app, "bea", "Bea");
        var cal = await Grantee(app, "cal", "Cal");
        await Share(app, "family", "bea");
        await Share(app, "family", "cal", access: "view");

        var (svc, sink) = Sweeper(app);
        Assert.Equal(3, await svc.SweepAsync(Utc("2026-11-20T08:00:00Z"), default));
        var owner = sink.Sent.Single(s => s.UserId == int.Parse(app.Uid));
        Assert.Equal("3 to-dos due today", owner.Subject);
        Assert.DoesNotContain("shared by", owner.Body);
        foreach (var id in new[] { bea.Id, cal.Id })
        {
            var mail = sink.Sent.Single(s => s.UserId == id);
            Assert.Equal("2 to-dos due today", mail.Subject);
            Assert.Contains("• cake — shared by ", mail.Body);
            Assert.DoesNotContain("surprise", mail.Body);
        }

        Assert.Equal(3, await svc.SweepAsync(Utc("2026-11-20T09:00:00Z"), default));
        Assert.Equal(0, await svc.SweepAsync(Utc("2026-11-20T09:01:00Z"), default));
    });

    [Fact]
    public Task AShareThatIsOver_OrAListThatIsLockedOrTrashed_StopsReminding() => WithAppAsync(async app =>
    {
        await Put(app.Client, "gone", "Gone", "- [ ] gone 📅 2026-11-20");
        await Put(app.Client, "ended", "Ended", "- [ ] ended 📅 2026-11-20");
        var bea = await Grantee(app, "bea", "Bea");
        await Share(app, "gone", "bea");
        await Share(app, "ended", "bea", expires: new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        await app.Client.PostAsync("/api/notes/gone/trash", null);

        var (svc, sink) = Sweeper(app);
        await svc.SweepAsync(Utc("2030-06-01T08:00:00Z"), default);
        Assert.DoesNotContain(sink.Sent, s => s.UserId == bea.Id);
    });

    [Fact]
    public Task TheSameNoteIdInTwoVaults_IsRemindedForEach() => WithAppAsync(async app =>
    {
        await Put(app.Client, "shopping", "Shopping", "- [ ] milk 📅 2026-11-20 ⏰ 09:00");
        var bea = await Grantee(app, "bea", "Bea");
        await Put(bea.Client, "shopping", "Shopping", "- [ ] milk 📅 2026-11-20 ⏰ 09:00");
        await Share(app, "shopping", "bea");

        var (svc, sink) = Sweeper(app);
        await svc.SweepAsync(Utc("2026-11-20T09:00:00Z"), default);
        var nudge = sink.Sent.Single(s => s.UserId == bea.Id && s.EventId == NotificationCatalog.TodoDueNow);
        Assert.Equal("2 to-dos are due now", nudge.Subject);
    });
}
