using System.Globalization;
using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using Papyra.Api.Data;
using Papyra.Api.Storage;

namespace Papyra.Api.Features;

public static class TodoEndpoints
{
    public const int DefaultLimit = 500;
    public const int MaxLimit = 2000;

    public static void MapTodos(this WebApplication app)
    {
        var g = app.MapGroup("/api/todos").RequireAuthorization().WithTags("To Do");
        g.MapGet("/due", Due).WithSummary("To-do items that have a due date")
            .WithDescription("Open items (add done=true for ticked ones) from the person's own to-do lists whose line ends in 📅 YYYY-MM-DD, soonest first. from and to (yyyy-MM-dd, both inclusive, both optional) bound the range; today is the person's today. Locked, archived and trashed lists are left out.");
        g.MapGet("/settings", ReadSettings).WithSummary("To-do reminder settings")
            .WithDescription("digestTime: when the morning summary of to-dos due today is sent (HH:mm, the person's own time zone).");
        g.MapPut("/settings", WriteSettings).WithSummary("Change the morning summary time")
            .WithDescription("{ digestTime: \"HH:mm\" }. 422 invalid for anything else. The person's own; API keys are refused.");
    }

    public sealed record TodoSettingsWrite(string? DigestTime);

    private static IResult ReadSettings(ClaimsPrincipal user, TodoSettings settings) =>
        Results.Ok(settings.Read(user.FindFirstValue(ClaimTypes.NameIdentifier)!));

    private static IResult WriteSettings(TodoSettingsWrite body, ClaimsPrincipal user, TodoSettings settings)
    {
        if (user.Identity?.AuthenticationType == "ApiKey")
            return Results.Json(new { error = "Reminder settings are the person's own.", code = "key_forbidden" }, statusCode: StatusCodes.Status403Forbidden);
        if (!TodoSettings.TryTime(body.DigestTime, out var time))
            return Results.UnprocessableEntity(new { error = "digestTime must be a time like 08:00.", code = "invalid" });
        return Results.Ok(settings.Write(user.FindFirstValue(ClaimTypes.NameIdentifier)!, new TodoPrefs { DigestTime = time }));
    }

    private static bool TryDay(string? raw, out DateOnly day) =>
        DateOnly.TryParseExact(raw, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    private static async Task<IResult> Due(
        string? from, string? to, bool? done, int? limit, ClaimsPrincipal user, AppDbContext db,
        TodoDueIndex index, JournalService journal, CancellationToken ct)
    {
        DateOnly fromDay = default, toDay = default;
        if (!string.IsNullOrEmpty(from) && !TryDay(from, out fromDay))
            return Results.UnprocessableEntity(new { error = "from must be a day like 2026-11-05.", code = "invalid" });
        if (!string.IsNullOrEmpty(to) && !TryDay(to, out toDay))
            return Results.UnprocessableEntity(new { error = "to must be a day like 2026-11-05.", code = "invalid" });
        if (!string.IsNullOrEmpty(from) && !string.IsNullOrEmpty(to) && fromDay > toDay)
            return Results.UnprocessableEntity(new { error = "from is after to.", code = "invalid" });
        if (limit is < 1 or > MaxLimit)
            return Results.UnprocessableEntity(new { error = $"limit must be 1 to {MaxLimit}.", code = "invalid" });

        var uid = user.FindFirstValue(ClaimTypes.NameIdentifier)!;
        var id = int.Parse(uid, CultureInfo.InvariantCulture);
        var zone = await db.Users.Where(u => u.Id == id).Select(u => u.TimeZone).FirstOrDefaultAsync(ct);
        var today = journal.Today(uid, zone);

        var fromKey = string.IsNullOrEmpty(from) ? null : JournalClock.Format(fromDay);
        var toKey = string.IsNullOrEmpty(to) ? null : JournalClock.Format(toDay);
        var inRange = index.ForUser(uid, done ?? false)
            .Where(t => (fromKey is null || string.CompareOrdinal(t.Due, fromKey) >= 0)
                     && (toKey is null || string.CompareOrdinal(t.Due, toKey) <= 0))
            .ToList();

        var max = limit ?? DefaultLimit;
        return Results.Ok(new
        {
            today = JournalClock.Format(today),
            from = fromKey,
            to = toKey,
            total = inRange.Count,
            truncated = inRange.Count > max,
            items = inRange.Take(max),
        });
    }
}
