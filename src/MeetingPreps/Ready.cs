using System.Globalization;
using System.Text.Json.Nodes;
using M365Graph;
using PyCompat;

namespace MeetingPreps;

/// <summary>`ready` (1.13.0): the preps written and waiting for the rest of today (meetings that haven't started) and
/// the next working day, as one line for a morning briefing, or as JSON. Preps and their pre-reads only: a document
/// (a weekly update, a leave pack) is a draft to act on, and goes to the review queue instead. It only reads: the
/// calendar (or its last good copy, as `plan` does) and the preps' files.
/// <code>
/// Preps ready: today 2 (Sam 1:1 11:00, Pat 1:1 14:00 + pre-read); Thu 12 Nov 1. Updated since written: Sam 1:1 (transcript, 09:12).
/// </code></summary>
public static class Ready
{
    /// <summary>One prep that's there: its meeting, its file (and pre-read, if one was written), and its newest update.</summary>
    public sealed record Prep(PlanRow Plan, string Path, string? Preread, int Updates, DateTime? UpdatedAt, string? UpdateFrom, string? UpdateSource);

    public sealed record Found(DateOnly Today, DateOnly Next, List<Prep> Later, List<Prep> NextDay, DateTime? CalendarFrom);

    private static readonly System.Text.RegularExpressions.Regex Block = new(@"(?m)^> \*\*Update ",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>The preps that exist for meetings later today and on the next working day, in start order.</summary>
    public static Found Gather(Config config, Engine engine, Clock clock)
    {
        var now = clock.Now();
        var zone = PlanJson.Zone(config, clock);
        var today = DateOnly.FromDateTime(now);
        var next = Planner.NextWorkingDay(today);
        var later = new List<Prep>();
        var nextDay = new List<Prep>();
        foreach (var row in engine.Plans(today, next.DayNumber - today.DayNumber + 1))
        {
            if (row.File is null || engine.IsDocument(row))
                continue;
            var start = PyTime.FromIso(row.Start);
            var day = DateOnly.FromDateTime(start);
            var list = day == today && start > now ? later : day == next ? nextDay : null;
            var path = engine.Target(row);
            if (list is null || !File.Exists(path))
                continue;
            string? preread = null;
            if (row.Companion is { Length: > 0 } companion && PyPath.Pure(System.IO.Path.Combine(config.Output, companion)) is var second
                && File.Exists(second))
                preread = second;
            string? text;
            try
            {
                text = PrepFile.Load(path).Text;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                text = null;
            }
            var newest = text is null ? null : PrepFile.NewestUpdate(text);
            var changed = TimeZoneInfo.ConvertTimeFromUtc(File.GetLastWriteTimeUtc(path), zone);
            list.Add(new Prep(row, path, preread, text is null ? 0 : Block.Count(text),
                text is null ? null : PrepFile.UpdatedAt(text, changed, start), newest?.From, newest?.Source));
        }
        return new Found(today, next, later, nextDay, engine.CalendarFrom);
    }

    /// <summary>"Tue 1 Dec".</summary>
    public static string Day(DateOnly day) =>
        $"{PyTime.Strftime(day, "%a")} {day.Day.ToString(CultureInfo.InvariantCulture)} {PyTime.Strftime(day, "%b")}";

    private static string Hhmm(string start) => start.Length >= 16 ? start[11..16] : start;

    /// <summary>The one line, for a briefing.</summary>
    public static string Text(Found found)
    {
        var line = new List<string>();
        if (found.Later.Count == 0 && found.NextDay.Count == 0)
            line.Add($"No preps ready for the rest of today or {Day(found.Next)}.");
        else
        {
            var today = found.Later.Count == 0 ? "today none"
                : $"today {found.Later.Count} ({string.Join(", ", found.Later.Select(p => $"{p.Plan.Subject} {Hhmm(p.Plan.Start)}{(p.Preread is not null ? " + pre-read" : "")}"))})";
            line.Add($"Preps ready: {today}; {Day(found.Next)} {(found.NextDay.Count == 0 ? "none" : found.NextDay.Count.ToString(CultureInfo.InvariantCulture))}.");
            var updated = found.Later.Concat(found.NextDay).Where(p => p.UpdatedAt is not null).ToList();
            if (updated.Count > 0)
                line.Add("Updated since written: "
                         + string.Join(", ", updated.Select(p => $"{p.Plan.Subject} ({p.UpdateSource}, {p.UpdatedAt!.Value.ToString("HH:mm", CultureInfo.InvariantCulture)})"))
                         + ".");
        }
        if (found.CalendarFrom is { } from)
            line.Add($"(From the calendar as read {PyTime.Strftime(from, "%a %d %b %H:%M")}: meeting changes since may be missing.)");
        return string.Join(" ", line);
    }

    /// <summary>The same, for another program: times with their UTC offset, as `plan --json` gives them; updatedAt local
    /// yyyy-MM-ddTHH:mm, as there.</summary>
    public static JsonObject Json(Config config, Found found, Clock clock)
    {
        var zone = PlanJson.Zone(config, clock);
        JsonObject Prep(Prep p) => new()
        {
            ["subject"] = p.Plan.Subject,
            ["start"] = PlanJson.Offset(zone, PyTime.FromIso(p.Plan.Start)),
            ["kind"] = p.Plan.Kind,
            ["with"] = p.Plan.With,
            ["series"] = p.Plan.Series,
            ["path"] = config.Relative(p.Path).Replace('\\', '/'),
            ["preread"] = p.Preread is { } preread ? config.Relative(preread).Replace('\\', '/') : null,
            ["updates"] = p.Updates,
            ["updatedAt"] = p.UpdatedAt is { } at ? PlanJson.Local(at) : null,
            ["updateSource"] = p.UpdateSource,
            ["updateFrom"] = p.UpdateFrom,
        };
        JsonObject Day(DateOnly day, List<Prep> preps) => new()
        {
            ["date"] = PyTime.Iso(day),
            ["preps"] = new JsonArray(preps.Select(p => (JsonNode?)Prep(p)).ToArray()),
        };
        return new JsonObject
        {
            ["generated"] = TimeZoneInfo.ConvertTime(clock.NowUtc(), zone).ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture),
            ["calendarFrom"] = found.CalendarFrom is { } read ? PlanJson.Offset(zone, read) : null,
            ["today"] = Day(found.Today, found.Later),
            ["next"] = Day(found.Next, found.NextDay),
            ["text"] = Text(found),
        };
    }

    /// <summary>The command: 0 with the line (or JSON) printed; 1 when the calendar can't be read and there's no recent
    /// copy, 2 for a sign-in needed, each said in one line (on stdout as text, so a briefing shows it; on stderr with
    /// --json, so stdout is only ever JSON).</summary>
    public static int Run(Config config, Engine engine, Clock clock, bool json, TextWriter output, TextWriter error, Action<string> log)
    {
        try
        {
            var found = Gather(config, engine, clock);
            output.Write((json ? PlanJson.Text(Json(config, found, clock)) : Text(found)).Replace("\n", Environment.NewLine) + Environment.NewLine);
            output.Flush();
            return 0;
        }
        catch (Exception failure) when (failure is CalendarUnavailableException or SignInNeededException)
        {
            var signIn = failure is SignInNeededException;
            log($"ready: {(signIn ? "sign-in needed: " : "")}{failure.Message}");
            var line = $"Preps ready: unknown, {(signIn ? "a Microsoft sign-in is needed (meeting-preps sign-in)" : PyStr.Strip(failure.Message).TrimEnd('.'))}.";
            var to = json ? error : output;
            to.Write(line + Environment.NewLine);
            to.Flush();
            return signIn ? 2 : 1;
        }
    }
}
