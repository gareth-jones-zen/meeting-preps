using System.Text.Json.Nodes;
using ClaudeHeadless;
using PyCompat;

using MeetingPreps.Parity;

namespace MeetingPreps.Tests;

/// <summary>1.21.0: a folded-in meeting's records are the prep's too (absorbs), with the score held for the meeting's own
/// notes when only the folded-in one is recorded; and a meeting [score] skip_subjects or score: no leaves out is never
/// scored, asked about or given a notes file. Made-up people, meetings and subjects only.</summary>
public sealed class AbsorbedAndSkipTests
{
    /// <summary>The fixture's settings, scored: "Leads weekly" (kind leads) folds in "Leads pre-meet", which has a kind of
    /// its own with its own records.</summary>
    private static string Settings(string score = "", string leadsRecords = "\"meetings/series/{slug}/{date}*.md\"") =>
        Fixture.Settings.ReplaceLineEndings("\n")
            .Replace("[kind.report]\n", "[kind.report]\nrecords = [\"team/{slug}/one-to-ones/{date}*.md\", \"team/{slug}/one-to-ones/summaries/{date}*.md\"]\n", StringComparison.Ordinal)
            .Replace("[kind.leads]\n", $"[kind.leads]\nrecords = [{leadsRecords}]\n", StringComparison.Ordinal)
            .Replace("[series.\"Leads pre-meet\"]\nkind = \"leads\"\n", "[series.\"Leads pre-meet\"]\nkind = \"premeet\"\n", StringComparison.Ordinal)
            .Replace("[aliases]", """
                [kind.premeet]
                describe = "the leads' pre-meet"
                rules = "Short."
                records = ["meetings/series/{slug}/{date}*.md", "meetings/series/{slug}/summaries/{date}*.md"]

                [aliases]
                """, StringComparison.Ordinal)
        + $"""

        [score]
        enabled = true
        {score}

        [review]
        file = "queue.json"
        source = "preps"
        lock = "mp-review-test-{Guid.NewGuid():N}"
        """;

    private const string SkipReviews = "skip_subjects = ['\\bperformance review\\b', '\\b(probation|grievance)\\b']";

    private static PrepsHost Host(Fixture f, JobQueue queue) => new()
    {
        Clock = f.Clock, Claude = new Fixture.Claude(f), Processes = new Fixture.Processes(f), Retry = (_, _, _) => true,
        Notify = (title, lines) => f.Notes.Add((title, lines)), LockPrefix = "mp-test-", Out = TextWriter.Null, Err = TextWriter.Null,
        Queue = queue, Exe = @"C:\tools\meeting-preps.exe",
    };

    private sealed class Calendar(params JsonObject[] events) : IGraph
    {
        public JsonObject Get(string url) => url.StartsWith("/me/chats", StringComparison.Ordinal)
            ? new JsonObject { ["value"] = new JsonArray() }
            : new JsonObject { ["displayName"] = "Inbox", ["value"] = new JsonArray() };

        public IEnumerable<JsonNode?> Pages(string url, IReadOnlyDictionary<string, string>? headers = null) =>
            url.StartsWith("/me/calendarView", StringComparison.Ordinal) ? events.Select(e => (JsonNode?)e.DeepClone()).ToList() : [];
    }

    private static string Put(Fixture f, string rel, string text)
    {
        var path = Path.Combine(f.Config.Workspace, rel.Replace('/', '\\'));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    private static string Prep(Fixture f, string file, string start, string end, string subject, string kind, string? person = null, string? series = null,
        string extra = "", string? eventId = null) =>
        Put(f, "preps/" + file, "---\n" + (eventId is null ? "" : $"event-id: {eventId}\n") + $"start: {start}\nend: {end}\nsubject: {subject}\nkind: {kind}\n"
                                + (series is null ? $"person: {person}\n" : $"series: {series}\n") + extra
                                + "written: 2026-11-09T15:00\n---\n# " + subject + "\n\n## In 60 seconds\nShort.\n");

    /// <summary>Tuesday's leads prep, folding in the 10:00 pre-meet.</summary>
    private static string LeadsPrep(Fixture f, bool absorbed = true) =>
        Prep(f, "2026-11-10-leads-prep.md", "2026-11-10T11:00", "12:00", "Leads weekly", "leads", series: "Leads weekly", eventId: "ev-leads",
            extra: absorbed ? "absorbed: Leads pre-meet\nabsorbed-start: 10:00\nabsorbed-end: 10:30\n" : "");

    private static string Recording(string title, string utc, string spoken = "Hello.") =>
        $"**{title}-{utc}UTC-Meeting Recording**\n\n20m 0s\n\n**Kim Lee** 0:01\n{spoken}\n";

    private const string PreMeetTranscript = "meetings/series/leads-pre-meet/2026-11-10.md";

    private static JsonObject LeadsEvent()
    {
        var e = Fixture.Event("Leads weekly", "2026-11-10T11:00", "2026-11-10T12:00", "Sam Jones", "Kim Lee");
        e["id"] = "ev-leads";
        return e;
    }

    private static List<JsonObject> Items(Fixture f) => [.. f.Config.Review!.Open().Items()];

    // ---- 1. a folded-in meeting's records ----------------------------------------------------------------

    [Fact]
    public void An_absorbed_meetings_frontmatter_is_written_and_read()
    {
        var plan = new PlanRow("2026-11-10T11:00", "12:00", "Leads weekly") { Kind = "leads", Series = "Leads weekly", With = null };
        plan.Absorbed = ("Leads pre-meet", "2026-11-10T10:00", "10:30");
        var head = Engine.PrepFrontmatter(plan, new DateTime(2026, 11, 9, 15, 0, 0));
        Assert.Equal("---\nstart: 2026-11-10T11:00\nend: 12:00\nsubject: Leads weekly\nkind: leads\nseries: Leads weekly\n"
                     + "absorbed: Leads pre-meet\nabsorbed-start: 10:00\nabsorbed-end: 10:30\nwritten: 2026-11-09T15:00\n---\n", head);

        using var f = new Fixture(Settings(), new DateTime(2026, 11, 10, 12, 30, 0));
        var path = Put(f, "preps/2026-11-10-leads-prep.md", head + "# Leads\n");
        var m = f.Engine().ReadMeeting(path)!;
        Assert.Equal(("Leads pre-meet", new DateTime(2026, 11, 10, 10, 0, 0), new DateTime(2026, 11, 10, 10, 30, 0)), (m.Absorbed, m.AbsorbedStart, m.AbsorbedEnd));

        plan.Absorbed = null;
        Assert.DoesNotContain("absorbed", Engine.PrepFrontmatter(plan, new DateTime(2026, 11, 9, 15, 0, 0)), StringComparison.Ordinal);
        Assert.Null(f.Engine().ReadMeeting(LeadsPrep(f, absorbed: false))!.Absorbed);
    }

    [Fact]
    public void An_absorbed_series_transcript_is_a_record_of_the_prep()
    {
        // the owner's kind also names the pre-meet's folder (as before 1.21.0): the file is listed once, as the pre-meet's
        using var f = new Fixture(Settings(leadsRecords: "\"meetings/series/{slug}/{date}*.md\", \"meetings/series/leads-pre-meet/{date}*.md\""),
            new DateTime(2026, 11, 10, 12, 30, 0));
        var engine = f.Engine();
        var m = engine.ReadMeeting(LeadsPrep(f))!;
        Put(f, PreMeetTranscript, Recording("Leads pre-meet", "20261110_100200"));
        Put(f, "meetings/series/leads-pre-meet/summaries/2026-11-10.md", "---\ntranscript: ../2026-11-10.md\n---\n# Leads pre-meet\n");
        var records = engine.RecordsOf(m);
        Assert.Empty(records.Transcripts);
        Assert.Equal(["2026-11-10.md"], records.AbsorbedTranscripts.Select(Path.GetFileName));
        Assert.Equal(["2026-11-10.md"], records.AbsorbedOthers.Select(Path.GetFileName));
        var (transcripts, others) = engine.Records(m);
        Assert.Single(transcripts);
        Assert.Single(others);

        // without the owner's pattern, the pre-meet's own kind still finds it
        using var g = new Fixture(Settings(), new DateTime(2026, 11, 10, 12, 30, 0));
        Put(g, PreMeetTranscript, Recording("Leads pre-meet", "20261110_100200"));
        Assert.Single(g.Engine().RecordsOf(g.Engine().ReadMeeting(LeadsPrep(g))!).AbsorbedTranscripts);
    }

    [Fact]
    public void An_absorbed_transcript_outside_its_window_is_left_out()
    {
        using var f = new Fixture(Settings(), new DateTime(2026, 11, 10, 17, 0, 0));
        var engine = f.Engine();
        var m = engine.ReadMeeting(LeadsPrep(f))!;
        Put(f, PreMeetTranscript, Recording("Leads pre-meet", "20261110_150500"));   // 15:05: another meeting of theirs
        Put(f, "meetings/series/leads-pre-meet/summaries/2026-11-10.md", "---\ntranscript: ../2026-11-10.md\n---\n# Leads pre-meet\n");
        var records = engine.RecordsOf(m);
        Assert.False(records.OfAbsorbed);
        Assert.Equal(0, new Engine(f.Config, new Fixture.NoGraph(), f.Log.Add, Host(f, new JobQueue(Path.Combine(f.Dir, "queue")))).Sweep(f.Clock.Now(), ask: true));
    }

    [Fact]
    public void Only_the_absorbed_meetings_record_waits_for_the_morning_then_asks_and_holds()
    {
        foreach (var notesLand in new[] { true, false })
        {
            using var f = new Fixture(Settings(), new DateTime(2026, 11, 10, 12, 30, 0));
            LeadsPrep(f);
            Put(f, PreMeetTranscript, Recording("Leads pre-meet", "20261110_100200"));
            var queue = new JobQueue(Path.Combine(f.Dir, "queue"));
            Engine Engine() => new(f.Config, new Calendar(LeadsEvent()), f.Log.Add, Host(f, queue));

            Assert.Equal(0, Engine().Sweep(f.Clock.Now(), ask: true));   // the meeting's end: nothing queued
            Assert.Empty(queue.Pending());
            Assert.Empty(Items(f));

            f.Clock = Clock.Fixed(new DateTime(2026, 11, 11, 7, 5, 0), ScenarioRunner.London);
            Assert.Equal(0, Engine().Sweep(f.Clock.Now(), ask: false));   // the hook's sweep never asks
            Assert.Empty(Items(f));
            Assert.Equal(0, Engine().Sweep(f.Clock.Now(), ask: true));
            var item = Assert.Single(Items(f));
            Assert.Equal("unrecorded", (string)item["type"]!);
            Assert.Equal("What was covered in Leads weekly, Tue 10 Nov 11:00? It wasn't recorded (Leads pre-meet's record is in)", (string)item["title"]!);
            Assert.Equal("meetings/series/leads-weekly/2026-11-10-notes.md", (string)item["notes"]!);
            Assert.Equal(0, Engine().Sweep(f.Clock.Now(), ask: true));   // asked once, and held
            Assert.Single(Items(f));
            Assert.Empty(queue.Pending());

            if (notesLand)
            {
                f.Clock = Clock.Fixed(new DateTime(2026, 11, 11, 15, 0, 0), ScenarioRunner.London);
                Put(f, "meetings/series/leads-weekly/2026-11-10-notes.md", "# Notes\n- The rollout.\n");
                Assert.Equal(1, Engine().Sweep(f.Clock.Now(), ask: true));
            }
            else
            {
                f.Clock = Clock.Fixed(new DateTime(2026, 11, 11, 18, 0, 0), ScenarioRunner.London);
                Assert.Equal(0, Engine().Sweep(f.Clock.Now(), ask: true));   // still held that day
                f.Clock = Clock.Fixed(new DateTime(2026, 11, 12, 7, 5, 0), ScenarioRunner.London);
                Assert.Equal(1, Engine().Sweep(f.Clock.Now(), ask: true));   // the morning after: from what there is
                Assert.Contains(f.Log, l => l.Contains("no notes of its own by the morning after asking", StringComparison.Ordinal));
            }
            Assert.EndsWith("2026-11-10-leads-prep.md", Assert.Single(queue.Pending()).Argv[^1], StringComparison.Ordinal);
            Assert.Equal(0, Engine().Sweep(f.Clock.Now(), ask: true));   // queued once
        }
    }

    [Fact]
    public void A_main_meeting_transcript_still_queues_at_once()
    {
        using var f = new Fixture(Settings(), new DateTime(2026, 11, 10, 12, 30, 0));
        LeadsPrep(f);
        Put(f, PreMeetTranscript, Recording("Leads pre-meet", "20261110_100200"));
        Put(f, "meetings/series/leads-weekly/2026-11-10.md", Recording("Leads weekly", "20261110_110200"));
        var queue = new JobQueue(Path.Combine(f.Dir, "queue"));
        Assert.Equal(1, new Engine(f.Config, new Fixture.NoGraph(), f.Log.Add, Host(f, queue)).Sweep(f.Clock.Now(), ask: true));
        Assert.Contains(f.Log, l => l.EndsWith("2026-11-10-leads-prep.md (transcript)", StringComparison.Ordinal));
    }

    [Fact]
    public void The_scorecard_names_both_meetings_and_sums_the_planned_minutes()
    {
        using var f = new Fixture(Settings(), new DateTime(2026, 11, 11, 16, 0, 0));
        LeadsPrep(f);
        Put(f, PreMeetTranscript, Recording("Leads pre-meet", "20261110_100200"));
        Put(f, "meetings/series/leads-weekly/2026-11-10-notes.md", "# Notes\n- The rollout.\n");
        f.Replies.Add("COUNTS items=2 discussed=2 they-raised=1 missed=0 missed-in-sources=0 reference-used=0 owed-raised=0 trap-breaches=0 contradicted=0 real-minutes=0\n"
                      + "# Scorecard: Leads weekly, Tue 10 Nov 2026\n\n## Prep items\n| Item | Discussed | Raised by | When |\n|---|---|---|---|\n| The rollout | yes | Kim Lee | min 2 |\n");
        var engine = new Engine(f.Config, new Fixture.NoGraph(), f.Log.Add, Host(f, new JobQueue(Path.Combine(f.Dir, "queue"))));
        Assert.Equal(0, engine.Score("preps/2026-11-10-leads-prep.md"));
        var prompt = Assert.Single(f.Prompts);
        Assert.Contains("(\"Leads weekly\", Tuesday 10 November 2026, 11:00–12:00, with Leads pre-meet at 10:00–10:30 folded in; the leads meeting; "
                        + "it covers Leads pre-meet at 10:00–10:30 too, so the records may be of either meeting)", prompt, StringComparison.Ordinal);
        Assert.Contains("What happened: meetings/series/leads-pre-meet/2026-11-10.md, meetings/series/leads-weekly/2026-11-10-notes.md.", prompt, StringComparison.Ordinal);
        Assert.Contains("Planned 90 minutes;", prompt, StringComparison.Ordinal);
        var text = File.ReadAllText(Path.Combine(f.Config.Output, "scorecards", "2026-11", "2026-11-10-leads-prep.md")).Replace("\r\n", "\n");
        Assert.Contains("\nseries: Leads weekly\nabsorbed: Leads pre-meet\nscored-from: transcript\n", text, StringComparison.Ordinal);
        Assert.Contains("\nplanned-minutes: 90\n", text, StringComparison.Ordinal);
    }

    [Fact]
    public void A_prep_without_absorbed_frontmatter_is_scored_as_before()
    {
        using var f = new Fixture(Settings(), new DateTime(2026, 11, 10, 12, 30, 0));
        var engine = f.Engine();
        var m = engine.ReadMeeting(LeadsPrep(f, absorbed: false))!;
        Put(f, PreMeetTranscript, Recording("Leads pre-meet", "20261110_100200"));
        Assert.Empty(engine.Records(m).Transcripts);   // the pre-meet's folder isn't one of its records
        Put(f, "meetings/series/leads-weekly/2026-11-10.md", Recording("Leads weekly", "20261110_110200"));
        var queue = new JobQueue(Path.Combine(f.Dir, "queue"));
        Assert.Equal(1, new Engine(f.Config, new Fixture.NoGraph(), f.Log.Add, Host(f, queue)).Sweep(f.Clock.Now(), ask: true));

        // folding in a meeting that isn't a series here adds nothing, and says so once
        var odd = Prep(f, "2026-11-10-sam-jones-prep.md", "2026-11-10T14:00", "14:30", "Sam 1:1", "report", "Sam Jones",
            extra: "absorbed: Corridor chat\nabsorbed-start: 13:30\nabsorbed-end: 13:45\n");
        var oddMeeting = engine.ReadMeeting(odd)!;
        engine.RecordsOf(oddMeeting);
        engine.RecordsOf(oddMeeting);
        Assert.Single(f.Log, l => l.Contains("2026-11-10-sam-jones-prep.md: the meeting it folds in isn't a [series] here", StringComparison.Ordinal));
    }

    // ---- 2. never scored, asked about or given notes -------------------------------------------------------

    [Fact]
    public void A_subject_in_skip_subjects_is_never_scored_asked_or_given_notes()
    {
        using var f = new Fixture(Settings(SkipReviews), new DateTime(2026, 11, 10, 12, 0, 0));
        Prep(f, "2026-11-10-sam-jones-review-prep.md", "2026-11-10T10:00", "11:00", "Performance review with Sam Jones", "report", "Sam Jones",
            extra: "regular: no\n", eventId: "ev-review");
        Prep(f, "2026-11-10-kim-lee-probation-prep.md", "2026-11-10T14:00", "14:30", "Kim Lee: Probation check-in", "report", "Kim Lee", eventId: "ev-probation");
        Put(f, "team/sam-jones/one-to-ones/2026-11-10.md", Recording("Performance review with Sam Jones", "20261110_100200"));
        var review = Fixture.Event("Performance review with Sam Jones", "2026-11-10T10:00", "2026-11-10T11:00", "Sam Jones");
        review["id"] = "ev-review";
        var probation = Fixture.Event("Kim Lee: Probation check-in", "2026-11-10T14:00", "2026-11-10T14:30", "Kim Lee");
        probation["id"] = "ev-probation";
        var queue = new JobQueue(Path.Combine(f.Dir, "queue"));
        Engine Engine() => new(f.Config, new Calendar(review, probation), f.Log.Add, Host(f, queue));
        Assert.Equal(0, Engine().Sweep(f.Clock.Now(), ask: true));
        Assert.Empty(queue.Pending());

        f.Clock = Clock.Fixed(new DateTime(2026, 11, 11, 15, 0, 0), ScenarioRunner.London);   // 14:30's meeting over; the next morning
        Assert.Equal(0, Engine().Sweep(f.Clock.Now(), ask: true));
        Assert.Empty(queue.Pending());
        Assert.Empty(Items(f));   // never asked, so no notes file is named
        var state = (JsonObject)JsonNode.Parse(File.ReadAllText(Path.Combine(f.Dir, "state.json")))!["score"]!;
        Assert.Equal("excluded", (string)state["preps/2026-11-10-sam-jones-review-prep.md"]!["state"]!);
        Assert.Equal("excluded", (string)state["preps/2026-11-10-kim-lee-probation-prep.md"]!["state"]!);
    }

    [Fact]
    public void A_retitled_regular_one_to_one_is_excluded_too()
    {
        using var f = new Fixture(Settings(SkipReviews), new DateTime(2026, 11, 10, 12, 0, 0));
        // an occurrence of the regular 1:1, retitled: still the person's own kind, no regular: no
        Prep(f, "2026-11-10-sam-jones-prep.md", "2026-11-10T10:00", "10:30", "Sam Jones Performance Review", "report", "Sam Jones");
        Put(f, "team/sam-jones/one-to-ones/2026-11-10.md", Recording("Sam Jones Performance Review", "20261110_100200"));
        var queue = new JobQueue(Path.Combine(f.Dir, "queue"));
        Assert.Equal(0, new Engine(f.Config, new Fixture.NoGraph(), f.Log.Add, Host(f, queue)).Sweep(f.Clock.Now(), ask: true));
        Assert.Empty(queue.Pending());
    }

    [Fact]
    public void Score_no_in_a_prep_excludes_it()
    {
        using var f = new Fixture(Settings(), new DateTime(2026, 11, 10, 12, 0, 0));
        Prep(f, "2026-11-10-sam-jones-prep.md", "2026-11-10T10:00", "10:30", "Catch-up", "report", "Sam Jones", extra: "score: no\n");
        Put(f, "team/sam-jones/one-to-ones/2026-11-10.md", Recording("Catch-up", "20261110_100200"));
        var queue = new JobQueue(Path.Combine(f.Dir, "queue"));
        Assert.Equal(0, new Engine(f.Config, new Fixture.NoGraph(), f.Log.Add, Host(f, queue)).Sweep(f.Clock.Now(), ask: true));
        Assert.Empty(queue.Pending());
        Assert.Contains("score: 2026-11-10-sam-jones-prep.md: excluded (score: no)", f.Log);
    }

    [Fact]
    public void Score_no_survives_the_prep_being_written_again()
    {
        using var f = new Fixture(Settings(), new DateTime(2026, 11, 11, 8, 0, 0));
        Prep(f, "2026-11-11-sam-jones-prep.md", "2026-11-11T11:00", "11:30", "Sam / Alex 1:1", "report", "Sam Jones", extra: "score: no\n");
        f.Replies.Add("# Sam Jones 1:1, Wed 11 Nov\n*Written automatically.*\n\n## In 60 seconds\n- one");
        var e = Fixture.Event("Sam / Alex 1:1", "2026-11-11T11:00", "2026-11-11T11:30", "Sam Jones");
        e["type"] = "occurrence";
        var written = new Engine(f.Config, new Calendar(e), f.Log.Add, f.Host()).WriteOne(new DateOnly(2026, 11, 11), "Sam Jones");
        var header = BackgroundTools.Frontmatter.Frontmatter.Read(File.ReadAllText(written[0]));
        Assert.Equal("no", header.Get("score"));
    }

    [Fact]
    public void Score_by_hand_refuses_an_excluded_prep_unless_forced()
    {
        using var f = new Fixture(Settings(SkipReviews), new DateTime(2026, 11, 10, 12, 0, 0));
        Prep(f, "2026-11-10-sam-jones-review-prep.md", "2026-11-10T10:00", "11:00", "Performance review with Sam Jones", "report", "Sam Jones");
        Put(f, "team/sam-jones/one-to-ones/2026-11-10.md", Recording("Performance review with Sam Jones", "20261110_100200"));
        var engine = new Engine(f.Config, new Fixture.NoGraph(), f.Log.Add, Host(f, new JobQueue(Path.Combine(f.Dir, "queue"))));
        Assert.Equal(0, engine.Score("2026-11-10-sam-jones-review-prep.md"));
        Assert.Empty(f.Prompts);
        Assert.Contains("score: 2026-11-10-sam-jones-review-prep.md: excluded ([score] skip_subjects), so it isn't scored: its record is kept elsewhere. "
                        + "--force scores it anyway", f.Log);
        Assert.False(Directory.Exists(Path.Combine(f.Config.Output, "scorecards")));

        f.Replies.Add("COUNTS items=1 discussed=1 they-raised=0 missed=0 missed-in-sources=0 reference-used=0 owed-raised=0 trap-breaches=0 contradicted=0 real-minutes=0\n"
                      + "# Scorecard: x, Tue 10 Nov 2026\n\n## Prep items\n- x\n");
        Assert.Equal(0, engine.Score("2026-11-10-sam-jones-review-prep.md", force: true));   // the owner's explicit call
        Assert.Single(f.Prompts);
        Assert.True(File.Exists(Path.Combine(f.Config.Output, "scorecards", "2026-11", "2026-11-10-sam-jones-review-prep.md")));
    }

    [Fact]
    public void The_exclusion_is_logged_by_file_never_by_subject()
    {
        using var f = new Fixture(Settings(SkipReviews), new DateTime(2026, 11, 11, 12, 0, 0));
        Prep(f, "2026-11-10-sam-jones-review-prep.md", "2026-11-10T10:00", "11:00", "Performance review with Sam Jones", "report", "Sam Jones");
        Put(f, "team/sam-jones/one-to-ones/2026-11-10.md", Recording("Performance review with Sam Jones", "20261110_100200"));
        var engine = new Engine(f.Config, new Fixture.NoGraph(), f.Log.Add, Host(f, new JobQueue(Path.Combine(f.Dir, "queue"))));
        engine.Sweep(f.Clock.Now(), ask: true);
        engine.Sweep(f.Clock.Now(), ask: true);
        engine.Score("2026-11-10-sam-jones-review-prep.md");
        Assert.Single(f.Log, l => l == "score: 2026-11-10-sam-jones-review-prep.md: excluded ([score] skip_subjects)");   // once, not each run
        Assert.DoesNotContain(f.Log, l => l.Contains("performance review", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Review_stats_leave_excluded_preps_out()
    {
        using var f = new Fixture(Settings(SkipReviews), new DateTime(2026, 12, 1, 8, 0, 0));
        Prep(f, "2026-11-04-sam-jones-prep.md", "2026-11-04T11:00", "11:30", "Sam 1:1", "report", "Sam Jones");
        Prep(f, "2026-11-11-sam-jones-prep.md", "2026-11-11T11:00", "11:30", "Sam 1:1", "report", "Sam Jones", extra: "score: no\n");
        Prep(f, "2026-11-18-sam-jones-review-prep.md", "2026-11-18T10:00", "11:00", "Performance review with Sam Jones", "report", "Sam Jones");
        var text = f.Engine().ReviewStats("2026-11");
        Assert.Contains("| report | 2026-11 | 1 | 0 |", text, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("skip_subjects = ['(unclosed']", "[score] skip_subjects in", "isn't a valid regular expression")]
    [InlineData("skip_subjects = [' ']", "[score] skip_subjects in", "an empty pattern")]
    [InlineData("skip_subjects = 'performance review'", "[score] skip_subjects in", "a list of text")]
    public void A_bad_skip_subjects_pattern_is_refused(string line, string names, string says)
    {
        var error = Assert.ThrowsAny<Exception>(() => new Fixture(Settings(line)));
        Assert.Contains(names, error.Message, StringComparison.Ordinal);
        Assert.Contains(says, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Skip_subjects_are_read_and_matched_case_ignored()
    {
        using var f = new Fixture(Settings(SkipReviews));
        Assert.Equal(2, f.Config.Score.SkipSubjects.Count);
        Assert.True(f.Config.Score.Skips("Mid-year PERFORMANCE REVIEW: Sam"));
        Assert.True(f.Config.Score.Skips("Grievance hearing"));
        Assert.False(f.Config.Score.Skips("Performance reviewing tool demo"));
        Assert.False(f.Config.Score.Skips("Sam 1:1"));
        using var none = new Fixture(Settings());
        Assert.Empty(none.Config.Score.SkipSubjects);
        Assert.False(none.Config.Score.Skips("Performance review with Sam Jones"));
    }
}
