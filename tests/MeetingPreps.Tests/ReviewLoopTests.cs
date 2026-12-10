using System.Text.Json.Nodes;
using ClaudeHeadless;
using PyCompat;
using WinBackground;

using MeetingPreps.Parity;

namespace MeetingPreps.Tests;

/// <summary>1.18.0: the review that runs itself. Scorecards queued when a record lands, written by `score`; the checks
/// without a model; the next prep reading the last scorecards; an unrecorded meeting asked about once; the monthly
/// document series; review-stats. Made-up people, meetings and terms only.</summary>
public sealed class ReviewLoopTests
{
    private static string Loop(string extra = "") => Fixture.Settings.ReplaceLineEndings("\n")
        .Replace("[kind.report]\n", "[kind.report]\nrecords = [\"team/{slug}/one-to-ones/{date}*.md\", \"team/{slug}/one-to-ones/summaries/{date}*.md\"]\nwords = 40\ntop_words = 6\n", StringComparison.Ordinal)
        .Replace("[kind.manager]\n", "[kind.manager]\nrecords = [\"me/one-to-ones/{date}*.md\"]\nask_if_unrecorded = false\n", StringComparison.Ordinal)
        .Replace("[kind.leads]\n", "[kind.leads]\nrecords = [\"meetings/series/{slug}/{date}*.md\"]\n", StringComparison.Ordinal)
        + $"""

        [score]
        enabled = true
        group_never_terms = ["Bluebird"]

        [review]
        file = "queue.json"
        source = "preps"
        lock = "mp-review-test-{Guid.NewGuid():N}"
        {extra}
        """;

    private static Fixture Make(DateTime now, string extra = "") => new(Loop(extra), now);

    private static PrepsHost Host(Fixture f, JobQueue queue, IProcessRunner? processes = null) => new()
    {
        Clock = f.Clock, Claude = new Fixture.Claude(f), Processes = processes ?? new Fixture.Processes(f), Retry = (_, _, _) => true,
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

    private static string Prep(Fixture f, string file, string start, string end = "11:30", string subject = "Sam 1:1", string kind = "report",
        string? person = "Sam Jones", string? series = null, string body = "# Sam 1:1\n\n## In 60 seconds\nShort.\n", string? eventId = null,
        bool attending = true) =>
        Put(f, "preps/" + file, "---\n" + (eventId is null ? "" : $"event-id: {eventId}\n") + $"start: {start}\nend: {end}\nsubject: {subject}\nkind: {kind}\n"
                                + (series is null ? $"person: {person}\n" : $"series: {series}\n") + (attending ? "" : "attending: no\n")
                                + "written: 2026-11-01T07:00\n---\n" + body);

    private const string Transcript = "**Sam 1:1-20261111_110200UTC-Meeting Recording**\n\n11 November 2026, 11:02am\n\n41m 12s\n\n**Sam Jones** 0:01\nHello.\n";

    private static List<JsonObject> Items(Fixture f) => [.. f.Config.Review!.Open().Items()];

    // ---- settings ------------------------------------------------------------------------------------------

    [Fact]
    public void Score_settings_have_defaults_and_kinds_take_records_budgets_and_ask()
    {
        using var f = Make(new DateTime(2026, 11, 11, 12, 0, 0));
        var score = f.Config.Score;
        Assert.True(score.Enabled);
        Assert.Null(score.Kinds);
        Assert.Equal(7, score.Days);
        Assert.Equal(Path.Combine(f.Config.Output, "scorecards"), score.Folder);
        Assert.Equal(["Bluebird"], score.GroupNeverTerms);
        var report = f.Config.Kinds["report"];
        Assert.Equal((40, 6, true), (report.Words, report.TopWords, report.AskIfUnrecorded));
        Assert.Equal(2, report.Records.Count);
        Assert.False(f.Config.Kinds["manager"].AskIfUnrecorded);

        using var off = new Fixture();
        Assert.False(off.Config.Score.Enabled);
        Assert.Null(off.Config.Kinds["report"].Words);
        Assert.True(off.Config.Kinds["report"].AskIfUnrecorded);
    }

    [Theory]
    [InlineData("[score]\nenabled = true\nmystery = 1\n", "which it doesn't know")]
    [InlineData("[score]\nkinds = [\"nope\"]\n", "has no [kind.nope]")]
    [InlineData("[score]\ndays = 90\n", "from 1 to 31")]
    [InlineData("[score]\nfolder = \"../elsewhere\"\n", "inside the workspace")]
    [InlineData("[score]\ngroup_never_terms = [\" \"]\n", "an empty term")]
    [InlineData("[kind.extra]\ndescribe = \"x\"\nrules = \"y\"\nwords = 0\n", "a whole number of words")]
    [InlineData("[kind.extra]\ndescribe = \"x\"\nrules = \"y\"\nask_if_unrecorded = \"no\"\n", "true or false")]
    [InlineData("[kind.doc]\ndescribe = \"x\"\nrules = \"y\"\ndocument = true\n[score]\nkinds = [\"doc\"]\n", "only preps are scored")]
    [InlineData("[kind.doc]\ndescribe = \"x\"\nrules = \"y\"\ndocument = true\n[series.\"Monthly\"]\nkind = \"doc\"\nmonthly = true\nfile = \"{date}.md\"\nweekly = [{day = \"Mon\", start = \"09:00\", end = \"10:00\"}]\n", "a monthly series is written on the first working day")]
    [InlineData("[kind.doc]\ndescribe = \"x\"\nrules = \"y\"\ndocument = true\n[series.\"Monthly\"]\nkind = \"doc\"\nmonthly = true\nfile = \"review.md\"\n", "{month} or {last_month}")]
    [InlineData("[series.\"Monthly\"]\nkind = \"report\"\nmonthly = true\nfile = \"{month}.md\"\n", "needs document = true")]
    public void Bad_score_and_monthly_settings_are_refused(string extra, string says)
    {
        var settings = Fixture.Settings.ReplaceLineEndings("\n").Replace("[aliases]", extra + "\n[aliases]", StringComparison.Ordinal);
        var error = Assert.ThrowsAny<Exception>(() => new Fixture(settings));
        Assert.Contains(says, error.Message, StringComparison.Ordinal);
    }

    // ---- layer 1: the sweep queues a scorecard, and `score` writes it ----------------------------------------

    [Fact]
    public void A_transcript_for_a_prepped_meeting_queues_one_score_job()
    {
        using var f = Make(new DateTime(2026, 11, 11, 12, 0, 0));
        Prep(f, "2026-11-11-sam-jones-prep.md", "2026-11-11T11:00");
        Put(f, "team/sam-jones/one-to-ones/2026-11-11.md", Transcript);
        var queue = new JobQueue(Path.Combine(f.Dir, "queue"));
        var engine = new Engine(f.Config, new Fixture.NoGraph(), f.Log.Add, Host(f, queue));
        Assert.Equal(1, engine.Sweep(f.Clock.Now(), ask: true));
        var job = Assert.Single(queue.Pending());
        Assert.Equal([@"C:\tools\meeting-preps.exe", "--config", f.Config.Path, "score", "preps/2026-11-11-sam-jones-prep.md"], job.Argv);
        Assert.Equal(0, engine.Sweep(f.Clock.Now(), ask: true));   // queued once
        Assert.Empty(Items(f));                                     // silent: no review item
    }

    [Fact]
    public void A_meeting_still_running_a_declined_one_or_a_kind_without_records_isnt_scored()
    {
        using var f = Make(new DateTime(2026, 11, 11, 11, 15, 0));
        Prep(f, "2026-11-11-sam-jones-prep.md", "2026-11-11T11:00");   // ends 11:30
        Put(f, "team/sam-jones/one-to-ones/2026-11-11.md", Transcript);
        Prep(f, "2026-11-11-leads-prep.md", "2026-11-11T09:00", "10:00", "Leads weekly", "leads", series: "Leads weekly", attending: false);
        Put(f, "meetings/series/leads-weekly/2026-11-11.md", "**Kim Lee** 0:01\nHi.\n");
        var queue = new JobQueue(Path.Combine(f.Dir, "queue"));
        Assert.Equal(0, new Engine(f.Config, new Fixture.NoGraph(), f.Log.Add, Host(f, queue)).Sweep(f.Clock.Now(), ask: true));
        Assert.Empty(queue.Pending());
    }

    [Fact]
    public void A_summary_alone_waits_for_the_next_morning_then_is_scored()
    {
        using var f = Make(new DateTime(2026, 11, 10, 17, 0, 0));
        Prep(f, "2026-11-10-sam-jones-prep.md", "2026-11-10T10:00", "10:30");
        Put(f, "team/sam-jones/one-to-ones/summaries/2026-11-10.md", "---\ndate: 2026-11-10\ntitle: Sam 1:1\n---\n# Sam 1:1\n\n## Key points\n- Rollout.\n");
        var queue = new JobQueue(Path.Combine(f.Dir, "queue"));
        Assert.Equal(0, new Engine(f.Config, new Fixture.NoGraph(), f.Log.Add, Host(f, queue)).Sweep(f.Clock.Now(), ask: true));
        f.Clock = Clock.Fixed(new DateTime(2026, 11, 11, 7, 5, 0), ScenarioRunner.London);
        Assert.Equal(1, new Engine(f.Config, new Fixture.NoGraph(), f.Log.Add, Host(f, queue)).Sweep(f.Clock.Now(), ask: true));
    }

    [Fact]
    public void Score_writes_the_scorecard_with_its_counts_and_the_recorded_length()
    {
        using var f = Make(new DateTime(2026, 11, 11, 12, 0, 0));
        Prep(f, "2026-11-11-sam-jones-prep.md", "2026-11-11T11:00", body: "# Sam 1:1\n\n## In 60 seconds\nOne two three.\n\n## Items\n- The rollout.\n");
        var transcript = Put(f, "team/sam-jones/one-to-ones/2026-11-11.md", Transcript);
        f.Replies.Add("COUNTS items=3 discussed=2 they-raised=1 missed=1 missed-in-sources=0 reference-used=0 owed-raised=1 trap-breaches=0 contradicted=1 real-minutes=38\n"
                      + "# Scorecard: Sam 1:1, Wed 11 Nov 2026\n\n## Prep items\n| Item | Discussed | Raised by | When |\n|---|---|---|---|\n| The rollout | yes | Sam | min 2 |\n");
        var engine = new Engine(f.Config, new Fixture.NoGraph(), f.Log.Add, Host(f, new JobQueue(Path.Combine(f.Dir, "queue"))));
        Assert.Equal(0, engine.Score("preps/2026-11-11-sam-jones-prep.md"));
        var prompt = Assert.Single(f.Prompts);
        Assert.Contains("The prep: preps/2026-11-11-sam-jones-prep.md (\"Sam 1:1\"", prompt, StringComparison.Ordinal);
        Assert.Contains("What happened: team/sam-jones/one-to-ones/2026-11-11.md.", prompt, StringComparison.Ordinal);
        Assert.Contains("Planned 30 minutes; the real length (the recording says 41 minutes)", prompt, StringComparison.Ordinal);
        var card = Path.Combine(f.Config.Output, "scorecards", "2026-11", "2026-11-11-sam-jones-prep.md");
        var text = File.ReadAllText(card).Replace("\r\n", "\n");
        Assert.StartsWith("---\nprep: preps/2026-11-11-sam-jones-prep.md\nstart: 2026-11-11T11:00\nend: 11:30\nsubject: Sam 1:1\nkind: report\nperson: Sam Jones\n"
                          + "scored-from: transcript\nrecords: [team/sam-jones/one-to-ones/2026-11-11.md]\nscored: 2026-11-11T12:00\n", text);
        Assert.Contains("\nplanned-minutes: 30\nitems: 3\ndiscussed: 2\n", text, StringComparison.Ordinal);
        Assert.Contains("\ncontradicted: 1\nreal-minutes: 41\n---\n# Scorecard: Sam 1:1, Wed 11 Nov 2026\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("COUNTS", text, StringComparison.Ordinal);
        Assert.Empty(Items(f));

        Assert.Equal(0, engine.Score("preps/2026-11-11-sam-jones-prep.md"));   // already scored: nothing
        Assert.Single(f.Prompts);
        Assert.True(File.Exists(transcript));
    }

    [Fact]
    public void A_record_that_isnt_of_the_meeting_is_left_and_not_queued_again()
    {
        using var f = Make(new DateTime(2026, 11, 11, 12, 0, 0));
        Prep(f, "2026-11-11-sam-jones-prep.md", "2026-11-11T11:00");
        Put(f, "team/sam-jones/one-to-ones/2026-11-11.md", Transcript);
        f.Replies.Add("NOT THIS MEETING");
        var queue = new JobQueue(Path.Combine(f.Dir, "queue"));
        var engine = new Engine(f.Config, new Fixture.NoGraph(), f.Log.Add, Host(f, queue));
        Assert.Equal(0, engine.Score("2026-11-11-sam-jones-prep.md"));
        Assert.False(Directory.Exists(Path.Combine(f.Config.Output, "scorecards")));
        Assert.Equal(0, engine.Sweep(f.Clock.Now(), ask: true));
        Assert.Empty(queue.Pending());
    }

    [Fact]
    public void Two_meetings_with_someone_in_a_day_each_get_the_recording_that_started_in_it()
    {
        using var f = Make(new DateTime(2026, 11, 11, 17, 0, 0));
        var morning = Prep(f, "2026-11-11-sam-jones-prep.md", "2026-11-11T11:00");
        var afternoon = Prep(f, "2026-11-11-sam-jones-budget-prep.md", "2026-11-11T15:00", "15:30", "Budget");
        Put(f, "team/sam-jones/one-to-ones/2026-11-11.md", Transcript);
        Put(f, "team/sam-jones/one-to-ones/2026-11-11-budget.md", "**Budget**\n\n11 November 2026, 3:04pm\n\n20m 0s\n\n**Sam Jones** 0:01\nNumbers.\n");
        var engine = new Engine(f.Config, new Fixture.NoGraph(), f.Log.Add, Host(f, new JobQueue(Path.Combine(f.Dir, "queue"))));
        Assert.Equal(["2026-11-11.md"], engine.Records(engine.ReadMeeting(morning)!).Transcripts.Select(Path.GetFileName));
        Assert.Equal(["2026-11-11-budget.md"], engine.Records(engine.ReadMeeting(afternoon)!).Transcripts.Select(Path.GetFileName));
    }

    // ---- layer 4: a meeting with no record by the next morning -----------------------------------------------

    [Fact]
    public void An_unrecorded_meeting_is_asked_about_once_unless_its_kind_says_covered_unless_noted()
    {
        using var f = Make(new DateTime(2026, 11, 11, 8, 0, 0));
        Prep(f, "2026-11-10-sam-jones-prep.md", "2026-11-10T10:00", "10:30", eventId: "ev-sam");
        Prep(f, "2026-11-10-pat-boss-prep.md", "2026-11-10T14:00", "14:30", "Pat 1:1", "manager", "Pat Boss", eventId: "ev-pat");
        Prep(f, "2026-11-10-kim-lee-prep.md", "2026-11-10T16:00", "16:30", "Kim 1:1", person: "Kim Lee", eventId: "ev-gone");
        var sam = Fixture.Event("Sam 1:1", "2026-11-10T10:00", "2026-11-10T10:30", "Sam Jones");
        sam["id"] = "ev-sam";
        var pat = Fixture.Event("Pat 1:1", "2026-11-10T14:00", "2026-11-10T14:30", "Pat Boss");
        pat["id"] = "ev-pat";
        var queue = new JobQueue(Path.Combine(f.Dir, "queue"));
        var engine = new Engine(f.Config, new Calendar(sam, pat), f.Log.Add, Host(f, queue));
        Assert.Equal(0, engine.Sweep(f.Clock.Now(), ask: true));
        var item = Assert.Single(Items(f));
        Assert.Equal("unrecorded", (string)item["type"]!);
        Assert.Equal("What was covered in Sam 1:1, Tue 10 Nov 10:00? It wasn't recorded", (string)item["title"]!);
        Assert.Equal("team/sam-jones/one-to-ones/2026-11-10-notes.md", (string)item["notes"]!);
        Assert.Equal("preps/2026-11-10-sam-jones-prep.md", (string)item["prep"]!);
        Assert.Contains(f.Log, l => l.Contains("isn't in the calendar now (cancelled?)", StringComparison.Ordinal));
        Assert.Equal(0, engine.Sweep(f.Clock.Now(), ask: true));
        Assert.Single(Items(f));   // asked once

        // the owner's answer, filed as the notes the item names, is the record: it's scored
        Put(f, "team/sam-jones/one-to-ones/2026-11-10-notes.md", "# Notes\n- The rollout, and Sam's offer to lead it.\n");
        Assert.Equal(1, engine.Sweep(f.Clock.Now(), ask: true));
        Assert.EndsWith("2026-11-10-sam-jones-prep.md", Assert.Single(queue.Pending()).Argv[^1], StringComparison.Ordinal);
    }

    // ---- layer 2: the checks without a model -------------------------------------------------------------

    [Fact]
    public void Each_kind_of_breach_is_one_item_whose_list_grows_and_a_breach_is_raised_once()
    {
        using var f = Make(new DateTime(2026, 11, 11, 8, 0, 0));
        var engine = f.Engine();
        var words = string.Join(" ", Enumerable.Repeat("word", 50));
        var first = Prep(f, "2026-11-11-sam-jones-prep.md", "2026-11-11T11:00", body: $"# Sam 1:1\n\n## In 60 seconds\nOne two three four five six seven eight.\n\n## Items\n{words}\n");
        engine.Check(f.Plan(), first);
        var second = Prep(f, "2026-11-12-sam-jones-prep.md", "2026-11-12T11:00", body: $"# Sam 1:1\n\n## In 60 seconds\nShort.\n\n## Items\n{words}\n");
        engine.Check(f.Plan("2026-11-12T11:00", file: "2026-11-12-sam-jones-prep.md"), second);
        engine.Check(f.Plan(), first);   // again: nothing new
        var items = Items(f);
        Assert.Equal(2, items.Count);
        var over = items.Single(i => (string)i["check"]! == "words");
        Assert.Equal(("prep-check", "Preps over their kind's word budget"), ((string)over["type"]!, (string)over["title"]!));
        Assert.Equal("[\"preps/2026-11-11-sam-jones-prep.md\",\"preps/2026-11-12-sam-jones-prep.md\"]", over["preps"]!.ToJsonString());
        Assert.StartsWith("6", (string)over["details"]![0]!, StringComparison.Ordinal);
        var top = items.Single(i => (string)i["check"]! == "top");
        Assert.Equal("\"In 60 seconds\" is 8 words (budget 6)", (string)top["details"]![0]!);
        Assert.Empty(f.Notes);   // never a notification
    }

    [Fact]
    public void A_row_in_three_preps_running_is_flagged()
    {
        using var f = Make(new DateTime(2026, 11, 11, 8, 0, 0));
        const string table = "| Problem | Age |\n|---|---|\n| Platform migration plan | 6 weeks |\n| Hiring | 2 weeks |\n| Teams | new |\n";
        Prep(f, "2026-10-28-sam-jones-prep.md", "2026-10-28T11:00", body: "# Sam\n\n" + table);
        Prep(f, "2026-11-04-sam-jones-prep.md", "2026-11-04T11:00", body: "# Sam\n\n" + table.Replace("| Hiring | 2 weeks |\n", "", StringComparison.Ordinal));
        var now = Prep(f, "2026-11-11-sam-jones-prep.md", "2026-11-11T11:00", body: "# Sam\n\n" + table);
        f.Engine().Check(f.Plan(), now);
        var item = Assert.Single(Items(f));
        Assert.Equal("carried", (string)item["check"]!);
        Assert.Equal("1 row(s) in this prep and the two before it: Platform migration plan", (string)item["details"]![0]!);
    }

    [Fact]
    public void A_need_to_know_term_in_a_group_prep_is_flagged_without_naming_it()
    {
        using var f = Make(new DateTime(2026, 11, 11, 8, 0, 0));
        var path = Prep(f, "2026-11-17-leads-prep.md", "2026-11-17T11:00", "12:00", "Leads weekly", "leads", series: "Leads weekly",
            body: "# Leads\n\n## Items\n- The bluebird work is late.\n- Not bluebirds.\n");
        var plan = f.Plan("2026-11-17T11:00", "leads", null, "2026-11-17-leads-prep.md");
        plan.Series = "Leads weekly";
        f.Engine().Check(plan, path);
        var item = Assert.Single(Items(f));
        Assert.Equal("never-terms", (string)item["check"]!);
        Assert.Equal("a [score] group_never_terms term on line(s) 12", (string)item["details"]![0]!);
        Assert.DoesNotContain("luebird", item.ToJsonString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_prep_whose_meeting_has_gone_from_the_calendar_is_flagged_by_the_run()
    {
        using var f = Make(new DateTime(2026, 11, 11, 8, 0, 0));
        Prep(f, "2026-11-12-sam-jones-prep.md", "2026-11-12T11:00");
        var engine = new Engine(f.Config, new Calendar(), f.Log.Add, Host(f, new JobQueue(Path.Combine(f.Dir, "queue"))));
        Assert.Equal(0, engine.Run());
        var item = Assert.Single(Items(f));
        Assert.Equal("no-meeting", (string)item["check"]!);
        Assert.Equal("Sam 1:1, Thu 12 Nov 11:00: not in the calendar now (moved or cancelled?)", (string)item["details"]![0]!);
    }

    [Fact]
    public void Nothing_is_checked_or_scored_without_score_enabled()
    {
        using var f = new Fixture(Fixture.Settings + "\n[review]\nfile = \"queue.json\"\nsource = \"preps\"\nlock = \"mp-review-test-" + Guid.NewGuid().ToString("N") + "\"\n",
            new DateTime(2026, 11, 11, 12, 0, 0));
        var path = Prep(f, "2026-11-11-sam-jones-prep.md", "2026-11-11T11:00", body: "# Sam\n\n- Bluebird " + string.Join(" ", Enumerable.Repeat("w", 900)));
        var engine = f.Engine();
        engine.Check(f.Plan(), path);
        Assert.Equal(0, engine.Sweep(f.Clock.Now(), ask: true));
        Assert.Empty(Items(f));
    }

    // ---- layer 3: the next prep reads the last scorecards ------------------------------------------------

    [Fact]
    public void A_prep_is_pointed_at_its_last_three_scorecards()
    {
        using var f = Make(new DateTime(2026, 11, 18, 7, 0, 0));
        void Card(string month, string day, string person = "Sam Jones") =>
            Put(f, $"preps/scorecards/{month}/{day}-x-prep.md", $"---\nstart: {day}T11:00\nperson: {person}\n---\n# Scorecard\n");
        Card("2026-10", "2026-10-21");
        Card("2026-10", "2026-10-28");
        Card("2026-11", "2026-11-04");
        Card("2026-11", "2026-11-11");
        Card("2026-11", "2026-11-12", "Pat Boss");
        Card("2026-11", "2026-11-25");   // after this meeting: not yet
        var prompt = f.Engine().PrepPrompt(f.Plan("2026-11-18T11:00", file: "2026-11-18-sam-jones-prep.md"), f.Clock.Now()).Prompt;
        Assert.Contains("How the last meetings went: preps/scorecards/2026-11/2026-11-11-x-prep.md, preps/scorecards/2026-11/2026-11-04-x-prep.md, "
                        + "preps/scorecards/2026-10/2026-10-28-x-prep.md. Each is a scorecard", prompt, StringComparison.Ordinal);
        Assert.Contains("A finding\nfrom a meeting more than a month ago has expired", prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("2026-10-21", prompt, StringComparison.Ordinal);
    }

    // ---- layer 5: the monthly document, and its numbers --------------------------------------------------

    private const string Monthly = """

        [kind.prep-review]
        describe = "monthly review of {owner}'s preps"
        rules = "Look back on {last_month}; file it as {file}."
        document = true
        queue_type = "prep-review"
        context_commands = [["stats", "review-stats", "{last_month}"]]

        [series."Prep review"]
        kind = "prep-review"
        monthly = true
        folder = "reviews/prep-review"
        file = "{last_month}.md"
        """;

    [Fact]
    public void A_monthly_series_is_planned_on_the_first_working_day_and_caught_up_until_written()
    {
        using var f = Make(new DateTime(2026, 11, 30, 9, 0, 0), Monthly);
        var engine = new Engine(f.Config, new Calendar(), f.Log.Add, Host(f, new JobQueue(Path.Combine(f.Dir, "queue"))));
        var row = Assert.Single(engine.PlanRows(new DateOnly(2026, 11, 30), 5), p => p.Series == "Prep review");
        Assert.Equal(("2026-12-01T07:00", "2026-11.md", "prep-review"), (row.Start, row.File, row.Kind));
        Assert.Equal(Path.Combine(f.Config.Workspace, "reviews", "prep-review"), row.Folder);
        Assert.Contains(engine.PlanRows(new DateOnly(2026, 12, 4), 1), p => p.Series == "Prep review");   // not written: caught up
        Assert.DoesNotContain(engine.PlanRows(new DateOnly(2026, 12, 9), 1), p => p.Series == "Prep review");   // a week on: let go
        Assert.Equal("2027-01-01", Planner.FirstWorkingDay(2027, 1).ToString("yyyy-MM-dd", null));
        Assert.Equal("2027-05-03", Planner.FirstWorkingDay(2027, 5).ToString("yyyy-MM-dd", null));
        Put(f, "reviews/prep-review/2026-11.md", "# [DRAFT] Prep review\n");
        Assert.DoesNotContain(engine.PlanRows(new DateOnly(2026, 12, 4), 1), p => p.Series == "Prep review");
    }

    [Fact]
    public void The_monthly_document_is_written_with_its_month_and_queued_under_its_own_type()
    {
        using var f = Make(new DateTime(2027, 2, 1, 8, 0, 0), Monthly);
        Put(f, "reviews/prep-review/2026-12.md", "# Prep review, December\n");
        f.Always = "# Prep review, January 2027\n\n## By kind\n- Fine.";
        var ran = new List<string>();
        var host = Host(f, new JobQueue(Path.Combine(f.Dir, "queue")), new Recording(ran));
        var engine = new Engine(f.Config, new Calendar(), f.Log.Add, host);
        Assert.Equal(0, engine.Run());
        Assert.Equal(["stats review-stats 2027-01"], ran);
        var prompt = Assert.Single(f.Prompts);
        Assert.Contains("Output of `stats review-stats 2027-01`:\n| kind |", prompt, StringComparison.Ordinal);
        Assert.Contains("Look back on 2027-01; file it as reviews/prep-review/2027-01.md.", prompt, StringComparison.Ordinal);
        Assert.Contains("The latest earlier one is reviews/prep-review/2026-12.md.", prompt, StringComparison.Ordinal);
        var text = File.ReadAllText(Path.Combine(f.Config.Workspace, "reviews", "prep-review", "2027-01.md"));
        Assert.StartsWith("# [DRAFT] Prep review, January 2027", text, StringComparison.Ordinal);   // a document: no frontmatter, a draft
        var item = Assert.Single(Items(f));
        Assert.Equal(("prep-review", "[\"reviews/prep-review/2027-01.md\"]"), ((string)item["type"]!, item["files"]!.ToJsonString()));
        Assert.Equal(0, engine.Run());   // written: not again
        Assert.Single(f.Prompts);
    }

    private sealed class Recording(List<string> ran) : IProcessRunner
    {
        public Completed Run(ProcessRequest request)
        {
            ran.Add(string.Join(" ", request.Argv));
            return new Completed(0, "| kind |", "");
        }
    }

    [Fact]
    public void Review_stats_compare_a_month_with_the_one_before_by_kind()
    {
        using var f = Make(new DateTime(2026, 12, 1, 8, 0, 0));
        Prep(f, "2026-11-04-sam-jones-prep.md", "2026-11-04T11:00");
        Prep(f, "2026-11-11-sam-jones-prep.md", "2026-11-11T11:00");
        Prep(f, "2026-10-28-sam-jones-prep.md", "2026-10-28T11:00");
        Put(f, "preps/scorecards/2026-11/2026-11-04-sam-jones-prep.md",
            "---\nstart: 2026-11-04T11:00\nkind: report\nperson: Sam Jones\nprep-words: 900\nplanned-minutes: 30\nitems: 4\ndiscussed: 3\nthey-raised: 2\nmissed: 2\nmissed-in-sources: 1\ntrap-breaches: 1\ncontradicted: 0\nreal-minutes: 40\n---\n# S\n");
        Put(f, "preps/scorecards/2026-10/2026-10-28-sam-jones-prep.md",
            "---\nstart: 2026-10-28T11:00\nkind: report\nperson: Sam Jones\nprep-words: 1500\nplanned-minutes: 30\nitems: 6\ndiscussed: 2\nthey-raised: 0\nmissed: 0\nreal-minutes: 30\n---\n# S\n");
        var text = f.Engine().ReviewStats(null);
        Assert.StartsWith("Prep review numbers: 2026-11, with 2026-10 below it, by kind (from preps/scorecards).", text, StringComparison.Ordinal);
        Assert.Contains("| report | 2026-11 | 2 | 1 | 75% | 50% | 2 | 50% | 0 | 1 | 0 | 1 | 900 |", text, StringComparison.Ordinal);
        Assert.Contains("| report | 2026-10 | 1 | 1 | 33% | 0% | 0 | - | 0 | 0 | 0 | 0 | 1500 |", text, StringComparison.Ordinal);
    }

    // ---- the hook ----------------------------------------------------------------------------------------

    [Fact]
    public void The_hook_queues_the_scorecard_behind_the_update()
    {
        using var f = new Fixture("hook_queue = true\nhook_include = [\"team/*.md\"]\nhook_exclude = [\"*/summaries/*\"]\n" + Loop(), new DateTime(2026, 11, 11, 12, 0, 0));
        Prep(f, "2026-11-11-sam-jones-prep.md", "2026-11-11T11:00");
        var transcript = Put(f, "team/sam-jones/one-to-ones/2026-11-11.md", Transcript);
        var queue = new JobQueue(Path.Combine(f.Dir, "queue"));
        var started = 0;
        var host = new PrepsHost
        {
            Out = new StringWriter(), Err = new StringWriter(), Clock = f.Clock, Queue = queue, LockPrefix = "mp-test-",
            StartDetached = (_, _) => { started++; return new DetachedStart(4120, null, ""); },
            Exe = @"C:\tools\meeting-preps.exe", Claude = new Fixture.Claude(f),
            Graph = (_, _, _) => throw new InvalidOperationException("the queued hook reads no calendar"),
            Stdin = () => new StringReader(PyJson.Dump(new JsonObject { ["written"] = new JsonArray(transcript) })),
        };
        Assert.Equal(0, MeetingPreps.Cli.Run(["--config", f.Config.Path, "hook"], host));
        Assert.Equal(["update", "score"], queue.Pending().Select(j => j.Argv[3]));
        Assert.Equal(1, started);
        Assert.Empty(f.Prompts);
    }
}
