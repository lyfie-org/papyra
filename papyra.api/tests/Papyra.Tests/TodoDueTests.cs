using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Papyra.Api.Features;
using Papyra.Api.Models;
using Papyra.Api.Storage;
using static Papyra.Tests.JournalEndpointsTests;

namespace Papyra.Tests;

public sealed class TodoDueTests
{
    private static Task<HttpResponseMessage> Put(HttpClient c, string id, string title, string body, string? kind = "todo", bool archived = false, bool? secure = null) =>
        c.PutAsJsonAsync($"/api/notes/{id}", new NoteWrite(title, null, null, false, archived, body, Kind: kind, Secure: secure));

    private static async Task<JsonElement> Due(HttpClient c, string query = "")
    {
        var res = await c.GetAsync("/api/todos/due" + query);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        return await Json(res);
    }

    private static string[] Texts(JsonElement list) => list.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("text").GetString()!).ToArray();

    [Fact]
    public Task ListsDatedItemsSoonestFirst_WithTheirNoteAndPlace() => WithAppAsync(async app =>
    {
        await Put(app.Client, "bills", "Bills", "- [ ] rent 📅 2026-12-01\n- [ ] no date\n- [ ] phone 📅 2026-11-20 ⏰ 09:00\n- [ ] water 📅 2026-11-20");
        await Put(app.Client, "chores", "Chores", "- [ ] bins 📅 2026-11-20 ⏰ 07:30");

        var list = await Due(app.Client);
        Assert.Equal(["bins", "phone", "water", "rent"], Texts(list));
        var first = list.GetProperty("items")[0];
        Assert.Equal("chores", first.GetProperty("noteId").GetString());
        Assert.Equal("Chores", first.GetProperty("title").GetString());
        Assert.Equal(0, first.GetProperty("index").GetInt32());
        Assert.Equal("2026-11-20", first.GetProperty("due").GetString());
        Assert.Equal("07:30", first.GetProperty("dueTime").GetString());
        Assert.False(first.GetProperty("checked").GetBoolean());
        var water = list.GetProperty("items")[2];
        Assert.Equal(JsonValueKind.Null, water.GetProperty("dueTime").ValueKind);
        Assert.Equal(3, water.GetProperty("index").GetInt32());
        Assert.Equal(4, list.GetProperty("total").GetInt32());
        Assert.False(list.GetProperty("truncated").GetBoolean());
        Assert.Equal(app.Today, list.GetProperty("today").GetString());
    });

    [Fact]
    public Task FromAndTo_AreInclusive_AndEitherMayBeLeftOut() => WithAppAsync(async app =>
    {
        await Put(app.Client, "t", "T", "- [ ] a 📅 2026-11-01\n- [ ] b 📅 2026-11-05\n- [ ] c 📅 2026-11-10\n- [ ] d 📅 2026-11-15");
        Assert.Equal(["b", "c"], Texts(await Due(app.Client, "?from=2026-11-05&to=2026-11-10")));
        Assert.Equal(["a", "b"], Texts(await Due(app.Client, "?to=2026-11-05")));
        Assert.Equal(["c", "d"], Texts(await Due(app.Client, "?from=2026-11-10")));
        var one = await Due(app.Client, "?from=2026-11-10&to=2026-11-10");
        Assert.Equal(["c"], Texts(one));
        Assert.Equal("2026-11-10", one.GetProperty("from").GetString());
        Assert.Empty(Texts(await Due(app.Client, "?from=2027-01-01")));
    });

    [Fact]
    public Task TickedItems_AreLeftOutUnlessAsked_AndFollowTheTickLive() => WithAppAsync(async app =>
    {
        await Put(app.Client, "t", "T", "- [ ] a 📅 2026-11-01\n- [x] b 📅 2026-11-02");
        Assert.Equal(["a"], Texts(await Due(app.Client)));
        var all = await Due(app.Client, "?done=true");
        Assert.Equal(["a", "b"], Texts(all));
        Assert.True(all.GetProperty("items")[1].GetProperty("checked").GetBoolean());

        var tick = await app.Client.PostAsJsonAsync("/api/notes/t/checklist/check", new { index = 0, text = "a", @checked = true });
        Assert.Equal(HttpStatusCode.OK, tick.StatusCode);
        Assert.Empty(Texts(await Due(app.Client)));
    });

    [Fact]
    public Task AnEdit_ShowsUpAtOnce_NotAfterTheCacheExpires() => WithAppAsync(async app =>
    {
        await Put(app.Client, "t", "T", "- [ ] a 📅 2026-11-01");
        Assert.Equal(["a"], Texts(await Due(app.Client)));
        await Put(app.Client, "t", "T", "- [ ] a 📅 2026-12-24\n- [ ] new 📅 2026-11-02");
        var list = await Due(app.Client);
        Assert.Equal(["new", "a"], Texts(list));
        Assert.Equal("2026-12-24", list.GetProperty("items")[1].GetProperty("due").GetString());
        await Put(app.Client, "t", "T", "- [ ] a");
        Assert.Empty(Texts(await Due(app.Client)));
    });

    [Fact]
    public Task OnlyOrdinaryOpenTodoLists_AreIndexed() => WithAppAsync(async app =>
    {
        await Put(app.Client, "keep", "Keep", "- [ ] shown 📅 2026-11-01");
        await Put(app.Client, "prose", "A note", "- [ ] in a plain note 📅 2026-11-01", kind: null);
        await Put(app.Client, "shelved", "Shelved", "- [ ] archived 📅 2026-11-01", archived: true);
        await Put(app.Client, "binned", "Binned", "- [ ] trashed 📅 2026-11-01");
        await app.Client.PostAsync("/api/notes/binned/trash", null);
        await Put(app.Client, "locked", "Locked", "- [ ] secret 📅 2026-11-01", secure: true);
        Assert.Equal(HttpStatusCode.OK, (await PutDay(app.Client, app.Today, new { body = "- [ ] journal item 📅 2026-11-01" })).StatusCode);

        var list = await Due(app.Client);
        Assert.Equal(["shown"], Texts(list));
        Assert.DoesNotContain("secret", list.GetRawText());
        Assert.DoesNotContain("journal item", list.GetRawText());
    });

    [Fact]
    public Task ABadDateOrTime_IsNotListed_AndTheLimitSaysWhenItCutTheList() => WithAppAsync(async app =>
    {
        await Put(app.Client, "t", "T", "- [ ] ok 📅 2026-11-01\n- [ ] no 📅 2026-02-30\n- [ ] late 📅 2026-11-02\n- [ ] later 📅 2026-11-03");
        Assert.Equal(["ok", "late", "later"], Texts(await Due(app.Client)));
        var cut = await Due(app.Client, "?limit=2");
        Assert.Equal(["ok", "late"], Texts(cut));
        Assert.Equal(3, cut.GetProperty("total").GetInt32());
        Assert.True(cut.GetProperty("truncated").GetBoolean());
    });

    [Theory]
    [InlineData("?from=soon")]
    [InlineData("?to=2026-13-01")]
    [InlineData("?from=2026-11-10&to=2026-11-01")]
    [InlineData("?limit=0")]
    [InlineData("?limit=100000")]
    public Task BadParameters_Are422(string query) => WithAppAsync(async app =>
    {
        var res = await app.Client.GetAsync("/api/todos/due" + query);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, res.StatusCode);
        Assert.Equal("invalid", (await Json(res)).GetProperty("code").GetString());
    });

    [Fact]
    public Task EveryPersonSeesOnlyTheirOwnLists_AndASignedOutCallerSeesNone() => WithAppAsync(async app =>
    {
        await Put(app.Client, "mine", "Mine", "- [ ] admin thing 📅 2026-11-01");
        await app.Client.PostAsJsonAsync("/api/auth/users", new ProvisionRequest("bea", "Bea", "bea@x.y", "hunter2!", Role: "User"));
        var bea = app.Factory.CreateClient();
        await bea.LoginAsync("bea", "hunter2!");
        await TestAuth.CompleteForcedPasswordChangeAsync(bea, "hunter2!");
        await Put(bea, "mine", "Mine", "- [ ] bea thing 📅 2026-11-02");
        Assert.Equal(["bea thing"], Texts(await Due(bea)));
        Assert.Equal(["admin thing"], Texts(await Due(app.Client)));

        var anon = app.Factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/todos/due")).StatusCode);
    });

    [Fact]
    public Task ApiKeys_ANotesKeyMayRead_AJournalKeyMayNot() => WithAppAsync(async app =>
    {
        await Put(app.Client, "t", "T", "- [ ] a 📅 2026-11-01");
        var notes = KeyClient(app, await NewKeyAsync(app, "notes"));
        Assert.Equal(["a"], Texts(await Due(notes)));
        var journal = KeyClient(app, await NewKeyAsync(app, "journal"));
        Assert.Equal(HttpStatusCode.Forbidden, (await journal.GetAsync("/api/todos/due")).StatusCode);
    });

    [Fact]
    public void TheOrder_IsDate_ThenTimedBeforeUntimed_ThenTitle_ThenPlace()
    {
        var items = new[]
        {
            new DueTodo("b", "Zed", 1, "z1", false, "2026-11-01", null),
            new DueTodo("a", "alpha", 2, "a2", false, "2026-11-01", null),
            new DueTodo("a", "alpha", 0, "a0", false, "2026-11-01", null),
            new DueTodo("c", "Late", 0, "late", false, "2026-11-01", "18:00"),
            new DueTodo("c", "Early", 0, "early", false, "2026-11-01", "08:00"),
            new DueTodo("d", "Next day", 0, "next", false, "2026-11-02", "00:00"),
        }.ToList();
        items.Sort(TodoDueIndex.Compare);
        Assert.Equal(["early", "late", "a0", "a2", "z1", "next"], items.Select(i => i.Text));
    }
}
