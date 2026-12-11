using System.Text.Json.Nodes;
using PyCompat;

namespace MeetingPreps;

/// <summary>Which meetings get a prep, and when it's written.
///
/// Every meeting in the calendar is sorted into prep (a 1:1 with someone in [person], or a [series] meeting by its
/// exact subject), unsure (a 1:1 with someone the settings don't name) and skip (group meetings, your own blocks,
/// all-day markers, free, cancelled or declined). **A 1:1 is a meeting with exactly one other person**; meeting
/// rooms don't count. Timing, series prepped when declined, leave days and absorbed meetings are as the Python's
/// planner.py describes them.
///
/// Times are wall-clock times as Graph gives them in the settings' time zone, compared as they are, with no zone
/// arithmetic (as the Python's naive datetimes).</summary>
public static class Planner
{
    public static readonly string[] Days = ["Mon", "Tue", "Wed", "Thu", "Fri", "Sat", "Sun"];

    /// <summary>What a plan needs of each event.</summary>
    public const string EventFields =
        "subject,start,end,attendees,organizer,isCancelled,showAs,responseStatus,isAllDay,webLink,location,isOnlineMeeting,onlineMeeting,type";

    /// <summary>What the leave rules need of each event (1.15.0): no links, places or join details, for the wider read.</summary>
    public const string LeaveFields = "subject,start,end,attendees,organizer,isCancelled,showAs,responseStatus,isAllDay,categories";

    /// <summary>The calendar for days from start, in the settings' time zone.</summary>
    public static List<JsonObject> Events(IGraph graph, Config config, DateOnly start, int days, string select = EventFields)
    {
        var query = PyMore.UrlEncode([
            ("startDateTime", $"{PyTime.Iso(start)}T00:00:00"),
            ("endDateTime", $"{PyTime.Iso(start.AddDays(days))}T00:00:00"),
            ("$top", "200"), ("$orderby", "start/dateTime"),
            ("$select", select),
        ]);
        var headers = new Dictionary<string, string> { ["Prefer"] = $"outlook.timezone=\"{config.TimeZone}\"" };
        return graph.Pages($"/me/calendarView?{query}", headers).Select(e => (JsonObject)e!).ToList();
    }

    public static DateOnly PreviousWorkingDay(DateOnly day)
    {
        day = day.AddDays(-1);
        while (PyTime.Weekday(day) >= 5)
            day = day.AddDays(-1);
        return day;
    }

    public static DateOnly NextWorkingDay(DateOnly day)
    {
        day = day.AddDays(1);
        while (PyTime.Weekday(day) >= 5)
            day = day.AddDays(1);
        return day;
    }

    public static DateTime At(DateOnly day, string hhmm) => day.ToDateTime(TimeOnly.FromTimeSpan(PyTime.TimeFromIso(hhmm)));

    /// <summary>The Monday a weekly document is filed under: that day if it's a Monday, else the coming Monday.</summary>
    public static DateOnly WeekOf(DateOnly day) => day.AddDays((7 - PyTime.Weekday(day)) % 7);

    /// <summary>The Monday of the day's own week: that day if it's a Monday, else the Monday before.</summary>
    public static DateOnly WeekStart(DateOnly day) => day.AddDays(-PyTime.Weekday(day));

    /// <summary>The most recent prep of the same kind for an EARLIER meeting, searched recursively (archives count).
    /// Not one for this meeting: during a side-by-side trial another tool's prep for the same meeting exists, and
    /// modelling on it copies it (10 Nov 2026). A series with its own folder is searched there, and only there (not in
    /// its subfolders, which may hold other people's documents named the same way).</summary>
    public static string? LastPrep(Config config, string pattern, DateOnly before, string? folder = null)
    {
        var glob = pattern.Replace("{date}", "*").Replace("{week}", "*").Replace("{monday}", "*").Replace("{slug}", "*")
            .Replace("{first_day}", "*").Replace("{last_day}", "*").Replace("{return_day}", "*")
            .Replace("{last_month}", "*").Replace("{month}", "*");
        if (folder is not null)
        {
            if (!Directory.Exists(folder))
                return null;
            var name = glob.Split('/', '\\')[^1];
            var mine = Directory.EnumerateFiles(folder)
                .Where(p => Glob(Path.GetFileName(p), name) && DatePrefix(Path.GetFileName(p))
                            && string.CompareOrdinal(PyStr.Head(Path.GetFileName(p), 10), PyTime.Iso(before)) < 0)
                .OrderBy(p => Path.GetFileName(p), PyStr.Order)
                .ToList();
            return mine.Count > 0 ? config.Relative(mine[^1]) : null;
        }
        if (!Directory.Exists(config.History))
            return null;
        var cutoff = PyTime.Iso(before);
        // rglob("a/b*") is glob("**/a/b*"): the pattern's parts against the last parts of the path, one by one. A file
        // name in a subfolder ("peers/{date}-x.md") has more than one part (found by the 0.1.1 fuzz, 13 Nov 2026).
        var parts = glob.Split('/', '\\').Where(p => p.Length > 0 && p != ".").ToArray();
        var root = config.History.TrimEnd('\\', '/').Length + 1;
        var found = Walk(config.History)
            .Where(p =>
            {
                var path = p[root..].Split('\\', '/');
                return path.Length >= parts.Length && parts.Select((g, i) => Glob(path[path.Length - parts.Length + i], g)).All(m => m);
            })
            .Where(p => DatePrefix(Path.GetFileName(p)) && string.CompareOrdinal(PyStr.Head(Path.GetFileName(p), 10), cutoff) < 0)
            .OrderBy(p => Path.GetFileName(p), PyStr.Order)
            .ToList();
        return found.Count > 0 ? config.Relative(found[^1]) : null;
    }

    /// <summary>A name starting with a date, or (1.18.0) a month: a monthly document is "2026-11.md".</summary>
    private static bool DatePrefix(string name) =>
        PyRegex.Get(@"\d{4}-\d{2}").MatchStart(name) is not null;

    /// <summary>pathlib's rglob: everything under the folder, files and folders, without following links.</summary>
    private static IEnumerable<string> Walk(string folder)
    {
        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(folder).ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            yield break;
        }
        foreach (var entry in entries)
        {
            yield return entry;
            var attributes = File.GetAttributes(entry);
            if (attributes.HasFlag(FileAttributes.Directory) && !attributes.HasFlag(FileAttributes.ReparsePoint))
                foreach (var inner in Walk(entry))
                    yield return inner;
        }
    }

    /// <summary>A file name against a glob of literal text and "*", ignoring case (Windows).</summary>
    internal static bool Glob(string name, string glob)
    {
        var regex = "\\A" + string.Join(".*", glob.Split('*').Select(System.Text.RegularExpressions.Regex.Escape)) + "\\z";
        return System.Text.RegularExpressions.Regex.IsMatch(name, regex,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant
            | System.Text.RegularExpressions.RegexOptions.Singleline);
    }

    private static DateTime Due(Config config, Entry entry, DateTime begins)
    {
        var day = DateOnly.FromDateTime(begins);
        if (entry.AlwaysDayBeforeAt is { } always)
            return At(PreviousWorkingDay(day), always);
        if (entry.DuePreviousWorkingDayAt is { } previous)
            return At(PreviousWorkingDay(day), previous);
        if (entry.DueSameDayAt is { } same)   // and at least an hour before it starts
        {
            var a = At(day, same);
            var b = begins.AddHours(-1);
            return a <= b ? a : b;
        }
        if (begins.TimeOfDay < PyTime.TimeFromIso(config.FirstThingBefore))
            return At(PreviousWorkingDay(day), config.DayBeforeAt);
        return At(day, config.OnTheDayAt);
    }

    private static string Field(JsonNode? node, string key) => node is JsonObject o && o[key] is JsonValue v ? Py.Str(v) : "";

    private static string? Optional(JsonObject o, string key) => o[key] is JsonValue v ? Py.Str(v) : null;

    private static DateTime Time19(JsonObject e, string key) => PyTime.FromIso(PyStr.Head(Py.Str(e[key]!["dateTime"]), 19));

    internal static bool IsRoom(string name) => PyRegex.Get("(?i)mtg room|room ").MatchStart(name) is not null;

    /// <summary>The meeting's other people: its attendees' names, without you, rooms and other resources.</summary>
    public static List<string> Others(Config config, JsonObject e)
    {
        var others = new List<string>();
        foreach (var a in e["attendees"] as JsonArray ?? [])
        {
            var address = a?["emailAddress"];
            // An attendee with no name counts as an empty name (the Python stopped the whole plan on one).
            var name = Field(address, "name");
            if (Optional((JsonObject)a!, "type") == "resource" || name == config.Me
                || Field(address, "address").ToLowerInvariant() == config.Email || IsRoom(name))
                continue;
            others.Add(name);
        }
        return others;
    }

    /// <summary>A meeting's row in the plan, carrying the calendar event it came from (for `plan --json`).</summary>
    public static PlanRow Classify(Config config, JsonObject e) => Classify(config, e, putBack: false);

    /// <summary>putBack: a series' weekly slot put back after a decline (made up, with no organiser), which belongs to
    /// the series by construction, so its organiser isn't asked.</summary>
    private static PlanRow Classify(Config config, JsonObject e, bool putBack)
    {
        var row = ClassifyEvent(config, e, putBack);
        row.Event = e;
        return row;
    }

    /// <summary>organiser (1.19.0): whether a series claims this event, by its organiser's display name or address
    /// (either will do, case ignored), as meeting-summaries' [[share]] organiser matches. An event with no organiser
    /// never does. A series without the setting claims every event with its subject, as before.</summary>
    internal static bool OrganisedBy(Entry series, JsonObject? e)
    {
        if (series.Organiser is null)
            return true;
        if (e?["organizer"] is not JsonObject org || org["emailAddress"] is not JsonObject address)
            return false;
        var pattern = PyRegex.Get(series.Organiser, ignoreCase: true);
        var name = Field(address, "name");
        var mail = Field(address, "address");
        return (name.Length > 0 && pattern.IsMatch(name)) || (mail.Length > 0 && pattern.IsMatch(mail));
    }

    /// <summary>Who organised an event, for a skip's reason.</summary>
    private static string OrganiserText(JsonObject e)
    {
        var address = e["organizer"]?["emailAddress"];
        var name = Field(address, "name");
        var mail = Field(address, "address");
        return name.Length > 0 ? $"organised by {name}" : mail.Length > 0 ? $"organised by {mail}" : "no organiser";
    }

    private static PlanRow ClassifyEvent(Config config, JsonObject e, bool putBack)
    {
        var begins = Time19(e, "start");
        var ends = Time19(e, "end");
        var subject = Py.Truthy(e["subject"]) ? Py.Str(e["subject"]) : "(no subject)";
        var row = new PlanRow(PyTime.Iso(begins, "minutes"), PyTime.Strftime(ends, "%H:%M"), subject);
        var others = Others(config, e);
        if (Py.Truthy(e["isCancelled"]))
            return Skip(row, "cancelled");
        if (Py.Truthy(e["isAllDay"]) || begins == ends)
            return Skip(row, "all-day or marker");
        var series = config.Series(subject);
        var notSeries = "";   // why a series with this subject didn't claim it, added to a skip's reason
        if (series is not null && !putBack && !OrganisedBy(series, e))
        {
            notSeries = $" (not the {subject} series: {OrganiserText(e)})";
            series = null;   // someone else's meeting with the same subject, classified as any other
        }
        if (series is { OwnBlock: true } && !OwnBlock(config, e, others))
            series = null;   // the same subject with other people in it is a meeting, classified as any other
        var showAs = Optional(e, "showAs");
        var declined = Field(e["responseStatus"], "response") == "declined" || showAs is "free" or "oof";
        if (declined && series is null)
            return Skip(row, $"shown as {showAs ?? "None"}{notSeries}");
        var day = DateOnly.FromDateTime(begins);
        if (series is not null)
        {
            if (declined && !series.OwnBlock)   // a block of your own shown as free is still yours to write in
                row.NotAttending = "declined";
            var file = PyMore.Format(series.File, new Dictionary<string, string>
            {
                ["date"] = PyTime.Iso(day), ["week"] = PyTime.Iso(WeekOf(day)), ["monday"] = PyTime.Iso(WeekStart(day)),
            });
            var plan = row.Copy();
            plan.Decision = "prep";
            plan.Kind = series.Kind;
            plan.With = null;
            plan.Series = subject;
            plan.Due = PyTime.Iso(Due(config, series, begins), "minutes");
            plan.File = file;
            if (series.Folder is not null)
                plan.Folder = series.Folder;
            plan.Exists = Exists(Path.Combine(series.Folder ?? config.Output, file));
            plan.Previous = LastPrep(config, series.File, day, series.Folder);
            return plan;
        }
        if (others.Count == 0)
            return Skip(row, $"your own block{notSeries}");
        if (others.Count > 1)
            return Skip(row, $"group, {others.Count + 1} people{notSeries}");
        var with = config.Aliases.GetValueOrDefault(others[0], others[0]);
        var person = config.Person(with);
        if (person is null)
        {
            var unsure = row.Copy();
            unsure.Decision = "unsure";
            unsure.Why = $"1:1 with {others[0]}, who isn't in the settings{notSeries}";
            unsure.With = others[0];
            return unsure;
        }
        var values = new Dictionary<string, string> { ["date"] = PyTime.Iso(day), ["slug"] = person.Slug };
        var prep = row.Copy();
        prep.Decision = "prep";
        prep.Kind = person.Kind;
        prep.With = with;
        prep.Due = PyTime.Iso(Due(config, person, begins), "minutes");
        // their earlier preps: this person's, not anyone's whose file has the same shape ({slug} is theirs)
        var theirs = person.Slug.Length > 0 ? person.File.Replace("{slug}", person.Slug, StringComparison.Ordinal) : person.File;
        if (IsOneOff(e))
        {
            // 1.17.0: a meeting with them that isn't their regular series is named for the meeting, gets the
            // single-topic kind if there is one, and no companion (a pre-read is for the regular 1:1)
            prep.OneOff = true;
            prep.File = OneOffFile(config, with, person, subject, day);
            var kind = person.SingleTopicKind ?? config.SingleTopicKind;
            if (kind is { Length: > 0 })
                prep.Kind = kind;
            prep.Exists = Exists(Path.Combine(config.Output, prep.File));
            prep.Previous = LastPrep(config, theirs, day);
            return prep;
        }
        prep.File = PyMore.Format(person.File, values);
        prep.Exists = Exists(Path.Combine(config.Output, prep.File));
        prep.Previous = LastPrep(config, theirs, day);
        if (config.Kinds[person.Kind].Companion is { Length: > 0 } companion)
            prep.Companion = PyMore.Format(companion, values);
        return prep;
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    /// <summary>A single event, not an occurrence of a recurring series (Graph's type "singleInstance"). An event
    /// without a type (a calendar copy from before 1.17.0, a weekly slot put back) counts as regular, as before.</summary>
    internal static bool IsOneOff(JsonObject e) => Optional(e, "type") == "singleInstance";

    /// <summary>Words a meeting's subject has that say nothing about its topic, as slug parts.</summary>
    private static readonly string[][] Filler =
    [
        ["catch", "up"], ["catchup"], ["1", "2", "1"], ["121"], ["1", "to", "1"], ["1to1"], ["1", "1"], ["one", "to", "one"],
        ["meeting"], ["call"], ["with"], ["re"], ["fw"], ["fwd"], ["and"],
    ];

    /// <summary>The most a topic slug runs to, cut at a word boundary.</summary>
    public const int TopicLength = 40;

    /// <summary>Text as slug words: ASCII, lower case, split on anything not a letter or digit (accents dropped).</summary>
    internal static List<string> SlugWords(string text)
    {
        var plain = new System.Text.StringBuilder();
        foreach (var c in text)
        {
            var ch = char.ToLowerInvariant(c);
            if (ch is >= 'a' and <= 'z' or >= '0' and <= '9')
                plain.Append(ch);
            else if (Accented.IndexOf(ch) is var at and >= 0)
                plain.Append(Plain[at]);
            else if (ch == 'ß')
                plain.Append("ss");
            else
                plain.Append(' ');
        }
        return plain.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries).ToList();
    }

    // Latin letters with accents and their plain letters, position for position (the build's invariant globalization
    // has no Unicode decomposition to do this).
    private const string Accented = "àáâãäåāăąçćčďèéêëēėęěìíîïīįłñńňòóôõöøōőřśšşťùúûüūůűųýÿźżž";
    private const string Plain = "aaaaaaaaacccdeeeeeeeeiiiiiilnnnoooooooorssstuuuuuuuuyyzzz";

    /// <summary>A meeting's topic from its subject (1.17.0), as a slug: the names given (the person's and the owner's,
    /// each word) and filler ("catch up", "1-2-1", "meeting", "call", "with", "re", "fw"...) taken out, cut to about
    /// TopicLength at a word boundary. "" when nothing with a letter in it is left.</summary>
    public static string TopicSlug(string subject, IEnumerable<string> names)
    {
        var words = SlugWords(subject);
        var drop = names.SelectMany(SlugWords).ToHashSet(StringComparer.Ordinal);
        var kept = new List<string>();
        for (var i = 0; i < words.Count;)
        {
            var phrase = Filler.Where(f => i + f.Length <= words.Count && f.SequenceEqual(words.Skip(i).Take(f.Length)))
                .MaxBy(f => f.Length);
            if (phrase is not null)
            {
                i += phrase.Length;
                continue;
            }
            if (!drop.Contains(words[i]))
                kept.Add(words[i]);
            i++;
        }
        if (!kept.Any(w => w.Any(char.IsAsciiLetter)))
            return "";
        var slug = string.Join("-", kept);
        if (slug.Length <= TopicLength)
            return slug;
        var cut = slug.LastIndexOf('-', TopicLength);
        return cut > 0 ? slug[..cut] : slug[..TopicLength];
    }

    /// <summary>The file for a meeting with a listed person that isn't their regular series (1.17.0):
    /// {date}-{their slug}-{topic}-prep.md, or {date}-{their slug}-meeting-prep.md when the subject says nothing but
    /// names and filler. A second one with them the same day gets "-2" (PlanAll).</summary>
    public static string OneOffFile(Config config, string with, Entry person, string subject, DateOnly day)
    {
        var slug = person.Slug.Length > 0 ? person.Slug : string.Join("-", SlugWords(with));
        var names = config.AliasesInOrder.Where(a => a.Value == with).Select(a => a.Key).Append(with).Append(config.Me);
        var topic = TopicSlug(subject, names);
        return $"{PyTime.Iso(day)}-{slug}-{(topic.Length > 0 ? topic : "meeting")}-prep.md";
    }

    /// <summary>Two meetings named the same (two with someone on one day, on one topic): the second and later get "-2",
    /// "-3" before "-prep.md", in the plan's order (by start).</summary>
    internal static void Distinct(Config config, List<PlanRow> plan)
    {
        var taken = plan.Where(p => p.Decision == "prep" && !p.OneOff && p.File is not null).Select(p => p.File!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var p in plan.Where(p => p.Decision == "prep" && p.OneOff))
        {
            var file = p.File!;
            for (var n = 2; taken.Contains(file); n++)
                file = p.File![..^"-prep.md".Length] + $"-{n}-prep.md";
            taken.Add(file);
            if (file != p.File)
            {
                p.File = file;
                p.Exists = Exists(Path.Combine(config.Output, file));
            }
        }
    }

    /// <summary>One of your own blocks: nobody else in it, and (when the calendar says who organised it) organised by you.</summary>
    private static bool OwnBlock(Config config, JsonObject e, List<string> others)
    {
        if (others.Count > 0)
            return false;
        if (e["organizer"] is not JsonObject org || org["emailAddress"] is not JsonObject address)
            return true;
        return Optional(address, "name") == config.Me || Field(address, "address").ToLowerInvariant() == config.Email;
    }

    private static PlanRow Skip(PlanRow row, string why)
    {
        var skip = row.Copy();
        skip.Decision = "skip";
        skip.Why = why;
        return skip;
    }

    /// <summary>Days you're on leave: your own events (you organised them) whose subject matches leave_pattern. Not
    /// someone else's ("Kurt Holiday"), and not reminders ("Check team's remaining leave").</summary>
    public static HashSet<DateOnly> LeaveDays(Config config, IEnumerable<JsonObject> items)
    {
        var pattern = PyRegex.Get(config.LeavePattern, ignoreCase: true);
        var days = new HashSet<DateOnly>();
        foreach (var e in items)
        {
            var organiser = e["organizer"] is JsonObject org && org["emailAddress"] is JsonObject address ? address : new JsonObject();
            if (Optional(organiser, "name") != config.Me && Field(organiser, "address").ToLowerInvariant() != config.Email)
                continue;
            var subject = Py.Truthy(e["subject"]) ? Py.Str(e["subject"]) : "";
            if (Py.Truthy(e["isCancelled"]) || pattern.MatchStart(subject) is null)
                continue;
            var day = DateOnly.ParseExact(PyStr.Head(Py.Str(e["start"]!["dateTime"]), 10), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            var last = DateOnly.FromDateTime(Time19(e, "end").AddMinutes(-1));
            while (day <= last)
            {
                days.Add(day);
                day = day.AddDays(1);
            }
        }
        return days;
    }

    /// <summary>A series' usual weekly slot that isn't in the calendar (you declined it) is prepped anyway.</summary>
    public static List<PlanRow> MissingSeries(Config config, List<PlanRow> plan, DateOnly start, int days)
    {
        var added = new List<PlanRow>();
        foreach (var (subject, series) in config.SeriesInOrder)
        {
            foreach (var slot in series.Weekly)
            {
                var weekday = Array.IndexOf(Days, slot.Day);
                if (weekday < 0)
                    throw new ArgumentException($"'{slot.Day}' is not in list");
                for (var offset = 0; offset < days; offset++)
                {
                    var day = start.AddDays(offset);
                    var iso = PyTime.Iso(day);
                    // a row of this series' that day, not another organiser's meeting with the same subject (1.19.0)
                    if (PyTime.Weekday(day) != weekday
                        || plan.Any(p => p.Subject == subject && p.Start[..10] == iso && (p.Series == subject || OrganisedBy(series, p.Event))))
                        continue;
                    var row = Classify(config, new JsonObject
                    {
                        ["subject"] = subject, ["showAs"] = "busy", ["attendees"] = new JsonArray(),
                        ["start"] = new JsonObject { ["dateTime"] = $"{iso}T{slot.Start}:00" },
                        ["end"] = new JsonObject { ["dateTime"] = $"{iso}T{slot.End}:00" },
                    }, putBack: true);
                    row.NotAttending = "not in your calendar, so probably declined";
                    added.Add(row);
                }
            }
        }
        return added;
    }

    public static List<PlanRow> PlanAll(Config config, IReadOnlyList<JsonObject> items, DateOnly? start = null, int? days = null)
    {
        var plan = items.Select(e => Classify(config, e)).ToList();
        if (start is { } s && days is { } d && d != 0)
            plan = plan.Concat(MissingSeries(config, plan, s, d)).OrderBy(p => p.Start, PyStr.Order).ToList();
        Distinct(config, plan);
        var away = LeaveDays(config, items);
        foreach (var p in plan)
            if (p.Decision == "prep" && away.Contains(DateOnly.ParseExact(p.Start[..10], "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)))
                p.Skip("you're on leave");
        foreach (var p in plan)
        {
            var absorbs = config.Series(p.Series ?? "")?.Absorbs;
            if (absorbs is null)
                continue;
            foreach (var q in plan)
            {
                if (q.Subject == absorbs && q.Decision == "prep" && q.Start[..10] == p.Start[..10])
                {
                    q.Skip($"covered by the {p.Subject} prep");
                    p.Absorbed = (q.Subject, q.Start, q.End);
                }
            }
        }
        return plan;
    }

    /// <summary>The leave documents due in [start, start + days): for each series with `leave`, each period whose day
    /// (the first working day back, or the last before) falls in it. Written at due_same_day_at that day (default: the
    /// first run for the return, 09:00 for before), and still worth writing for the rest of that day.</summary>
    public static List<PlanRow> LeaveRows(Config config, IReadOnlyList<LeavePeriod> periods, DateOnly start, int days)
    {
        var rows = new List<PlanRow>();
        foreach (var (subject, series) in config.SeriesInOrder)
        {
            if (series.Leave is not { } side)
                continue;
            foreach (var p in periods)
            {
                if (side == "return" ? p.OpenEnd : p.OpenStart)
                    continue;
                var day = side == "return" ? p.ReturnDay : p.BeforeDay;
                if (day < start || day >= start.AddDays(days))
                    continue;
                var at = At(day, series.DueSameDayAt ?? (side == "return" ? "00:00" : "09:00"));
                var row = new PlanRow(PyTime.Iso(at, "minutes"), PyTime.Strftime(at, "%H:%M"), subject)
                {
                    Decision = "prep", Kind = series.Kind, With = null, Series = subject, Due = PyTime.Iso(at, "minutes"),
                    File = LeaveFile(series.File, day, p),
                };
                if (series.Folder is not null)
                    row.Folder = series.Folder;
                row.Exists = Exists(Path.Combine(series.Folder ?? config.Output, row.File!));
                row.Previous = LastPrep(config, series.File, day, series.Folder);
                row.Leave = p;
                rows.Add(row);
            }
        }
        return rows;
    }

    /// <summary>A leave document's file name: {date} (the day it's written for), {week}, {monday}, {first_day},
    /// {last_day} and {return_day}.</summary>
    public static string LeaveFile(string pattern, DateOnly day, LeavePeriod p) => PyMore.Format(pattern, new Dictionary<string, string>
    {
        ["date"] = PyTime.Iso(day), ["week"] = PyTime.Iso(WeekOf(day)), ["monday"] = PyTime.Iso(WeekStart(day)),
        ["first_day"] = PyTime.Iso(p.First), ["last_day"] = PyTime.Iso(p.Last), ["return_day"] = PyTime.Iso(p.ReturnDay),
    });

    /// <summary>The first weekday of a month (bank holidays aren't known: a run that day, or the next, writes it).</summary>
    public static DateOnly FirstWorkingDay(int year, int month)
    {
        var day = new DateOnly(year, month, 1);
        while (PyTime.Weekday(day) >= 5)
            day = day.AddDays(1);
        return day;
    }

    /// <summary>yyyy-mm for a day's month, and for the month before it.</summary>
    public static (string Month, string LastMonth) Months(DateOnly day) =>
        (PyTime.Strftime(day, "%Y-%m"), PyTime.Strftime(day.AddDays(1 - day.Day).AddMonths(-1), "%Y-%m"));

    /// <summary>A monthly document's file name: {date} (its day), {month} and {last_month}.</summary>
    public static string MonthlyFile(string pattern, DateOnly day)
    {
        var (month, last) = Months(day);
        return PyMore.Format(pattern, new Dictionary<string, string>
        {
            ["date"] = PyTime.Iso(day), ["month"] = month, ["last_month"] = last,
        });
    }

    /// <summary>The monthly documents (1.18.0) in [start, start + days): for each series with `monthly`, each month whose
    /// first working day falls in it, and this month's too if its day was in the last week and it isn't written yet (a
    /// laptop off that day, or a bank holiday, catches it up; settings new mid-month don't write a stale one). Written at
    /// due_same_day_at (07:00 by default).</summary>
    public static List<PlanRow> MonthlyRows(Config config, DateOnly start, int days)
    {
        var rows = new List<PlanRow>();
        var end = start.AddDays(days);
        foreach (var (subject, series) in config.SeriesInOrder)
        {
            if (!series.Monthly)
                continue;
            for (var month = new DateOnly(start.Year, start.Month, 1); month < end; month = month.AddMonths(1))
            {
                var day = FirstWorkingDay(month.Year, month.Month);
                if (day >= end)
                    continue;
                var file = MonthlyFile(series.File, day);
                var exists = Exists(Path.Combine(series.Folder ?? config.Output, file));
                if (day < start && (exists || day.AddDays(7) < start))
                    continue;   // this month's, written or over a week ago: nothing to plan
                var at = At(day, series.DueSameDayAt ?? "07:00");
                var row = new PlanRow(PyTime.Iso(at, "minutes"), PyTime.Strftime(at, "%H:%M"), subject)
                {
                    Decision = "prep", Kind = series.Kind, With = null, Series = subject, Due = PyTime.Iso(at, "minutes"), File = file,
                };
                if (series.Folder is not null)
                    row.Folder = series.Folder;
                row.Exists = exists;
                row.Previous = LastPrep(config, series.File, day, series.Folder);
                rows.Add(row);
            }
        }
        return rows;
    }

    public static string Show(List<PlanRow> plan, DateOnly start, int days)
    {
        static string When(string iso) => PyTime.Strftime(PyTime.FromIso(iso), "%a %d %b %H:%M");
        var lines = new List<string> { $"Prep plan, {PyTime.Strftime(start, "%a %d %b")} for {days} days. Nothing is written.\n" };
        var preps = plan.Where(p => p.Decision == "prep").ToList();
        lines.Add($"PREP ({preps.Count})");
        foreach (var p in preps)
        {
            var extra = (p.Companion is { Length: > 0 } c ? " + " + BaseName(c) : "") + (p.Exists ? " [already written]" : "");
            if (p.Leave is { } leave)
                extra += $" [leave {PyTime.Strftime(leave.First, "%a %d %b")} to {PyTime.Strftime(leave.Last, "%a %d %b")}, "
                         + $"{PyMore.FormatG(leave.Weekdays)} weekdays, back {PyTime.Strftime(leave.ReturnDay, "%a %d %b")}]";
            lines.Add($"  {When(p.Start)}  {p.Subject}  [{p.Kind}]\n      written {When(p.Due!)} -> {p.File}{extra}");
        }
        var unsure = plan.Where(p => p.Decision == "unsure").ToList();
        lines.Add($"\nUNSURE ({unsure.Count})");
        lines.AddRange(unsure.Select(p => $"  {When(p.Start)}  {p.Subject}: {p.Why}"));
        var skipped = plan.Where(p => p.Decision == "skip").ToList();
        lines.Add($"\nSKIP ({skipped.Count})");
        lines.AddRange(skipped.Select(p => $"  {When(p.Start)}  {p.Subject}: {p.Why}"));
        return string.Join("\n", lines);
    }

    /// <summary>PureWindowsPath(x).name.</summary>
    internal static string BaseName(string path)
    {
        var p = path.Replace('/', '\\').TrimEnd('\\');
        var cut = p.LastIndexOf('\\');
        var name = cut >= 0 ? p[(cut + 1)..] : p;
        return name.Length >= 2 && name[1] == ':' && cut < 0 ? name[2..] : name;
    }

    /// <summary>The plan's rows as the Python's `plan --json` printed them, json.dumps(plan, indent=2): kept for the
    /// parity scenarios. `plan --json` itself prints PlanJson's shape since 1.11.0.</summary>
    public static string Json(List<PlanRow> plan) => PyJson.Dump(new JsonArray(plan.Select(p => (JsonNode)p.Json.DeepClone()).ToArray()), 2);
}
