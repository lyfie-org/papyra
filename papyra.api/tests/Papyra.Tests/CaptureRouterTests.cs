using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Papyra.Api.Collab;
using Papyra.Api.Data;
using Papyra.Api.Hubs;
using Papyra.Api.Models;
using Papyra.Api.Storage;
using Papyra.Api.Storage.Capture;
using static Papyra.Tests.JournalEndpointsTests;

namespace Papyra.Tests;

public sealed class CaptureRouterTests
{
    private const string Telegram = NotificationCatalog.Telegram;
    private static readonly DateOnly Friday = new(2026, 11, 20);

    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private sealed class NoNetwork : IClipFetcher
    {
        public Task<string?> PageAsync(string url, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<byte[]?> FileAsync(string url, int maxBytes, CancellationToken ct) => Task.FromResult<byte[]?>(null);
    }

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Ahead { get; set; }
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + Ahead;
    }

    private sealed record Bot(App App, CaptureRouter Router, CaptureSettingsStore Settings, CaptureHistory History, Clock Clock)
    {
        public int User => int.Parse(App.Uid);

        public Task<CaptureReply?> Say(string text, string channel = Telegram) =>
            Router.HandleAsync(new CaptureMessage(User, channel, text), default);

        public Task<CaptureReply?> Undo(CaptureReply reply, string channel = Telegram) =>
            Router.UndoAsync(User, channel, reply.UndoId!, default);

        public void Accept(string target = CaptureTargets.Inbox, string? todoNoteId = null, string channel = Telegram) =>
            Settings.SetChannel(App.Uid, channel, new ChannelCapture { Accept = true, Target = target, TodoNoteId = todoNoteId });

        public async Task<List<Note>> Notes() => (await App.Client.GetFromJsonAsync<List<Note>>("/api/notes"))!;

        public async Task<Note> Titled(string title) => (await Notes()).Single(n => n.Title == title && !n.Trashed);
    }

    private static Bot Start(App app)
    {
        var sp = app.Factory.Services;
        var clock = new Clock();
        var sink = new CaptureSink(
            sp.GetRequiredService<VaultState>(), sp.GetRequiredService<MarkdownStorageService>(), sp.GetRequiredService<WriteRing>(),
            sp.GetRequiredService<SearchIndexService>(), sp.GetRequiredService<SnapshotService>(), sp.GetRequiredService<NoteBodyWriter>(),
            sp.GetRequiredService<NoteWriteLocks>(), sp.GetRequiredService<VaultObserverOptions>(), sp.GetRequiredService<IConfiguration>(),
            sp.GetRequiredService<IHostEnvironment>(), sp.GetRequiredService<IHubContext<NotesHub>>(), sp.GetRequiredService<MediaJobQueue>(),
            sp.GetRequiredService<MediaMetaStore>(), sp.GetRequiredService<EmbeddingService>(), sp.GetRequiredService<WebhookDispatcherService>(),
            sp.GetRequiredService<ClipLedger>(), new NoNetwork(), sp.GetRequiredService<JournalService>(), sp.GetRequiredService<JournalSettings>(),
            sp.GetRequiredService<ILoggerFactory>());
        var settings = sp.GetRequiredService<CaptureSettingsStore>();
        var history = sp.GetRequiredService<CaptureHistory>();
        var router = new CaptureRouter(
            sp.GetRequiredService<IServiceScopeFactory>(), sink, settings, history, sp.GetRequiredService<TodoDueIndex>(),
            sp.GetRequiredService<JournalService>(), sp.GetRequiredService<JournalSettings>(), sp.GetRequiredService<VaultState>(),
            sp.GetRequiredService<NoteBodyWriter>(), sp.GetRequiredService<MarkdownStorageService>(), sp.GetRequiredService<WriteRing>(),
            sp.GetRequiredService<SearchIndexService>(), sp.GetRequiredService<EmbeddingService>(), sp.GetRequiredService<ICollabEngine>(),
            sp.GetRequiredService<NoteWriteLocks>(), clock, sp.GetRequiredService<AudioTranscriptionService>(),
            sp.GetRequiredService<MediaTextStore>(), NullLogger<CaptureRouter>.Instance);
        return new Bot(app, router, settings, history, clock);
    }

    private static Func<CancellationToken, Task<byte[]?>> Bytes(byte[] value) => _ => Task.FromResult<byte[]?>(value);

    private static string Lf(string body) => body.Replace("\r\n", "\n");

    [Theory]
    [InlineData("call the bank tomorrow", "call the bank", "2026-11-21", null)]
    [InlineData("call the bank fri 9am", "call the bank", "2026-11-27", "09:00")]
    [InlineData("call the bank on friday", "call the bank", "2026-11-27", null)]
    [InlineData("pay rent by dec 24", "pay rent", "2026-12-24", null)]
    [InlineData("pay rent 24 dec at 5pm", "pay rent", "2026-12-24", "17:00")]
    [InlineData("water plants in 3 days", "water plants", "2026-11-23", null)]
    [InlineData("review 2w", "review", "2026-12-04", null)]
    [InlineData("plan trip next week at 14:30", "plan trip", "2026-11-27", "14:30")]
    [InlineData("stand up at 5pm", "stand up", "2026-11-20", "17:00")]
    [InlineData("book flights 2027-01-05", "book flights", "2027-01-05", null)]
    [InlineData("wash the car on sun", "wash the car", "2026-11-22", null)]
    [InlineData("enjoy the sun", "enjoy the sun", null, null)]
    [InlineData("see where we sat", "see where we sat", null, null)]
    [InlineData("call tom", "call tom", null, null)]
    [InlineData("buy milk", "buy milk", null, null)]
    [InlineData("tomorrow", "tomorrow", null, null)]
    [InlineData("renew 📅 2027-01-05", "renew 📅 2027-01-05", null, null)]
    [InlineData("meet at 25:00", "meet at 25:00", null, null)]
    public void ADateAtTheEndOfATodo_IsReadOff(string input, string text, string? due, string? time)
        => Assert.Equal((text, due, time), DueWords.Split(input, Friday));

    [Theory]
    [InlineData("hello there", CommandKind.Plain, "hello there", null)]
    [InlineData("/todo buy milk", CommandKind.Todo, "buy milk", null)]
    [InlineData("/Journal@papyra_bot a good day", CommandKind.Journal, "a good day", null)]
    [InlineData("/note  an idea", CommandKind.Note, "an idea", null)]
    [InlineData("/today", CommandKind.Today, "", null)]
    [InlineData("/help", CommandKind.Help, "", null)]
    [InlineData("/todo", CommandKind.Missing, "/todo", null)]
    [InlineData("/delete everything", CommandKind.Unknown, "/delete", null)]
    [InlineData("https://example.com/a", CommandKind.Link, "", "https://example.com/a")]
    [InlineData("worth reading\nhttps://example.com/a", CommandKind.Link, "worth reading", "https://example.com/a")]
    [InlineData("meet at https://example.com/room tomorrow", CommandKind.Plain, "meet at https://example.com/room tomorrow", null)]
    [InlineData("https://a.example\nhttps://b.example", CommandKind.Plain, "https://a.example\nhttps://b.example", null)]
    [InlineData("   ", CommandKind.Empty, "", null)]
    public void AMessage_IsReadAsOneCommand(string raw, CommandKind kind, string text, string? url)
    {
        var command = CaptureCommand.Parse(raw, Friday);
        Assert.Equal((kind, text, url), (command.Kind, command.Text, command.Url));
    }

    [Theory]
    [InlineData("a\n\nb\n", "b", "a\n")]
    [InlineData("a\n\nb\n\nc\n", "b", "a\n\nc\n")]
    [InlineData("- [ ] one\n- [ ] two\n", "- [ ] two", "- [ ] one\n")]
    [InlineData("- [ ] one\n- [ ] two\n- [ ] three", "- [ ] two", "- [ ] one\n- [ ] three")]
    [InlineData("b\n", "b", "")]
    [InlineData("x\n\nsame\n\nsame\n", "same", "x\n\nsame\n")]
    [InlineData("a\n\nline one\nline two ^ab12cd34\n", "line one\nline two", "a\n")]
    [InlineData("a\r\n\r\nb\r\n", "b", "a\r\n")]
    public void Undo_TakesOutExactlyTheBlock(string body, string added, string expected)
        => Assert.Equal(expected, CaptureUndo.Remove(body, added));

    [Theory]
    [InlineData("a\n\nb changed\n", "b")]
    [InlineData("- [x] two\n", "- [ ] two")]
    [InlineData("a\n", "b")]
    public void Undo_LeavesAloneWhatWasChanged(string body, string added) => Assert.Null(CaptureUndo.Remove(body, added));

    [Fact]
    public Task NothingIsAccepted_UntilTheChannelIsSwitchedOn() => WithAppAsync(async app =>
    {
        var bot = Start(app);
        Assert.Equal(CaptureCopy.Off, (await bot.Say("remember this"))!.Text);
        bot.Accept(channel: NotificationCatalog.Ntfy);
        Assert.Equal(CaptureCopy.Off, (await bot.Say("remember this"))!.Text);
        Assert.Empty(await bot.Notes());
        Assert.Null(await bot.Say("x", NotificationCatalog.Email));
        Assert.Null(await bot.Router.HandleAsync(new CaptureMessage(9999, Telegram, "x"), default));
    });

    [Fact]
    public Task ADisabledAccount_IsIgnored() => WithAppAsync(async app =>
    {
        var bot = Start(app);
        bot.Accept();
        using (var scope = app.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            (await db.Users.FindAsync(bot.User))!.DisabledUtc = DateTime.UtcNow;
            await db.SaveChangesAsync();
        }
        Assert.Null(await bot.Say("remember this"));
    });

    [Fact]
    public Task PlainText_CollectsInOneChatInbox_CreditedToTheChannel() => WithAppAsync(async app =>
    {
        var bot = Start(app);
        bot.Accept();

        var first = (await bot.Say("first thought"))!;
        Assert.Equal(CaptureCopy.InboxAdded, first.Text);
        Assert.NotNull(first.UndoId);
        await bot.Say("second thought");

        var inbox = await bot.Titled(CaptureRouter.InboxTitle);
        Assert.Equal("first thought\n\nsecond thought\n", Lf(inbox.Body));
        Assert.Equal(["Inbox"], inbox.Tags);
        Assert.Single(await bot.Notes());
        Assert.NotEqual("Inbox", inbox.Id);
        Assert.False(File.Exists(Path.Combine(app.Notes, "Inbox.md")));

        await app.Client.PutAsJsonAsync($"/api/notes/{inbox.Id}", new NoteWrite(inbox.Title, inbox.Tags, null, false, false, "rewritten"));
        var versions = await app.Client.GetFromJsonAsync<JsonElement>($"/api/notes/{inbox.Id}/snapshots");
        var editors = versions.EnumerateArray().SelectMany(v => v.GetProperty("editors").EnumerateArray()).Select(e => e.GetString()).ToList();
        Assert.Contains("via Telegram", editors);
    });

    [Fact]
    public Task TwelveMessagesAtOnce_AllLandInOneInbox() => WithAppAsync(async app =>
    {
        var bot = Start(app);
        bot.Accept();
        var replies = await Task.WhenAll(Enumerable.Range(1, 12).Select(i => bot.Say($"message {i}")));
        Assert.All(replies, r => Assert.Equal(CaptureCopy.InboxAdded, r!.Text));
        var inbox = await bot.Titled(CaptureRouter.InboxTitle);
        for (var i = 1; i <= 12; i++) Assert.Contains($"message {i}", inbox.Body);
        Assert.Single(await bot.Notes());
    });

    [Fact]
    public Task Todo_AddsADatedItem_ToOneListOfItsOwn_OrTheOneYouChose() => WithAppAsync(async app =>
    {
        var bot = Start(app);
        bot.Accept();
        var today = DateOnly.Parse(app.Today);

        var reply = (await bot.Say("/todo call the bank tomorrow 9am"))!;
        Assert.StartsWith("Added to your to-do list, due ", reply.Text);
        Assert.DoesNotContain("bank", reply.Text);
        await bot.Say("/todo buy milk");
        var list = await bot.Titled(CaptureRouter.TodoTitle);
        Assert.Equal("todo", list.Kind);
        Assert.Equal($"- [ ] call the bank 📅 {today.AddDays(1):yyyy-MM-dd} ⏰ 09:00\n- [ ] buy milk\n", Lf(list.Body));
        var due = await app.Client.GetFromJsonAsync<JsonElement>("/api/todos/due");
        Assert.Equal("call the bank", due.GetProperty("items")[0].GetProperty("text").GetString());

        bot.Accept(channel: NotificationCatalog.Ntfy);
        await bot.Say("/todo from my watch", NotificationCatalog.Ntfy);
        Assert.Contains("from my watch", (await bot.Titled(CaptureRouter.TodoTitle)).Body);
        Assert.Single(await bot.Notes(), n => n.Kind == "todo");

        await app.Client.PutAsJsonAsync("/api/notes/chores", new NoteWrite("Chores", null, null, false, false, "- [ ] bins", Kind: "todo"));
        bot.Accept(CaptureTargets.Todo, "chores");
        await bot.Say("sweep the yard");
        Assert.Equal("- [ ] bins\n- [ ] sweep the yard\n", Lf((await bot.Titled("Chores")).Body));

        await app.Client.PutAsJsonAsync("/api/notes/chores", new NoteWrite("Chores", null, null, false, false, "- [ ] bins", Kind: "todo", Secure: true));
        Assert.Equal(CaptureCopy.TodoLocked, (await bot.Say("/todo secret errand"))!.Text);

        await app.Client.PutAsJsonAsync("/api/notes/old", new NoteWrite("Old", null, null, false, true, "- [ ] done with", Kind: "todo"));
        bot.Accept(CaptureTargets.Todo, "old");
        await bot.Say("not on the archived one");
        Assert.Contains("not on the archived one", (await bot.Titled(CaptureRouter.TodoTitle)).Body);
        Assert.DoesNotContain("not on the archived one", (await bot.Titled("Old")).Body);
    });

    [Fact]
    public Task Journal_AddsToToday_AndRefusesALockedDayOrAJournalThatIsOff() => WithAppAsync(async app =>
    {
        var bot = Start(app);
        bot.Accept(CaptureTargets.Journal);

        Assert.Equal(CaptureCopy.JournalAdded, (await bot.Say("a good walk"))!.Text);
        Assert.Equal(CaptureCopy.JournalAdded, (await bot.Say("/journal and soup"))!.Text);
        var disk = Lf(await File.ReadAllTextAsync(app.FileFor(app.Today)));
        Assert.Contains("a good walk\n\nand soup", disk);

        Assert.Equal(HttpStatusCode.OK, (await PutDay(app.Client, app.Today, new { secure = true })).StatusCode);
        var locked = await File.ReadAllTextAsync(app.FileFor(app.Today));
        Assert.Equal(CaptureCopy.JournalLocked, (await bot.Say("/journal more"))!.Text);
        Assert.Equal(CaptureCopy.JournalLocked, (await bot.Router.HandleAsync(new CaptureMessage(bot.User, Telegram, null, Bytes(Png), "p.png"), default))!.Text);
        Assert.Equal(locked, await File.ReadAllTextAsync(app.FileFor(app.Today)));

        var settings = app.Factory.Services.GetRequiredService<JournalSettings>();
        settings.Write(app.Uid, settings.Read(app.Uid) with { Enabled = false });
        Assert.Equal(CaptureCopy.JournalOff, (await bot.Say("/journal still there?"))!.Text);
    });

    [Fact]
    public Task Note_Link_AndPicture_EachGoWhereTheyShould() => WithAppAsync(async app =>
    {
        var bot = Start(app);
        bot.Accept();

        Assert.Equal(CaptureCopy.NoteSaved, (await bot.Say("/note Paint the shed\nGreen, not blue."))!.Text);
        var note = await bot.Titled("Paint the shed");
        Assert.Equal("Paint the shed\nGreen, not blue.\n", Lf(note.Body));

        Assert.Equal(CaptureCopy.Clipped, (await bot.Say("for later\nhttps://example.com/story"))!.Text);
        var clip = (await bot.Notes()).Single(n => n.Body.Contains("Source: [example.com]"));
        Assert.StartsWith("for later", clip.Body);
        Assert.Equal(CaptureCopy.AlreadyClipped, (await bot.Say("https://example.com/story"))!.Text);

        var picture = await bot.Router.HandleAsync(new CaptureMessage(bot.User, Telegram, "the shed", Bytes(Png), "IMG_1.png"), default);
        Assert.Equal("Picture added to your Chat inbox.", picture!.Text);
        var inbox = await bot.Titled(CaptureRouter.InboxTitle);
        var file = Assert.Single(MediaRefParser.Extract(inbox.Body));
        Assert.True(File.Exists(Path.Combine(app.Dir, "users", app.Uid, "media", file)));
        Assert.Contains("the shed", inbox.Body);

        var junk = await bot.Router.HandleAsync(new CaptureMessage(bot.User, Telegram, null, Bytes([1, 2, 3]), "x.png"), default);
        Assert.Equal(CaptureCopy.PhotoFailed, junk!.Text);
    });

    [Fact]
    public Task Today_CountsWhatIsDue_AndNamesListsOnlyIfYouAskedForTitles_NeverItems() => WithAppAsync(async app =>
    {
        var bot = Start(app);
        bot.Accept();
        var today = DateOnly.Parse(app.Today);
        await app.Client.PutAsJsonAsync("/api/notes/bills", new NoteWrite("Bills", null, null, false, false,
            $"- [ ] pay the lawyer 📅 {today:yyyy-MM-dd}\n- [ ] old thing 📅 {today.AddDays(-2):yyyy-MM-dd}", Kind: "todo"));

        var plain = (await bot.Say("/today"))!;
        Assert.Equal("1 due today, 1 overdue.\nToday’s journal page is still blank.", plain.Text);
        Assert.Null(plain.UndoId);

        using (var scope = app.Factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.ChannelDestinations.Add(new ChannelDestination
            {
                UserId = bot.User, Channel = Telegram, Kind = "chat", Handle = "1", Label = "Telegram",
                Verified = true, Enabled = true, PrivacyTier = ChannelPrivacy.Titles, CreatedUtc = DateTime.UtcNow,
            });
            await db.SaveChangesAsync();
        }
        await bot.Say("/journal wrote something");
        var titled = (await bot.Say("/today"))!.Text;
        Assert.Contains("In “Bills”.", titled);
        Assert.Contains("You’ve written in your journal today.", titled);
        Assert.DoesNotContain("lawyer", titled);
    });

    [Fact]
    public Task HelpAndMistakes_WriteNothing() => WithAppAsync(async app =>
    {
        var bot = Start(app);
        bot.Accept();
        Assert.Equal(CaptureCopy.Help, (await bot.Say("/help"))!.Text);
        Assert.Equal(CaptureCopy.Unknown, (await bot.Say("/delete all"))!.Text);
        Assert.Equal(CaptureCopy.Missing("/note"), (await bot.Say("/note"))!.Text);
        Assert.Null(await bot.Say("   "));
        Assert.Empty(await bot.Notes());
    });

    [Fact]
    public Task Undo_RemovesOnlyItsOwnBlock_Once() => WithAppAsync(async app =>
    {
        var bot = Start(app);
        bot.Accept();
        await bot.Say("keep me");
        var oops = (await bot.Say("oops"))!;
        await bot.Say("keep me too");

        Assert.Equal(CaptureCopy.TooLate, (await bot.Undo(oops, NotificationCatalog.Ntfy))!.Text);
        Assert.Equal(CaptureCopy.Undone, (await bot.Undo(oops))!.Text);
        Assert.Equal("keep me\n\nkeep me too\n", Lf((await bot.Titled(CaptureRouter.InboxTitle)).Body));
        Assert.Equal(CaptureCopy.AlreadyUndone, (await bot.Undo(oops))!.Text);
        Assert.True(bot.History.Recent(app.Uid, Telegram).Single(e => e.Id == oops.UndoId).Undone);
    });

    [Fact]
    public Task Undo_LeavesWhatYouHaveSinceChanged_AndExpiresAfterTenMinutes() => WithAppAsync(async app =>
    {
        var bot = Start(app);
        bot.Accept();
        var todo = (await bot.Say("/todo buy milk"))!;
        var list = await bot.Titled(CaptureRouter.TodoTitle);
        await app.Client.PostAsJsonAsync($"/api/notes/{list.Id}/checklist/check", new { index = 0, text = "buy milk", @checked = true });
        Assert.Equal(CaptureCopy.Changed, (await bot.Undo(todo))!.Text);
        Assert.Contains("- [x] buy milk", (await bot.Titled(CaptureRouter.TodoTitle)).Body);

        var late = (await bot.Say("a passing thought"))!;
        bot.Clock.Ahead = CaptureRouter.UndoWindow + TimeSpan.FromSeconds(1);
        Assert.Equal(CaptureCopy.TooLate, (await bot.Undo(late))!.Text);
        Assert.Contains("a passing thought", (await bot.Titled(CaptureRouter.InboxTitle)).Body);
    });

    [Fact]
    public Task Undo_WorksForTheJournalAndForNewNotes() => WithAppAsync(async app =>
    {
        var bot = Start(app);
        bot.Accept();
        await bot.Say("/journal first line");
        var second = (await bot.Say("/journal second line"))!;
        Assert.Equal(CaptureCopy.Undone, (await bot.Undo(second))!.Text);
        var disk = await File.ReadAllTextAsync(app.FileFor(app.Today));
        Assert.Contains("first line", disk);
        Assert.DoesNotContain("second line", disk);

        var made = (await bot.Say("/note throwaway idea"))!;
        Assert.Equal(CaptureCopy.Undone, (await bot.Undo(made))!.Text);
        Assert.True((await bot.Notes()).Single(n => n.Title == "throwaway idea").Trashed);

        var edited = (await bot.Say("/note another idea"))!;
        var note = await bot.Titled("another idea");
        await app.Client.PutAsJsonAsync($"/api/notes/{note.Id}", new NoteWrite(note.Title, note.Tags, null, false, false, "I kept working on it"));
        Assert.Equal(CaptureCopy.Changed, (await bot.Undo(edited))!.Text);
        Assert.False((await bot.Titled("another idea")).Trashed);

        var clip = (await bot.Say("https://example.com/undo-me"))!;
        Assert.Equal(CaptureCopy.Undone, (await bot.Undo(clip))!.Text);
        Assert.Equal(CaptureCopy.Clipped, (await bot.Say("https://example.com/undo-me"))!.Text);
    });

    [Fact]
    public Task AFlood_IsToldOnce_ThenIgnored_UntilAMinuteHasPassed() => WithAppAsync(async app =>
    {
        var bot = Start(app);
        bot.Accept();
        for (var i = 0; i < CaptureRouter.MessagesPerMinute; i++) Assert.Equal(CaptureCopy.Help, (await bot.Say("/help"))!.Text);
        Assert.Equal(CaptureCopy.Busy, (await bot.Say("one too many"))!.Text);
        Assert.Null(await bot.Say("and another"));
        Assert.Empty(await bot.Notes());

        bot.Accept(channel: NotificationCatalog.Ntfy);
        Assert.Equal(CaptureCopy.Help, (await bot.Say("/help", NotificationCatalog.Ntfy))!.Text);

        bot.Clock.Ahead = TimeSpan.FromMinutes(1);
        Assert.Equal(CaptureCopy.Help, (await bot.Say("/help"))!.Text);
    });

    [Fact]
    public void TheCreditForEachChannel_IsItsOwn()
    {
        var ids = CaptureSources.All.Select(c => CaptureSources.ActorFor(c).Contributor).ToList();
        Assert.Equal(3, ids.Distinct().Count());
        Assert.All(ids, id => Assert.True(id < 0));
        Assert.Equal(["via Telegram", "via Discord", "via ntfy"], ids.Select(CaptureSources.ContributorName));
        Assert.Null(CaptureSources.ContributorName(-5));
        Assert.Null(CaptureSources.ContributorName(7));
    }
}
