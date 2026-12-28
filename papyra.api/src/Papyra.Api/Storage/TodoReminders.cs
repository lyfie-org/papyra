using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Papyra.Api.Data;
using Papyra.Api.Models;

namespace Papyra.Api.Storage;

public sealed record TodoNotice(string EventId, string Subject, string Body);

public sealed record TodoPlan(IReadOnlyList<TodoNotice> Notices, bool Changed);

public static class TodoReminderPlanner
{
    public const int OverdueWindowDays = 30;
    public const int NudgeGraceMinutes = 60;
    public const int ListedItems = 8;
    public const int KeepDays = OverdueWindowDays + 15;

    public static TodoPlan Plan(
        IReadOnlyList<DueTodo> open, ReminderState state, DateTime localNow, DateOnly today, string digestTime, DateTimeOffset nowUtc)
    {
        var notices = new List<TodoNotice>();
        var changed = false;
        var stamp = nowUtc.UtcDateTime.ToString("O", CultureInfo.InvariantCulture);

        var nudges = new List<DueTodo>();
        foreach (var item in open)
        {
            if (item.Checked || item.DueTime is null) continue;
            if (!DateOnly.TryParseExact(item.Due, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)) continue;
            if (!TimeOnly.TryParseExact(item.DueTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) continue;
            var at = day.ToDateTime(time);
            if (localNow < at || localNow >= at.AddMinutes(NudgeGraceMinutes)) continue;
            var key = ReminderLedger.Key(item.NoteId, item.Text, item.Due, "t" + item.DueTime);
            if (!state.Sent.TryAdd(key, stamp)) continue;
            nudges.Add(item);
            changed = true;
        }
        if (nudges.Count > 0)
            notices.Add(new TodoNotice(NotificationCatalog.TodoDueNow,
                nudges.Count == 1 ? "A to-do is due now" : $"{nudges.Count} to-dos are due now",
                Body("Due now:", nudges, i => $"{i.Text} ({i.DueTime})")));

        var todayKey = JournalClock.Format(today);
        var digestAt = today.ToDateTime(TimeOnly.ParseExact(digestTime, "HH:mm", CultureInfo.InvariantCulture));
        if (localNow >= digestAt && state.DigestDay != todayKey)
        {
            state.DigestDay = todayKey;
            changed = true;

            var dueToday = open.Where(i => !i.Checked && i.Due == todayKey).ToList();
            if (dueToday.Count > 0)
                notices.Add(new TodoNotice(NotificationCatalog.TodoDueToday,
                    dueToday.Count == 1 ? "1 to-do due today" : $"{dueToday.Count} to-dos due today",
                    Body("Due today:", dueToday, i => i.DueTime is null ? i.Text : $"{i.Text} ({i.DueTime})")));

            var oldest = JournalClock.Format(today.AddDays(-OverdueWindowDays));
            var overdue = new List<DueTodo>();
            foreach (var item in open)
            {
                if (item.Checked || string.CompareOrdinal(item.Due, todayKey) >= 0 || string.CompareOrdinal(item.Due, oldest) < 0) continue;
                if (state.Sent.TryAdd(ReminderLedger.Key(item.NoteId, item.Text, item.Due, "o"), stamp)) overdue.Add(item);
            }
            if (overdue.Count > 0)
                notices.Add(new TodoNotice(NotificationCatalog.TodoOverdue,
                    overdue.Count == 1 ? "1 overdue to-do" : $"{overdue.Count} overdue to-dos",
                    Body("Overdue:", overdue, i => $"{i.Text} (was due {i.Due})")));
        }

        if (changed) ReminderLedger.Prune(state, today, KeepDays);
        return new TodoPlan(notices, changed);
    }

    private static string Body(string heading, IReadOnlyList<DueTodo> items, Func<DueTodo, string> line)
    {
        var lines = items.Take(ListedItems)
            .Select(i => "• " + line(i) + (i.SharedBy is null ? "" : $" — shared by {i.SharedBy}"))
            .ToList();
        if (items.Count > ListedItems) lines.Add($"…and {items.Count - ListedItems} more.");
        var where = items.Any(i => i.SharedBy is not null) ? "Open Papyra to see them." : "Open To Do in Papyra to see them.";
        return heading + "\n" + string.Join('\n', lines) + "\n\n" + where;
    }
}

public interface ITodoReminderSink
{
    void Send(User user, string eventId, string subject, string body);
}

public sealed class EmailTodoReminderSink(EmailSender email) : ITodoReminderSink
{
    public void Send(User user, string eventId, string subject, string body) =>
        email.NotifyInBackground(user, eventId, subject, body);
}

public sealed class TodoReminderService(
    VaultState state, TodoDueIndex index, ReminderLedger ledger, TodoSettings settings, JournalSettings journal,
    IServiceScopeFactory scopes, ITodoReminderSink sink, ILogger<TodoReminderService> logger)
{
    public async Task<int> SweepAsync(DateTimeOffset now, CancellationToken ct)
    {
        var sent = 0;
        var shared = await SharedListsAsync(now, ct);
        foreach (var uid in state.Users.Union(shared.Keys).ToList())
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var open = Open(uid, shared);
                if (open.Count == 0 || !int.TryParse(uid, out var id)) continue;

                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, ct);
                if (user is null || user.DisabledUtc is not null) continue;

                var dayStartsAt = journal.Read(uid).DayStartsAt;
                var local = TimeZoneInfo.ConvertTime(now, JournalClock.ZoneOrUtc(user.TimeZone)).DateTime;
                var today = JournalClock.Today(now, user.TimeZone, dayStartsAt);
                var digestTime = settings.Read(uid).DigestTime;

                var plan = ledger.With(uid, st =>
                {
                    var p = TodoReminderPlanner.Plan(open, st, local, today, digestTime, now);
                    return (p, p.Changed);
                });
                foreach (var notice in plan.Notices)
                {
                    sink.Send(user, notice.EventId, notice.Subject, notice.Body);
                    sent++;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "To-do reminders skipped for user {User}", uid);
            }
        }
        return sent;
    }

    private sealed record SharedList(string OwnerId, string OwnerName, string NoteId);

    // Who has been given which list, by the person receiving it. Only live person shares count.
    private async Task<Dictionary<string, List<SharedList>>> SharedListsAsync(DateTimeOffset now, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await db.Shares.AsNoTracking().Live(now.UtcDateTime)
            .Where(s => s.Kind == "user" && s.GranteeUserId != null)
            .Join(db.Users, s => s.OwnerId, u => u.Id,
                (s, u) => new { s.OwnerId, s.NoteId, Grantee = s.GranteeUserId!.Value, u.Name, u.Username })
            .ToListAsync(ct);
        return rows
            .GroupBy(r => r.Grantee.ToString(CultureInfo.InvariantCulture))
            .ToDictionary(
                g => g.Key,
                g => g.Select(r => new SharedList(
                    r.OwnerId.ToString(CultureInfo.InvariantCulture),
                    string.IsNullOrWhiteSpace(r.Name) ? r.Username : r.Name,
                    r.NoteId)).ToList());
    }

    // A person's own dated items, plus those on lists shared with them. A shared item's id carries
    // its owner, because two people's lists can have the same note id.
    private IReadOnlyList<DueTodo> Open(string uid, Dictionary<string, List<SharedList>> shared)
    {
        var own = index.ForUser(uid);
        if (!shared.TryGetValue(uid, out var lists)) return own;

        var all = own.ToList();
        foreach (var owner in lists.GroupBy(l => (l.OwnerId, l.OwnerName)))
        {
            var ids = owner.Select(l => l.NoteId).ToHashSet(StringComparer.Ordinal);
            all.AddRange(index.ForShared(owner.Key.OwnerId, ids).Select(i => i with
            {
                NoteId = $"{owner.Key.OwnerId}/{i.NoteId}",
                SharedBy = owner.Key.OwnerName,
            }));
        }
        all.Sort(TodoDueIndex.Compare);
        return all;
    }
}

public sealed class TodoReminderJob(TodoReminderService service, TimeProvider clock, JobRegistry registry) : PeriodicJob(registry)
{
    protected override string JobId => "todo-reminders";
    protected override string JobName => "To-do reminders";
    protected override string JobDescription =>
        "Sends the morning summary of to-dos due today, the one-time note about overdue ones, and the nudge at an item's own time, to the people who switched those on.";
    protected override TimeSpan Interval => TimeSpan.FromMinutes(1);

    protected override async Task<string?> RunOnceAsync(CancellationToken ct)
    {
        var sent = await service.SweepAsync(clock.GetUtcNow(), ct);
        return sent == 0 ? null : $"{sent} reminder{(sent == 1 ? "" : "s")} sent";
    }
}
