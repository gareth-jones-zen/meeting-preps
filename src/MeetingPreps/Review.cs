using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClaudeHeadless;
using PyCompat;
using Frontmatter = BackgroundTools.Frontmatter.Frontmatter;

namespace MeetingPreps;

/// <summary>A prep's meeting, as its frontmatter (1.17.0) says: never read from the file's name.</summary>
public sealed record PrepMeeting(string Path, string Rel, DateTime Start, DateTime End, string Subject, string Kind, string? Person,
    string? Series, string? EventId, bool Attending)
{
    public DateOnly Day => DateOnly.FromDateTime(Start);

    /// <summary>The person, or the series.</summary>
    public string Who => Person ?? Series ?? "";

    /// <summary>A same-day meeting the prep folded in (absorbs, 1.21.0): its subject, start and end, from the prep's
    /// frontmatter; null when it folded in none (or was written before 1.21.0).</summary>
    public string? Absorbed { get; init; }

    public DateTime AbsorbedStart { get; init; }
    public DateTime AbsorbedEnd { get; init; }

    /// <summary>score: no in the prep's frontmatter (1.21.0): the owner's word that this one is never scored.</summary>
    public bool NoScore { get; init; }
}

/// <summary>A prep's records (1.21.0): its own meeting's, and those of a meeting it folded in (absorbs), each a file once.</summary>
public sealed record MeetingRecords(List<string> Transcripts, List<string> Others, List<string> AbsorbedTranscripts, List<string> AbsorbedOthers)
{
    public bool Own => Transcripts.Count + Others.Count > 0;
    public bool OfAbsorbed => AbsorbedTranscripts.Count + AbsorbedOthers.Count > 0;
    public List<string> AllTranscripts => Transcripts.Concat(AbsorbedTranscripts).Order(StringComparer.OrdinalIgnoreCase).ToList();
    public List<string> AllOthers => Others.Concat(AbsorbedOthers).Order(StringComparer.OrdinalIgnoreCase).ToList();
}

/// <summary>The review that runs itself (1.18.0), with [score] enabled:
///
/// 1. **A scorecard per recorded meeting.** When a meeting that had a prep has a record (a transcript, or by the next
///    morning a summary or notes), one `score` job goes on the Claude queue; it compares the two and saves a short record
///    under [score] folder/YYYY-MM/ with the prep's name. Nobody is told: it's committed, never queued for review.
/// 2. **Checks without a model** after each prep is written: words against its kind's budget, the top section's length,
///    table rows carried in three preps running, a need-to-know term in a group prep; and, each run, a prep whose meeting
///    is no longer in the calendar. One review item per kind of breach, its list growing; never a notification.
/// 3. **The next prep reads the last three scorecards** for its person or series.
/// 4. **A meeting with no record by the next morning** is asked about once (a review item), for a kind with
///    ask_if_unrecorded (the default), if the calendar shows it happened.
///
/// The monthly review (layer 5) is a monthly document series; the owner's call (6) is the review queue's guide.</summary>
public sealed partial class Engine
{
    // ---- finding preps and their records ------------------------------------------------------------------

    private static readonly Regex DatedName = new(@"\A\d{4}-\d{2}-\d{2}", RegexOptions.CultureInvariant);

    /// <summary>A prep's meeting from its frontmatter, or null for a file without one (a document, a prep from before
    /// 1.17.0, a file that can't be read).</summary>
    public PrepMeeting? ReadMeeting(string path)
    {
        BackgroundTools.Frontmatter.FrontmatterHeader head;
        try
        {
            head = Frontmatter.Read(PyStr.ReadText(path));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return null;
        }
        if (!head.HasHeader || head.Get("kind") is not { Length: > 0 } kind
            || !DateTime.TryParseExact(head.Get("start"), "yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start))
            return null;
        var end = TimeOnly.TryParseExact(head.Get("end"), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var e)
            ? start.Date + e.ToTimeSpan() : start;
        if (end < start)
            end = start;
        string? Opt(string key) => head.Get(key) is { Length: > 0 } v ? v : null;
        DateTime At(string key, DateTime otherwise) =>
            TimeOnly.TryParseExact(head.Get(key), "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var t) ? start.Date + t.ToTimeSpan() : otherwise;
        var absorbedStart = At("absorbed-start", start);
        var absorbedEnd = At("absorbed-end", absorbedStart);
        return new PrepMeeting(PyPath.Resolve(path), Config.Relative(path), start, end, head.Get("subject"), kind, Opt("person"), Opt("series"),
            Opt("event-id"), !string.Equals(head.Get("attending"), "no", StringComparison.OrdinalIgnoreCase))
        {
            Absorbed = Opt("absorbed"), AbsorbedStart = absorbedStart, AbsorbedEnd = absorbedEnd < absorbedStart ? absorbedStart : absorbedEnd,
            NoScore = string.Equals(head.Get("score"), "no", StringComparison.OrdinalIgnoreCase),
        };
    }

    /// <summary>Whether the prep at this path says score: no (false for one that isn't there or can't be read).</summary>
    private static bool NoScore(string path)
    {
        try
        {
            return File.Exists(path) && string.Equals(Frontmatter.Read(PyStr.ReadText(path)).Get("score"), "no", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>Why a prepped meeting is never scored, asked about or given a notes file (1.21.0), or null: score: no in
    /// its frontmatter, or a subject [score] skip_subjects matches.</summary>
    public string? Excluded(PrepMeeting m) =>
        m.NoScore ? "score: no" : Config.Score.Skips(m.Subject) ? "[score] skip_subjects" : null;

    /// <summary>The preps whose meetings started in the last [score] days (and before now): output's own files, and its
    /// archive's folders for those months (doc-filer archives preps after a fortnight).</summary>
    private List<PrepMeeting> RecentMeetings(DateTime now)
    {
        var from = now.AddDays(-Config.Score.Days);
        var folders = new List<string> { Config.Output };
        for (var month = new DateTime(from.Year, from.Month, 1); month <= now; month = month.AddMonths(1))
            folders.Add(Path.Combine(Config.Output, "archive", month.ToString("yyyy-MM", CultureInfo.InvariantCulture)));
        var found = new List<PrepMeeting>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in folders.Where(Directory.Exists))
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*.md"))
            {
                var name = Path.GetFileName(file);
                if (!DatedName.IsMatch(name) || !DateOnly.TryParseExact(name[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                    || day < DateOnly.FromDateTime(from) || day > DateOnly.FromDateTime(now) || !seen.Add(name))
                    continue;
                if (ReadMeeting(file) is { } m && m.Start >= from && m.Start <= now)
                    found.Add(m);
            }
        }
        return found.OrderBy(m => m.Start).ToList();
    }

    /// <summary>Where a prep's scorecard goes: [score] folder/YYYY-MM/the prep's name.</summary>
    public string ScorecardPath(PrepMeeting m) =>
        PyPath.Pure(Path.Combine(Config.Score.Folder, m.Start.ToString("yyyy-MM", CultureInfo.InvariantCulture), Path.GetFileName(m.Path)));

    /// <summary>The {slug} a kind's records use: the person's slug, or the series' (its slug, else its name in kebab-case).</summary>
    private string RecordSlug(PrepMeeting m)
    {
        if (m.Person is { } person)
            return Config.Person(person)?.Slug is { Length: > 0 } slug ? slug : string.Join("-", Planner.SlugWords(person));
        return Config.Series(m.Series ?? "")?.Slug is { Length: > 0 } own ? own : string.Join("-", Planner.SlugWords(m.Series ?? ""));
    }

    /// <summary>Files under the workspace matching a pattern relative to it ("/" between folders; "*" within one).</summary>
    internal static List<string> Glob(string workspace, string pattern)
    {
        var parts = pattern.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        IEnumerable<string> found = [workspace];
        for (var i = 0; i < parts.Length; i++)
        {
            var part = parts[i];
            var last = i == parts.Length - 1;
            if (part == "..")
                return [];   // only inside the workspace
            if (!part.Contains('*'))
            {
                found = found.Select(f => Path.Combine(f, part)).Where(p => last ? File.Exists(p) : Directory.Exists(p)).ToList();
                continue;
            }
            found = found.SelectMany(folder =>
            {
                try
                {
                    return (last ? Directory.EnumerateFiles(folder) : Directory.EnumerateDirectories(folder))
                        .Where(p => Planner.Glob(Path.GetFileName(p), part)).ToList();
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return [];
                }
            }).ToList();
        }
        return found.Select(PyPath.Resolve).Order(StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>A meeting's record: its kind's records patterns for its day and slug. Transcripts (speaker turns) first,
    /// then summaries and notes. With another prep for the same person or series that day, a transcript whose recording
    /// started outside this meeting is left out, and so is a summary of one; a summary or notes that name no transcript
    /// are left out as ambiguous.</summary>
    public (List<string> Transcripts, List<string> Others) Records(PrepMeeting m)
    {
        var records = RecordsOf(m);
        return (records.AllTranscripts, records.AllOthers);
    }

    /// <summary>A prep's records, its own meeting's apart from a folded-in meeting's (1.21.0). The folded-in meeting's
    /// are its own series' kind's records, filled with its slug: a transcript counts if its recording started from 30
    /// minutes before absorbed-start to absorbed-end (or its start isn't known), and a summary or notes if they name a
    /// transcript kept or none. A file both find is the folded-in meeting's, listed once.</summary>
    public MeetingRecords RecordsOf(PrepMeeting m)
    {
        if (!Config.Kinds.TryGetValue(m.Kind, out var kind) || kind.Records.Count == 0)
            return new([], [], [], []);
        var (absorbedTranscripts, absorbedOthers) = AbsorbedRecords(m);
        var absorbed = absorbedTranscripts.Concat(absorbedOthers).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var files = RecordFiles(kind, m.Day, RecordSlug(m));
        files.ExceptWith(absorbed);
        var transcripts = files.Where(f => Speakers(f).Count > 0).ToList();
        var others = files.Except(transcripts, StringComparer.OrdinalIgnoreCase).ToList();
        if (!SharedDay(m))
            return new(transcripts, others, absorbedTranscripts, absorbedOthers);
        var (kept, keptOthers) = InWindow(transcripts, others, m.Start, m.End, keepUnlinked: false);
        return new(kept, keptOthers, absorbedTranscripts, absorbedOthers);
    }

    /// <summary>The files a kind's records patterns find for a day and slug (.md and .txt, not preps or scorecards).</summary>
    private SortedSet<string> RecordFiles(Kind kind, DateOnly day, string slug)
    {
        var files = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pattern in kind.Records)
        {
            if (pattern.Contains("{slug}", StringComparison.Ordinal) && slug.Length == 0)
                continue;
            var filled = pattern.Replace("{date}", PyTime.Iso(day), StringComparison.Ordinal).Replace("{slug}", slug, StringComparison.Ordinal);
            foreach (var file in Glob(Config.Workspace, filled))
                if (Path.GetExtension(file).ToLowerInvariant() is ".md" or ".txt" && !Config.IsRelativeTo(file, Config.Output)
                    && !Config.IsRelativeTo(file, Config.Score.Folder))
                    files.Add(file);
        }
        return files;
    }

    /// <summary>Transcripts whose recording started from 30 minutes before start to end (or whose start isn't known), and
    /// the summaries or notes that name one of those (or, keepUnlinked, name none).</summary>
    private (List<string> Transcripts, List<string> Others) InWindow(List<string> transcripts, List<string> others, DateTime start, DateTime end, bool keepUnlinked)
    {
        var kept = transcripts.Where(t => RecordingStart(t) is not { } at || (at >= start.AddMinutes(-30) && at < end)).ToList();
        var dropped = transcripts.Except(kept, StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (kept, others.Where(o => LinkedTranscript(o) is { } linked ? !dropped.Contains(linked) : keepUnlinked).ToList());
    }

    private static readonly HashSet<string> UnknownAbsorbed = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The folded-in meeting's records (1.21.0): none without absorbed in the frontmatter, or when its subject
    /// isn't a [series] here (logged once) or its kind has no records.</summary>
    private (List<string> Transcripts, List<string> Others) AbsorbedRecords(PrepMeeting m)
    {
        if (m.Absorbed is not { } subject)
            return ([], []);
        if (Config.Series(subject) is not { } series || !Config.Kinds.TryGetValue(series.Kind, out var kind))
        {
            bool first;
            lock (UnknownAbsorbed)
                first = UnknownAbsorbed.Add(m.Path);
            if (first)
                log($"score: {Path.GetFileName(m.Path)}: the meeting it folds in isn't a [series] here, so only its own records count");
            return ([], []);
        }
        if (kind.Records.Count == 0)
            return ([], []);
        var slug = series.Slug is { Length: > 0 } own ? own : string.Join("-", Planner.SlugWords(subject));
        var files = RecordFiles(kind, m.Day, slug);
        var transcripts = files.Where(f => Speakers(f).Count > 0).ToList();
        var others = files.Except(transcripts, StringComparer.OrdinalIgnoreCase).ToList();
        return InWindow(transcripts, others, m.AbsorbedStart, m.AbsorbedEnd, keepUnlinked: true);
    }

    /// <summary>Whether another prep in output is for the same person or series on the same day.</summary>
    private bool SharedDay(PrepMeeting m)
    {
        if (!Directory.Exists(Config.Output))
            return false;
        return Directory.EnumerateFiles(Config.Output, PyTime.Iso(m.Day) + "*.md")
            .Where(f => !PyPath.Same(f, m.Path))
            .Select(ReadMeeting).Any(o => o is not null && o.Who == m.Who);
    }

    /// <summary>A summary's transcript (its frontmatter's transcript:, relative to it), resolved; null if it names none.</summary>
    private static string? LinkedTranscript(string summary)
    {
        try
        {
            var named = Frontmatter.Read(PyStr.ReadText(summary)).List("transcript").FirstOrDefault();
            return named is { Length: > 0 } ? PyPath.Resolve(Path.Combine(Path.GetDirectoryName(summary)!, named)) : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException or ArgumentException)
        {
            return null;
        }
    }

    private static readonly Regex RecordingName = new(@"(\d{8})_(\d{6})UTC", RegexOptions.CultureInvariant);
    private static readonly Regex RecordingDate = new(@"\A(\d{1,2}) ([A-Za-z]+) (\d{4}), (\d{1,2}):(\d{2}) ?([ap]m)\z", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex RecordingLength = new(@"\A(\d+)m (\d+)s\z", RegexOptions.CultureInvariant);

    private static List<string> HeadLines(string path, int count)
    {
        try
        {
            return PyStr.ReadText(path).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(count).ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
        {
            return [];
        }
    }

    /// <summary>When a transcript's recording started, local: from its first line (Teams' "...-20261112_090017UTC-Meeting
    /// Recording") or the line after it ("12 November 2026, 09:00am", UTC). Null when it says neither.</summary>
    internal DateTime? RecordingStart(string transcript)
    {
        var lines = HeadLines(transcript, 3);
        DateTime? utc = null;
        if (lines.Count > 0 && RecordingName.Match(lines[0]) is { Success: true } name
            && DateTime.TryParseExact(name.Groups[1].Value + name.Groups[2].Value, "yyyyMMddHHmmss", CultureInfo.InvariantCulture, DateTimeStyles.None, out var a))
            utc = a;
        else if (lines.Count > 1 && RecordingDate.Match(lines[1]) is { Success: true } d
                 && DateTime.TryParseExact($"{d.Groups[1].Value} {d.Groups[2].Value} {d.Groups[3].Value} {d.Groups[4].Value}:{d.Groups[5].Value} {d.Groups[6].Value.ToUpperInvariant()}",
                     "d MMMM yyyy h:mm tt", CultureInfo.InvariantCulture, DateTimeStyles.None, out var b))
            utc = b;
        if (utc is not { } at)
            return null;
        return Clock.ToLocal(new DateTimeOffset(DateTime.SpecifyKind(at, DateTimeKind.Unspecified), TimeSpan.Zero));
    }

    /// <summary>A transcript's recorded length in minutes ("41m 12s" under its title), or null.</summary>
    internal static int? RecordingMinutes(string transcript)
    {
        foreach (var line in HeadLines(transcript, 4))
            if (RecordingLength.Match(line) is { Success: true } m)
                return (int)Math.Round(int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture) + int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) / 60.0);
        return null;
    }

    // ---- the loop, each run -------------------------------------------------------------------------------

    /// <summary>After a run's preps (not a dry run), with [score] on: a prep with no meeting, then the sweep. Never stops
    /// a run: a failure is logged.</summary>
    private void ReviewLoop(List<PlanRow> upcoming, DateTime now)
    {
        if (!Config.Score.Enabled)
            return;
        try
        {
            NoMeeting(upcoming, now);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            log($"  check: couldn't look for preps with no meeting: {PyMore.ErrorText(error)}");
        }
        try
        {
            if (Sweep(now, ask: true) > 0)
                host.StartQueueRunner(Config, log);   // the scorecards start now, not at claude-headless's next run
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            log($"  score: the sweep failed: {PyMore.ErrorText(error)}");
        }
    }

    private JsonObject StateKey(string name) => State()[name] is JsonObject o ? (JsonObject)o.DeepClone() : [];

    /// <summary>Each recent prepped meeting of a scored kind with no scorecard: a transcript queues its `score` job now;
    /// by the next working morning a summary or notes do too, and with nothing at all it's asked about once (ask, and
    /// its kind's ask_if_unrecorded), if the calendar shows it happened. A meeting [score] skip_subjects or score: no
    /// leaves out is never queued, asked about or given a notes file (1.21.0). Records of a folded-in meeting alone
    /// (1.21.0) wait for the next working morning; then the meeting itself is asked about once and the score is held for
    /// its notes until the morning after, when it's scored from what there is. Returns how many jobs it queued.</summary>
    public int Sweep(DateTime now, bool ask)
    {
        if (!Config.Score.Enabled)
            return 0;
        var state = StateKey("score");
        var changed = false;
        var queued = 0;
        foreach (var m in RecentMeetings(now))
        {
            if (m.End > now || !m.Attending || !Config.Kinds.TryGetValue(m.Kind, out var kind) || !Config.Score.Scores(kind) || kind.Records.Count == 0)
                continue;
            if (File.Exists(ScorecardPath(m)))
                continue;
            var entry = state[m.Rel] as JsonObject;
            var was = entry?["state"] is JsonValue v ? Py.Str(v) : null;
            if (was is "queued" or "scored" or "skipped" or "cancelled")
                continue;
            string? next = null;
            if (Excluded(m) is { } why)
            {
                // by file, never by subject: the subject of a review is itself personal
                if (was != "excluded")
                {
                    log($"score: {Path.GetFileName(m.Path)}: excluded ({why})");
                    state[m.Rel] = new JsonObject { ["state"] = "excluded", ["start"] = PyTime.Iso(m.Start, "minutes"), ["at"] = PyTime.Iso(now, "minutes") };
                    changed = true;
                }
                continue;
            }
            if (was == "excluded")
                was = null;   // the settings no longer leave it out
            var records = RecordsOf(m);
            var morning = Planner.At(Planner.NextWorkingDay(m.Day), Config.OnTheDayAt);
            var name = Path.GetFileName(m.Path);
            void Queue(string from)
            {
                host.Queue.Add([host.Exe, "--config", Config.Path, "score", m.Rel], Config.Workspace);
                log($"score: queued a scorecard for {name} ({from})");
                next = "queued";
                queued++;
            }
            if (records.Transcripts.Count > 0 || (records.Others.Count > 0 && now >= morning))
                Queue(records.Transcripts.Count > 0 ? "transcript" : "summary or notes");
            else if (records.OfAbsorbed)
            {
                // only the folded-in meeting is recorded: by the next morning, ask about the meeting itself once and hold
                // the score for its notes until the morning after the asking; then score from what there is
                if (now < morning)
                    next = null;
                else if (was is "asked" or "held")
                {
                    var asked = entry?["at"] is JsonValue a && TryIso(Py.Str(a)) is { } at ? at : now;
                    if (now >= Planner.At(Planner.NextWorkingDay(DateOnly.FromDateTime(asked)), Config.OnTheDayAt))
                        Queue("the folded-in meeting's record; no notes of its own by the morning after asking");
                }
                else if (!kind.AskIfUnrecorded || was == "unrecorded")
                    Queue("the folded-in meeting's record");
                else if (ask && Happened(m) is { } happened)
                {
                    if (happened)
                    {
                        AskUnrecorded(m, kind, absorbedRecorded: true);
                        next = "held";
                    }
                    else
                        Queue("the folded-in meeting's record; its own meeting isn't in the calendar now");
                }
            }
            else if (now >= morning && was is null && ask)
            {
                if (!kind.AskIfUnrecorded)
                    next = "unrecorded";
                else if (Happened(m) is { } happened)
                {
                    if (happened)
                    {
                        AskUnrecorded(m, kind);
                        next = "asked";
                    }
                    else
                    {
                        log($"score: {name}: its meeting isn't in the calendar now (cancelled?), so it isn't asked about");
                        next = "cancelled";
                    }
                }
            }
            if (next is not null)
            {
                state[m.Rel] = new JsonObject { ["state"] = next, ["start"] = PyTime.Iso(m.Start, "minutes"), ["at"] = PyTime.Iso(now, "minutes") };
                changed = true;
            }
        }
        // the record is kept for 40 days, long enough for any meeting the sweep can still see
        foreach (var key in state.Where(p => p.Value?["start"] is JsonValue s && TryIso(Py.Str(s)) is { } at && at < now.AddDays(-40)).Select(p => p.Key).ToList())
        {
            state.Remove(key);
            changed = true;
        }
        if (changed)
            SaveState("score", state);
        return queued;
    }

    private static DateTime? TryIso(string text)
    {
        try
        {
            return PyTime.FromIso(text);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>Whether the meeting is still in the calendar (by its event id, else its subject and start), and not
    /// cancelled; null when the calendar can't be read (asked again next run).</summary>
    private bool? Happened(PrepMeeting m)
    {
        List<JsonObject> events;
        try
        {
            events = Planner.Events(graph, Config, m.Day, 1);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            log($"score: couldn't read the calendar for {PyTime.Iso(m.Day)} ({PyMore.Reason(error)}); asking about {Path.GetFileName(m.Path)} waits");
            return null;
        }
        var start = PyTime.Iso(m.Start, "minutes");
        var found = events.FirstOrDefault(e => m.EventId is { } id
            ? e["id"] is JsonValue i && Py.Str(i) == id
            : Py.Str(e["subject"]) == m.Subject && PyStr.Head(Py.Str(e["start"]?["dateTime"]), 16) == start);
        return found is not null && !Py.Truthy(found["isCancelled"]);
    }

    /// <summary>The one question about a meeting with no record (layer 4): an "unrecorded" review item, with where a
    /// notes file would go (beside the kind's first record folder), so the answer becomes the record.</summary>
    private void AskUnrecorded(PrepMeeting m, Kind kind, bool absorbedRecorded = false)
    {
        var day = PyTime.Iso(m.Day);
        var slug = RecordSlug(m);
        string? notes = null;
        foreach (var pattern in kind.Records)
        {
            var folder = Path.GetDirectoryName(pattern.Replace('\\', '/').Replace("{date}", day, StringComparison.Ordinal).Replace("{slug}", slug, StringComparison.Ordinal));
            if (folder is null || folder.Contains('*') || pattern.Contains("{slug}", StringComparison.Ordinal) && slug.Length == 0)
                continue;
            notes = RepoRelative(Path.Combine(Config.Workspace, folder, $"{day}-notes.md"));
            break;
        }
        var title = $"What was covered in {m.Subject}, {F(m.Start, "%a %d %b %H:%M")}? It wasn't recorded"
                    + (absorbedRecorded ? $" ({m.Absorbed}'s record is in)" : "");
        log($"score: {Path.GetFileName(m.Path)}: no record by the next morning{(absorbedRecorded ? " (only the meeting it folds in is recorded)" : "")}: asking once");
        if (Config.Review is not { } review)
            return;
        var fields = new JsonObject
        {
            ["meeting"] = m.Subject, ["start"] = PyTime.Iso(m.Start, "minutes"), ["prep"] = RepoRelative(m.Path), ["title"] = title,
            ["question"] = "What was covered, and what did they raise?",
        };
        if (notes is not null)
            fields["notes"] = notes;
        if (absorbedRecorded)
            fields["absorbed"] = $"{m.Absorbed}'s record is in; the scorecard waits for these notes until the next working morning, then is written from what there is";
        try
        {
            review.Open(Clock.Now).Add(review.Source, "unrecorded", Config.Terms.Redact(fields));
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            log($"  review queue failed: {error.Message}");
        }
    }

    /// <summary>A path relative to the repository (or the workspace without [git]), with forward slashes.</summary>
    private string RepoRelative(string path) =>
        Config.RelativeTo(PyPath.Resolve(path), Config.Git?.Repo ?? Config.Workspace) ?? path;

    // ---- the checks without a model -----------------------------------------------------------------------

    /// <summary>The review item each kind of breach goes into, titled.</summary>
    public static readonly IReadOnlyDictionary<string, string> CheckTitles = new Dictionary<string, string>
    {
        ["words"] = "Preps over their kind's word budget",
        ["top"] = "Preps whose top section is over its length",
        ["carried"] = "Rows carried in three preps running",
        ["never-terms"] = "A need-to-know term in a group prep",
        ["no-meeting"] = "Preps whose meeting isn't in the calendar now",
    };

    /// <summary>One breach, raised once (the state remembers it): added to the open "prep-check" item for its kind of
    /// breach, or a new one. Never a notification. Without [review], logged only.</summary>
    private void Raise(string check, string rel, string detail)
    {
        var key = $"{check}|{rel}";
        var checks = StateKey("checks");
        if (checks.ContainsKey(key))
            return;
        log($"  check: {CheckTitles[check]}: {rel}: {detail}");
        if (Config.Review is { } review)
        {
            try
            {
                var queue = review.Open(Clock.Now);
                var open = queue.Items(review.Source).FirstOrDefault(i => i["type"] is JsonValue t && Py.Str(t) == "prep-check"
                                                                          && i["check"] is JsonValue c && Py.Str(c) == check);
                var preps = open?["preps"] is JsonArray p ? p.Select(Py.Str).ToList() : [];
                var details = open?["details"] is JsonArray d ? d.Select(Py.Str).ToList() : [];
                preps.Add(RepoRelative(Path.Combine(Config.Workspace, rel)));
                details.Add(detail);
                JsonArray Array(IEnumerable<string> items) => new(items.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
                if (open is null)
                    queue.Add(review.Source, "prep-check", Config.Terms.Redact(new JsonObject
                    {
                        ["check"] = check, ["title"] = CheckTitles[check], ["preps"] = Array(preps), ["details"] = Array(details),
                    }));
                else
                    queue.Update(review.Source, new JsonObject { ["check"] = check },
                        Config.Terms.Redact(new JsonObject { ["preps"] = Array(preps), ["details"] = Array(details) }));
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                log($"  review queue failed: {error.Message}");
            }
        }
        var now = Clock.Now();
        checks[key] = PyTime.Iso(now, "minutes");
        foreach (var old in checks.Where(c => c.Value is JsonValue v && TryIso(Py.Str(v)) is { } at && at < now.AddDays(-60)).Select(c => c.Key).ToList())
            checks.Remove(old);
        SaveState("checks", checks);
    }

    /// <summary>A prep's words, as the companion's are counted (markdown marks as spaces).</summary>
    internal static int Words(string text) => PyStr.Split(Marks.Sub(" ", text)).Count;

    /// <summary>The first "## " section's heading and words (to the next "# " or "## " heading), or null.</summary>
    internal static (string Heading, int Words)? TopSection(string body)
    {
        var lines = body.Replace("\r\n", "\n").Split('\n');
        var at = Array.FindIndex(lines, l => l.StartsWith("## ", StringComparison.Ordinal));
        if (at < 0)
            return null;
        var section = lines.Skip(at + 1).TakeWhile(l => !l.StartsWith("# ", StringComparison.Ordinal) && !l.StartsWith("## ", StringComparison.Ordinal));
        return (lines[at][3..].Trim(), Words(string.Join("\n", section)));
    }

    private static readonly Regex Separator = new(@"\A\|[\s:|-]+\|?\z", RegexOptions.CultureInvariant);
    private static readonly Regex Link = new(@"\[([^\]]*)\]\([^)]*\)", RegexOptions.CultureInvariant);

    /// <summary>A markdown table's body rows by their first cell (normalised: letters and digits, lower case), each of at
    /// least two words; header rows (the row above a separator) and separators left out.</summary>
    internal static Dictionary<string, string> TableRows(string text)
    {
        var rows = new Dictionary<string, string>(StringComparer.Ordinal);
        var lines = text.Replace("\r\n", "\n").Split('\n').Select(l => l.Trim()).ToList();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (!line.StartsWith('|') || Separator.IsMatch(line) || i + 1 < lines.Count && Separator.IsMatch(lines[i + 1]))
                continue;
            var cell = Link.Replace(line.Split('|')[1], "$1").Trim();
            var words = Planner.SlugWords(cell);
            if (words.Count < 2)
                continue;
            rows.TryAdd(string.Join(" ", words), cell.Replace("*", "", StringComparison.Ordinal).Replace("`", "", StringComparison.Ordinal).Trim());
        }
        return rows;
    }

    /// <summary>Where a plan's earlier preps are: its series' file pattern (and folder), or its person's with their slug.</summary>
    private (string Pattern, string? Folder)? EarlierPattern(PlanRow plan)
    {
        if (plan.Series is { } subject && Config.Series(subject) is { } series)
            return (series.File, series.Folder);
        if (plan.With is { } with && Config.Person(with) is { } person)
            return (person.Slug.Length > 0 ? person.File.Replace("{slug}", person.Slug, StringComparison.Ordinal) : person.File, null);
        return null;
    }

    /// <summary>The checks without a model (layer 2), after a prep is written, with [score] on, for every kind that isn't
    /// a document: its kind's words and top_words, table rows carried in this prep and the two before it, and (a group's
    /// prep) [score] group_never_terms. Never stops a run: a failure is logged.</summary>
    public void Check(PlanRow plan, string path)
    {
        if (!Config.Score.Enabled || IsDocument(plan) || plan.Kind is not { } kindName || !Config.Kinds.TryGetValue(kindName, out var kind))
            return;
        try
        {
            var text = PyStr.ReadText(path);
            var body = Frontmatter.Read(text).Body;
            var rel = Config.Relative(path);
            var words = Words(body);
            if (kind.Words is { } budget && words > budget)
                Raise("words", rel, $"{words} words (budget {budget})");
            if (kind.TopWords is { } top && TopSection(body) is { } first && first.Words > top)
                Raise("top", rel, $"\"{first.Heading}\" is {first.Words} words (budget {top})");
            if (!plan.OneOff && EarlierPattern(plan) is { } earlier)
            {
                var day = DateOnly.FromDateTime(PyTime.FromIso(plan.Start));
                var rows = TableRows(body);
                for (var n = 0; n < 2 && rows.Count > 0; n++)
                {
                    if (Planner.LastPrep(Config, earlier.Pattern, day, earlier.Folder) is not { } previous)
                    {
                        rows.Clear();
                        break;
                    }
                    var full = Path.Combine(Config.Workspace, previous);
                    var before = TableRows(PyStr.ReadText(full));
                    foreach (var key in rows.Keys.Where(k => !before.ContainsKey(k)).ToList())
                        rows.Remove(key);
                    if (!DateOnly.TryParseExact(Path.GetFileName(full)[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day))
                    {
                        rows.Clear();
                        break;
                    }
                }
                if (rows.Count > 0)
                    Raise("carried", rel, $"{rows.Count} row(s) in this prep and the two before it: "
                                          + string.Join("; ", rows.Values.Take(3).Select(v => PyStr.Head(v, 60))) + (rows.Count > 3 ? "; ..." : ""));
            }
            // 1.20.0: the outbound guard's need-to-know terms (its words, heard forms and patterns), by alias and line
            var guarded = plan.Series is not null ? Config.Terms.FindTerms(text) : [];
            if (guarded.Count > 0)
                Raise("never-terms", rel, $"need-to-know {(guarded.Select(h => h.Alias).Distinct().Count() == 1 ? "term" : "terms")} "
                                          + $"({string.Join(", ", guarded.Select(h => h.Alias).Distinct())}) on line(s) "
                                          + string.Join(", ", guarded.Select(h => h.Line).Distinct().Order().Take(10)));
            // [score] group_never_terms, kept beside the guard for this release; once it's raised, the guard's hit wins
            else if (plan.Series is not null && Config.Score.GroupNeverTerms.Count > 0)
            {
                var lines = text.Replace("\r\n", "\n").Split('\n');
                var hits = new SortedSet<int>();
                foreach (var term in Config.Score.GroupNeverTerms)
                {
                    var word = new Regex(@"(?<![\p{L}\p{N}])" + Regex.Escape(term) + @"(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                    for (var i = 0; i < lines.Length; i++)
                        if (word.IsMatch(lines[i]))
                            hits.Add(i + 1);
                }
                // the term itself is never named in the item: the queue is shown on screen
                if (hits.Count > 0)
                    Raise("never-terms", rel, $"a [score] group_never_terms term on line(s) {string.Join(", ", hits.Take(10))}");
            }
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            log($"  check: couldn't check {Path.GetFileName(path)}: {PyMore.ErrorText(error)}");
        }
    }

    /// <summary>A prep in output for a meeting still to come (to the end of the next working day) that the plan no longer
    /// has: moved, cancelled or declined since it was written. Not when planning from a copy of the calendar.</summary>
    private void NoMeeting(List<PlanRow> upcoming, DateTime now)
    {
        if (CalendarFrom is not null || !Directory.Exists(Config.Output))
            return;
        var today = DateOnly.FromDateTime(now);
        var last = Planner.NextWorkingDay(today);
        var planned = upcoming.Select(p => PyPath.Resolve(Target(p))).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(Config.Output, "*.md"))
        {
            var name = Path.GetFileName(file);
            if (!DatedName.IsMatch(name) || !DateOnly.TryParseExact(name[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day)
                || day < today || day > last || planned.Contains(PyPath.Resolve(file)))
                continue;
            if (ReadMeeting(file) is { } m && m.Start > now && Config.Kinds.TryGetValue(m.Kind, out var kind) && !kind.Document)
                Raise("no-meeting", m.Rel, $"{m.Subject}, {F(m.Start, "%a %d %b %H:%M")}: not in the calendar now (moved or cancelled?)");
        }
    }

    // ---- the next prep reads the last scorecards ----------------------------------------------------------

    /// <summary>The last three scorecards for this person or series, before this meeting (newest first), from the last
    /// twelve months' folders.</summary>
    public List<string> LastScorecards(PlanRow plan, int count = 3)
    {
        if (!Config.Score.Enabled || !Directory.Exists(Config.Score.Folder))
            return [];
        var start = PyTime.FromIso(plan.Start);
        var found = new List<(DateTime Start, string Path)>();
        for (var month = new DateTime(start.Year, start.Month, 1); month > start.AddMonths(-12) && found.Count < count; month = month.AddMonths(-1))
        {
            var folder = Path.Combine(Config.Score.Folder, month.ToString("yyyy-MM", CultureInfo.InvariantCulture));
            if (!Directory.Exists(folder))
                continue;
            foreach (var file in Directory.EnumerateFiles(folder, "*.md"))
            {
                BackgroundTools.Frontmatter.FrontmatterHeader head;
                try
                {
                    head = Frontmatter.Read(PyStr.ReadText(file));
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or DecoderFallbackException)
                {
                    continue;
                }
                var same = plan.Series is { } series ? head.Get("series") == series : head.Get("person") == plan.With;
                if (same && DateTime.TryParseExact(head.Get("start"), "yyyy-MM-ddTHH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var at) && at < start)
                    found.Add((at, file));
            }
        }
        return found.OrderByDescending(f => f.Start).Take(count).Select(f => Config.Relative(f.Path)).ToList();
    }

    /// <summary>The fixed line a prep's prompt gets with its last scorecards (layer 3), or "".</summary>
    internal const string ScorecardsText =
        "How the last meetings went: {cards}. Each is a scorecard comparing an earlier prep with what its meeting covered.\n" +
        "Read them before writing, and let what those meetings actually took up shape this prep: what was raised and by\n" +
        "whom, what wasn't reached, what the meeting covered that its prep lacked, what it showed to be wrong. A finding\n" +
        "from a meeting more than a month ago has expired: restate it only if this month's material still shows it.";

    private string ScorecardsLine(PlanRow plan)
    {
        if (IsDocument(plan))
            return "";
        var cards = LastScorecards(plan);
        return cards.Count == 0 ? "" : PyMore.Format(ScorecardsText, new Dictionary<string, string> { ["cards"] = string.Join(", ", cards) });
    }

    // ---- the scorecard itself: `score <prep>` -------------------------------------------------------------

    internal const string ScoreText =
        "Score {owner}'s prep against the meeting it was for. It is now {now}.\n" +
        "\n" +
        "The prep: {prep} (\"{subject}\", {when}; {kind_text}).\n" +
        "What happened: {records}.{caveat}\n" +
        "\n" +
        "Read the prep, then the whole of each record (in several Read calls if long; a transcript in parts has them all\n" +
        "listed). If none of them is a record of this meeting, output exactly: NOT THIS MEETING\n" +
        "\n" +
        "Otherwise write a short scorecard: a record for {owner}'s assistant, so the next prep and the monthly review of\n" +
        "preps learn from it. Plain facts, no praise; a reader shouldn't need the transcript to follow it. Quote a few words\n" +
        "at most. Leave out health, medical and family details, and anything about a person's performance beyond what the\n" +
        "prep itself raised.\n" +
        "\n" +
        "Output only this, nothing before or after:\n" +
        "1. A first line of counts, exactly in this shape:\n" +
        "COUNTS items=N discussed=N they-raised=N missed=N missed-in-sources=N reference-used=N owed-raised=N trap-breaches=N contradicted=N real-minutes=N\n" +
        "2. Then the markdown, starting \"# Scorecard: {subject}, {date}\", with these sections, each short:\n" +
        "## Prep items\n" +
        "A table, | Item | Discussed | Raised by | When |, one row per item the prep put up to raise (discussion items, quick\n" +
        "ones, anything marked to raise), in its order. Discussed: yes, partly or no. Raised by: {owner}, the other person\n" +
        "(by name) or someone else. When: roughly, as minutes in (\"min 5\"), or \"not reached\".\n" +
        "## Not in the prep\n" +
        "Topics the meeting spent real time on that the prep didn't have, a line each, saying whether the prep's sources\n" +
        "had it (the files and messages it cites or could see: yes, and where; or no, new in the meeting).\n" +
        "## Reference that came up\n" +
        "Rows or lines from the prep's reference material that the meeting used, and how.\n" +
        "## Owed\n" +
        "What the prep listed as owed (by either side) that was raised, and what came of each.\n" +
        "## Traps\n" +
        "Anything the prep said to avoid (its traps, its \"don't\" lines) that happened anyway; \"None\" if none.\n" +
        "## Length\n" +
        "Planned {planned} minutes; the real length{length}, and what ran over or was cut.\n" +
        "## Contradicted\n" +
        "Statements in the prep that the meeting showed to be wrong or out of date, each with what the meeting said; \"None\"\n" +
        "if none.\n" +
        "\n" +
        "The counts: items, the table's rows; discussed, rows with yes or partly; they-raised, rows someone other than\n" +
        "{owner} raised first; missed and missed-in-sources, the lines under Not in the prep and how many of them the sources\n" +
        "had; reference-used, owed-raised, trap-breaches and contradicted, the lines in those sections (0 for \"None\");\n" +
        "real-minutes, the meeting's length as recorded (0 if not known).";

    private static readonly string[] CountNames =
        ["items", "discussed", "they-raised", "missed", "missed-in-sources", "reference-used", "owed-raised", "trap-breaches", "contradicted", "real-minutes"];

    private static readonly Regex CountsLine = new(@"(?m)^COUNTS[ \t]+(.*)$", RegexOptions.CultureInvariant);

    /// <summary>The prep a command names: a path from the current folder, the workspace or the output folder.</summary>
    private string PrepPath(string given)
    {
        foreach (var candidate in new[] { given, Path.Combine(Config.Workspace, given), Path.Combine(Config.Output, given) })
            if (File.Exists(candidate))
                return PyPath.Resolve(candidate);
        throw new NoSuchMeetingException($"No prep at {given} (a path from here, the workspace or the output folder).");
    }

    /// <summary>`score PREP`: the scorecard for one prep (layer 1), from its meeting's record, written to [score] folder,
    /// committed and nothing else. Already scored, or left out by [score] skip_subjects or score: no (1.21.0), nothing
    /// happens unless force (the owner's explicit call). At the usage limit it's queued for after the reset.</summary>
    public int Score(string given, bool force = false)
    {
        var path = PrepPath(given);
        var m = ReadMeeting(path) ?? throw new NoSuchMeetingException($"{given} has no frontmatter naming its meeting (a prep from meeting-preps 1.17.0 or later).");
        if (!Config.Kinds.TryGetValue(m.Kind, out var kind))
            throw new NoSuchMeetingException($"{given} is a {m.Kind} prep, and the settings have no [kind.{m.Kind}].");
        var name = Path.GetFileName(path);
        if (Excluded(m) is { } why && !force)
        {
            log($"score: {name}: excluded ({why}), so it isn't scored: its record is kept elsewhere. --force scores it anyway");
            return 0;
        }
        var card = ScorecardPath(m);
        if (File.Exists(card) && !force)
        {
            log($"score: {name} is already scored ({Config.Relative(card)})");
            return 0;
        }
        var (transcripts, others) = Records(m);
        if (transcripts.Count + others.Count == 0)
        {
            log($"score: no record of {name}'s meeting yet ({(kind.Records.Count == 0 ? $"[kind.{m.Kind}] has no records" : "nothing filed")})");
            return 0;
        }
        var now = Clock.Now();
        var records = transcripts.Concat(others).Select(Config.Relative).ToList();
        // 1.21.0: a folded-in meeting's minutes are planned too
        var planned = (int)Math.Round((m.End - m.Start).TotalMinutes + (m.Absorbed is null ? 0 : (m.AbsorbedEnd - m.AbsorbedStart).TotalMinutes));
        var folded = m.Absorbed is { } absorbedSubject ? $"{absorbedSubject} at {F(m.AbsorbedStart, "%H:%M")}–{F(m.AbsorbedEnd, "%H:%M")}" : null;
        int? recorded = transcripts.Count > 0 && transcripts.Select(RecordingMinutes).ToList() is var lengths && lengths.All(l => l is not null)
            ? lengths.Sum(l => l!.Value) : null;
        var who = m.Person ?? $"the {m.Series} group";
        var values = new Dictionary<string, string>
        {
            ["owner"] = Config.Owner, ["now"] = F(now, "%A %d %B %Y %H:%M"), ["prep"] = m.Rel, ["subject"] = m.Subject,
            ["when"] = $"{F(m.Start, "%A %d %B %Y")}, {F(m.Start, "%H:%M")}–{F(m.End, "%H:%M")}" + (folded is null ? "" : $", with {folded} folded in"),
            ["kind_text"] = Fill(kind.Describe, ("name", who), ("slug", RecordSlug(m)), ("usual", "their regular meeting"))
                            + (folded is null ? "" : $"; it covers {folded} too, so the records may be of either meeting"),
            ["records"] = string.Join(", ", records),
            ["caveat"] = transcripts.Count == 0
                ? "\nThere's no transcript, only a summary or notes: who raised what, and when, may not be known, so say \"not recorded\" rather than guess."
                : "",
            ["date"] = F(m.Start, "%a %d %b %Y"), ["planned"] = planned.ToString(CultureInfo.InvariantCulture),
            ["length"] = recorded is { } r ? $" (the recording says {r} minutes)" : "",
        };
        string text;
        try
        {
            using (Lock("scorecard-" + name, 60))
                text = Claude(PyMore.Format(ScoreText, values), 1800, "the scorecard for " + name, Config.Score.Model);
        }
        catch (LimitReachedException limit)
        {
            Limited(["score", m.Rel], limit);
            return 0;
        }
        var state = StateKey("score");
        if (PyStr.Strip(text).StartsWith("NOT THIS MEETING", StringComparison.Ordinal))
        {
            log($"score: {name}: the records found ({string.Join(", ", records)}) aren't of its meeting; not scored");
            state[m.Rel] = new JsonObject { ["state"] = "skipped", ["start"] = PyTime.Iso(m.Start, "minutes"), ["at"] = PyTime.Iso(now, "minutes") };
            SaveState("score", state);
            return 0;
        }
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        if (CountsLine.Match(text) is { Success: true } line)
            foreach (var pair in PyStr.Split(line.Groups[1].Value))
                if (pair.Split('=') is [var key, var value] && CountNames.Contains(key) && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                    counts[key] = n;
        var body = FromTitle(CountsLine.Replace(text, ""), document: false);
        if (body.Length == 0)
            throw new InvalidOperationException("the reply wasn't a scorecard: " + PyStr.Head(text, 200));
        if (recorded is { } minutes)
            counts["real-minutes"] = minutes;
        var head = new List<string>
        {
            "---",
            Frontmatter.Line("prep", m.Rel), Frontmatter.Line("start", PyTime.Iso(m.Start, "minutes")), Frontmatter.Line("end", F(m.End, "%H:%M")),
            Frontmatter.Line("subject", m.Subject), Frontmatter.Line("kind", m.Kind),
            m.Series is { } series ? Frontmatter.Line("series", series) : Frontmatter.Line("person", m.Person),
        };
        if (m.Absorbed is { } absorbed)
            head.Add(Frontmatter.Line("absorbed", absorbed));
        head.AddRange(
        [
            Frontmatter.Line("scored-from", transcripts.Count > 0 ? "transcript" : "summary"),
            Frontmatter.Line("records", records),
            Frontmatter.Line("scored", F(now, "%Y-%m-%dT%H:%M")),
            Frontmatter.Line("prep-words", Words(Frontmatter.Read(PyStr.ReadText(path)).Body).ToString(CultureInfo.InvariantCulture)),
            Frontmatter.Line("planned-minutes", planned.ToString(CultureInfo.InvariantCulture)),
        ]);
        foreach (var count in CountNames)
            if (counts.TryGetValue(count, out var value))
                head.Add(Frontmatter.Line(count, value.ToString(CultureInfo.InvariantCulture)));
        head.Add("---");
        Directory.CreateDirectory(Path.GetDirectoryName(card)!);
        lock (writeGate)
        {
            PyStr.WriteText(card, string.Join("\n", head) + "\n" + body + "\n");
            log($"  wrote {card}");
            Publish.Commit(Config, $"Scorecard for the {m.Subject} prep, {F(m.Start, "%a %d %b %H:%M")}", [card], log);
        }
        state[m.Rel] = new JsonObject { ["state"] = "scored", ["start"] = PyTime.Iso(m.Start, "minutes"), ["at"] = PyTime.Iso(now, "minutes") };
        SaveState("score", state);
        return 0;
    }

    // ---- the monthly review's numbers: `review-stats [YYYY-MM]` --------------------------------------------

    /// <summary>Per kind, a month's numbers from its scorecards against the month before (for the monthly prep review's
    /// context_commands): preps of scored kinds, scored, and from the scorecards' counts.</summary>
    public string ReviewStats(string? month)
    {
        var now = Clock.Now();
        var first = month is { Length: > 0 }
            ? DateTime.TryParseExact(month, "yyyy-MM", CultureInfo.InvariantCulture, DateTimeStyles.None, out var given) ? given
                : throw new NoSuchMeetingException($"{month} isn't a month (yyyy-mm).")
            : new DateTime(now.Year, now.Month, 1).AddMonths(-1);
        var months = new[] { first, first.AddMonths(-1) };
        string Key(DateTime d) => d.ToString("yyyy-MM", CultureInfo.InvariantCulture);
        // the preps: output and history (searched recursively, archives included), each file once
        var preps = new List<PrepMeeting>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in new[] { Config.Output, Config.History }.Where(Directory.Exists))
            foreach (var file in Directory.EnumerateFiles(folder, "*.md", SearchOption.AllDirectories))
            {
                var name = Path.GetFileName(file);
                if (Config.IsRelativeTo(file, Config.Score.Folder) || !DatedName.IsMatch(name) || !months.Any(mo => name.StartsWith(Key(mo), StringComparison.Ordinal))
                    || !seen.Add(PyPath.Resolve(file)))
                    continue;
                if (ReadMeeting(file) is { } m && Config.Kinds.TryGetValue(m.Kind, out var kind) && Config.Score.Scores(kind) && m.Attending
                    && Excluded(m) is null)   // 1.21.0: a meeting never scored isn't counted as one waiting to be
                    preps.Add(m);
            }
        var cards = new List<BackgroundTools.Frontmatter.FrontmatterHeader>();
        foreach (var mo in months)
        {
            var folder = Path.Combine(Config.Score.Folder, Key(mo));
            if (Directory.Exists(folder))
                cards.AddRange(Directory.EnumerateFiles(folder, "*.md").Select(f => Frontmatter.Read(PyStr.ReadText(f))).Where(h => h.HasHeader));
        }
        static int N(BackgroundTools.Frontmatter.FrontmatterHeader h, string key) =>
            int.TryParse(h.Get(key), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
        static string Pct(int part, int whole) => whole == 0 ? "-" : $"{(int)Math.Round(100.0 * part / whole)}%";
        static string Avg(int total, int count) => count == 0 ? "-" : (total / (double)count).ToString("0.#", CultureInfo.InvariantCulture);
        var lines = new List<string>
        {
            $"Prep review numbers: {Key(first)}, with {Key(first.AddMonths(-1))} below it, by kind (from {Config.Relative(Config.Score.Folder)}).",
            "",
            "| Kind | Month | Preps | Scored | Items discussed | Raised first by them | Topics missed a meeting | Missed that the sources had | Reference used | Trap breaches | Contradicted | Over time (5+ min) | Prep words (avg) |",
            "|---|---|---|---|---|---|---|---|---|---|---|---|---|",
        };
        var kinds = preps.Select(p => p.Kind).Concat(cards.Select(c => c.Get("kind"))).Where(k => k.Length > 0).Distinct().Order(StringComparer.Ordinal);
        foreach (var kind in kinds)
            foreach (var mo in months)
            {
                var these = cards.Where(c => c.Get("kind") == kind && c.Get("start").StartsWith(Key(mo), StringComparison.Ordinal)).ToList();
                var prepped = preps.Count(p => p.Kind == kind && p.Start.Year == mo.Year && p.Start.Month == mo.Month);
                int Sum(string key) => these.Sum(c => N(c, key));
                var over = these.Count(c => N(c, "real-minutes") > 0 && N(c, "real-minutes") >= N(c, "planned-minutes") + 5);
                lines.Add($"| {kind} | {Key(mo)} | {prepped} | {these.Count} | {Pct(Sum("discussed"), Sum("items"))} | {Pct(Sum("they-raised"), Sum("items"))} | "
                          + $"{Avg(Sum("missed"), these.Count)} | {Pct(Sum("missed-in-sources"), Sum("missed"))} | {Sum("reference-used")} | {Sum("trap-breaches")} | "
                          + $"{Sum("contradicted")} | {over} | {Avg(Sum("prep-words"), these.Count)} |");
            }
        if (lines.Count == 4)
            lines.Add("| (none) | | | | | | | | | | | | |");
        lines.Add("");
        lines.Add("Preps minus scored: meetings with no record (unrecorded, or a kind without records), or not scored yet.");
        return string.Join("\n", lines);
    }
}
