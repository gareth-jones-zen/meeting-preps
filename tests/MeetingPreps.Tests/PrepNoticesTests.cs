using System.Text.Json.Nodes;
using MeetingPreps.Parity;
using PyCompat;

namespace MeetingPreps.Tests;

/// <summary>1.13.0: preps are information, not to-dos. A prep is written without [DRAFT] (a document and the pre-read
/// keep it); [review] queue = "documents" queues only documents and the pre-read, whose item clears at the meeting's
/// start; `ready` lists the preps ready for the rest of today and the next working day; `plan --json` gives each
/// prep's updatedAt. Made-up people and meetings only.</summary>
public sealed class PrepNoticesTests
{
    private const string Documents = """

        [kind.weekly-update]
        describe = "weekly update"
        rules = "Write the week's update."
        document = true

        [series."Weekly update"]
        kind = "weekly-update"
        own_block = true
        file = "{week}-update.md"
        """;

    private static string Review(string queue = "") => $"""

        [review]
        file = "queue.json"
        source = "preps"
        lock = "mp-review-test-{Guid.NewGuid():N}"
        {queue}
        """;

    /// <summary>A calendar of these events; no mail or Teams.</summary>
    private sealed class Calendar(params JsonObject[] events) : IGraph
    {
        public bool Down { get; set; }

        public JsonObject Get(string url) => url.StartsWith("/me/chats", StringComparison.Ordinal)
            ? new JsonObject { ["value"] = new JsonArray() }
            : new JsonObject { ["displayName"] = "Inbox" };

        public IEnumerable<JsonNode?> Pages(string url, IReadOnlyDictionary<string, string>? headers = null)
        {
            if (Down)
                throw new IOException("502 Bad Gateway");
            return url.StartsWith("/me/calendarView", StringComparison.Ordinal) ? events.Select(e => (JsonNode?)e.DeepClone()).ToList() : [];
        }
    }

    private static Engine EngineOf(Fixture f, IGraph graph) => new(f.Config, graph, f.Log.Add, f.Host());

    private static string Preps(Fixture f, string name) => Path.Combine(f.Config.Output, name);

    private static void Write(string path, string text, DateTime? changed = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        if (changed is { } local)
            File.SetLastWriteTimeUtc(path, PyTime.At(ScenarioRunner.London, local).UtcDateTime);
    }

    // ---- the prep's title, and the parser ------------------------------------------------------------------

    [Theory]
    [InlineData("# Sam 1:1, Wed 11 Nov\n*Written automatically.*\n", false, "# Sam 1:1, Wed 11 Nov\n*Written automatically.*")]
    [InlineData("Here you go.\n\n# Sam 1:1\nbody\n", false, "# Sam 1:1\nbody")]
    [InlineData("# [DRAFT] Sam 1:1\nbody", false, "# Sam 1:1\nbody")]
    [InlineData("Sure.\n#  [DRAFT]Sam 1:1\nbody", false, "# Sam 1:1\nbody")]
    [InlineData("# [DRAFT] Weekly update\nbody", true, "# [DRAFT] Weekly update\nbody")]
    [InlineData("# Weekly update\nbody", true, "# [DRAFT] Weekly update\nbody")]
    [InlineData("Here it is.\n#  Weekly update\nbody", true, "# [DRAFT] Weekly update\nbody")]
    [InlineData("## Not a title\n#hashtag\nNO UPDATE", false, "")]
    [InlineData("## Not a title\nNO UPDATE", true, "")]
    public void The_file_starts_at_the_first_title_line_a_prep_loses_a_stray_marker_and_a_document_always_has_one(string reply, bool document, string expected) =>
        Assert.Equal(expected, Engine.FromTitle(reply, document));

    [Fact]
    public void A_document_written_without_its_marker_gets_one_and_says_so()
    {
        using var f = new Fixture(Fixture.Settings + Documents, now: new DateTime(2026, 11, 13, 9, 0, 0));
        var graph = new Calendar(Fixture.Event("Weekly update", "2026-11-13T15:00", "2026-11-13T16:00"));
        f.Replies.Add("# Weekly update, w/c 9 Nov\n\nThe week.");
        var written = EngineOf(f, graph).WriteOne(new DateOnly(2026, 11, 13), "Weekly update");

        Assert.Equal("# [DRAFT] Weekly update, w/c 9 Nov", File.ReadAllLines(Assert.Single(written))[0]);
        Assert.Contains("  the document's title had no [DRAFT]: added", f.Log);

        f.Replies.Add("# [DRAFT] Weekly update, w/c 9 Nov\n\nThe week.");   // with its marker: unchanged, not doubled
        f.Log.Clear();
        written = EngineOf(f, graph).WriteOne(new DateOnly(2026, 11, 13), "Weekly update");
        Assert.Equal("# [DRAFT] Weekly update, w/c 9 Nov", File.ReadAllLines(Assert.Single(written))[0]);
        Assert.DoesNotContain(f.Log, l => l.Contains("had no [DRAFT]", StringComparison.Ordinal));
    }

    [Fact]
    public void A_preps_prompt_asks_for_no_marker_but_its_pre_read_and_a_document_keep_theirs()
    {
        using var f = new Fixture();
        var engine = f.Engine(new Calendar());
        var (prep, _) = engine.PrepPrompt(f.Plan(kind: "manager", with: "Pat Boss", file: "p.md", companion: "2026-11-11-pat-boss-preread.md"),
            new DateTime(2026, 11, 11, 8, 0, 0));
        Assert.Contains("- The first line is \"# \" followed by a title naming the meeting and date.", prep);
        Assert.Contains("starting with the \"# \" title line.", prep);
        Assert.Contains("Its first line is \"# [DRAFT] \" and its title.", prep);   // the pre-read
        Assert.Equal(1, prep.Split("[DRAFT]").Length - 1);
        Assert.Contains("\"# [DRAFT]\" title line", PromptText.Document);
        Assert.Contains("\"# [DRAFT]\" title line", Engine.LeaveText);
    }

    [Fact]
    public void A_prep_is_written_without_its_marker_and_its_pre_read_with_one()
    {
        using var f = new Fixture(Fixture.Settings + Review());
        var graph = new Calendar(Fixture.Event("Pat 1:1", "2026-11-11T15:00", "2026-11-11T15:30", "Pat Boss"));
        f.Replies.Add("# [DRAFT] Pat 1:1, Wed 11 Nov\n*Written automatically.*\n\n## Items\n===COMPANION===\n# [DRAFT] Pre-read for Pat\nWords.");
        var written = EngineOf(f, graph).WriteOne(new DateOnly(2026, 11, 11), "Pat Boss");

        Assert.Equal(2, written.Count);
        Assert.Equal("# Pat 1:1, Wed 11 Nov", Fixture.Body(File.ReadAllText(written[0])).Split('\n')[0]);
        Assert.Equal("# [DRAFT] Pre-read for Pat", File.ReadAllLines(written[1])[0]);   // not doubled
        Assert.DoesNotContain(f.Log, l => l.Contains("had no [DRAFT]", StringComparison.Ordinal));
    }

    [Fact]
    public void A_companion_without_its_marker_is_written_with_one()
    {
        using var f = new Fixture();
        var graph = new Calendar(Fixture.Event("Pat 1:1", "2026-11-11T15:00", "2026-11-11T15:30", "Pat Boss"));
        f.Replies.Add("# Pat 1:1\nbody\n===COMPANION===\nThe pre-read:\n# Pre-read without a marker\nWords.");
        var written = EngineOf(f, graph).WriteOne(new DateOnly(2026, 11, 11), "Pat Boss");

        Assert.Equal(2, written.Count);
        Assert.Equal("# Pat 1:1", Fixture.Body(File.ReadAllText(written[0])).Split('\n')[0]);
        Assert.Equal(["# [DRAFT] Pre-read without a marker", "Words."], File.ReadAllLines(written[1]));
        Assert.Contains("  the pre-read's title had no [DRAFT]: added", f.Log);
    }

    [Fact]
    public void A_companion_with_no_title_line_isnt_written()
    {
        using var f = new Fixture();
        var graph = new Calendar(Fixture.Event("Pat 1:1", "2026-11-11T15:00", "2026-11-11T15:30", "Pat Boss"));
        f.Replies.Add("# Pat 1:1\nbody\n===COMPANION===\nNo pre-read this time.");
        Assert.Single(EngineOf(f, graph).WriteOne(new DateOnly(2026, 11, 11), "Pat Boss"));
        Assert.Contains("  no companion document in the reply", f.Log);
    }

    [Fact]
    public void A_reply_with_no_title_line_still_isnt_a_prep()
    {
        using var f = new Fixture();
        var graph = new Calendar(Fixture.Event("Sam 1:1", "2026-11-11T15:00", "2026-11-11T15:30", "Sam Jones"));
        f.Replies.Add("I couldn't read the notes.");
        var error = Assert.Throws<InvalidOperationException>(() => EngineOf(f, graph).WriteOne(new DateOnly(2026, 11, 11), "Sam Jones"));
        Assert.StartsWith("the reply wasn't a prep: ", error.Message);
    }

    [Theory]
    [InlineData(false, null, "Prep for Sam 1:1, Wed 18 Nov 08:45")]
    [InlineData(true, null, "Prep for Sam 1:1, Wed 18 Nov 08:45 [DRAFT]")]
    [InlineData(false, "preread.md", "Prep for Sam 1:1, Wed 18 Nov 08:45 [DRAFT]")]
    public void Only_a_document_or_a_write_with_a_pre_read_is_committed_as_a_draft(bool document, string? preread, string subject) =>
        Assert.Equal(subject, Publish.Subject("prep", "Sam 1:1", "2026-11-18T08:45", null, new Written(document, preread).Draft));

    // ---- [review] queue -----------------------------------------------------------------------------------

    [Fact]
    public void Queue_is_documents_by_default_and_anything_else_is_refused()
    {
        using var f = new Fixture(Fixture.Settings + Review());
        Assert.Equal(ReviewQueueMode.Documents, f.Config.ReviewMode);
        Assert.Equal("preps", f.Config.Review!.Source);
        File.WriteAllText(Path.Combine(f.Dir, "all.toml"), Fixture.Settings + Review("queue = \"all\""));
        Assert.Equal(ReviewQueueMode.All, Config.Load(Path.Combine(f.Dir, "all.toml")).ReviewMode);
        foreach (var bad in new[] { "queue = \"preps\"", "queue = true", "queue = \"All\"" })
        {
            File.WriteAllText(Path.Combine(f.Dir, "bad.toml"), Fixture.Settings + Review(bad));
            var error = Assert.Throws<SettingsException>(() => Config.Load(Path.Combine(f.Dir, "bad.toml")));
            Assert.StartsWith("queue under [review] in ", error.Message);
        }
        File.WriteAllText(Path.Combine(f.Dir, "other.toml"), Fixture.Settings + Review("act = true"));
        Assert.Contains("act under [review] in ", Assert.Throws<SettingsException>(() => Config.Load(Path.Combine(f.Dir, "other.toml"))).Message);
    }

    private static List<JsonObject> Items(Fixture f) => [.. f.Config.Review!.Open().Items()];

    private static (string Prep, string Preread) Files(Fixture f)
    {
        var prep = Preps(f, "2026-11-12-pat-boss-prep.md");
        var preread = Preps(f, "2026-11-12-pat-boss-preread.md");
        Write(prep, "# Pat\n");
        Write(preread, "# [DRAFT] Pre-read\n");
        return (prep, preread);
    }

    [Fact]
    public void With_documents_a_prep_its_update_and_refresh_raise_nothing_and_a_document_does()
    {
        using var f = new Fixture(Fixture.Settings + Review());
        var (prep, _) = Files(f);
        var log = new List<string>();
        DateTime Now() => new(2026, 11, 11, 8, 0, 0);
        Publish.After(f.Config, "prep", "Pat 1:1", "2026-11-12T09:00", [prep], null, Written.Prep, log.Add, Now);
        Publish.After(f.Config, "update", "Pat 1:1", "2026-11-12T09:00", [prep], "team pat", Written.Prep, log.Add, Now);
        Publish.After(f.Config, "refresh", "Pat 1:1", "2026-11-12T09:00", [prep], "email and Teams", Written.Prep, log.Add, Now);
        Assert.Empty(Items(f));
        Assert.Empty(log);

        var update = Preps(f, "2026-11-16-update.md");
        Write(update, "# [DRAFT] Weekly update\n");
        Publish.After(f.Config, "prep", "Weekly update", "2026-11-13T14:00", [update], null, Written.Doc, log.Add, Now);
        Publish.After(f.Config, "update", "Weekly update", "2026-11-13T14:00", [update], "team sam", Written.Doc, log.Add, Now);
        var items = Items(f);
        Assert.Equal(["prep", "update"], items.Select(i => (string)i["type"]!));
        Assert.All(items, i => Assert.Equal("[\"preps/2026-11-16-update.md\"]", i["files"]!.ToJsonString()));
        Assert.All(items, i => Assert.Null(i["clears"]));
        Assert.Equal(["  review: queued the prep under preps", "  review: queued the update under preps"], log);
    }

    [Fact]
    public void With_documents_a_prep_with_a_pre_read_raises_one_item_for_the_pre_read_alone()
    {
        using var f = new Fixture(Fixture.Settings + Review());
        var (prep, preread) = Files(f);
        var log = new List<string>();
        Publish.After(f.Config, "prep", "Pat 1:1", "2026-11-12T09:00", [prep, preread], null, new Written(false, preread), log.Add,
            () => new DateTime(2026, 11, 11, 14, 0, 0));

        var item = Assert.Single(Items(f));
        Assert.Equal(("preps", "prep"), ((string)item["source"]!, (string)item["type"]!));
        Assert.Equal("[\"preps/2026-11-12-pat-boss-preread.md\"]", item["files"]!.ToJsonString());
        Assert.Equal("Pre-read for Pat 1:1, 2026-11-12 09:00", (string)item["title"]!);
        Assert.Equal(("Pat 1:1", "2026-11-12T09:00", "start"), ((string)item["meeting"]!, (string)item["start"]!, (string)item["clears"]!));
        Assert.Equal(["  review: queued the pre-read under preps"], log);
    }

    [Fact]
    public void With_all_every_write_is_queued_as_before()
    {
        using var f = new Fixture(Fixture.Settings + Review("queue = \"all\""));
        var (prep, preread) = Files(f);
        DateTime Now() => new(2026, 11, 11, 8, 0, 0);
        Publish.After(f.Config, "prep", "Pat 1:1", "2026-11-12T09:00", [prep, preread], null, new Written(false, preread), _ => { }, Now);
        Publish.After(f.Config, "update", "Pat 1:1", "2026-11-12T09:00", [prep], "team pat", Written.Prep, _ => { }, Now);
        Publish.After(f.Config, "refresh", "Pat 1:1", "2026-11-12T09:00", [prep], "email and Teams", Written.Prep, _ => { }, Now);

        var items = Items(f);
        Assert.Equal(["prep", "update", "refresh"], items.Select(i => (string)i["type"]!));
        Assert.Equal("[\"preps/2026-11-12-pat-boss-prep.md\",\"preps/2026-11-12-pat-boss-preread.md\"]", items[0]["files"]!.ToJsonString());
        Assert.Equal("Pat 1:1, 2026-11-12 09:00", (string)items[0]["title"]!);
        Assert.All(items, i => Assert.Null(i["clears"]));
    }

    [Fact]
    public void The_engine_queues_the_pre_read_and_not_the_prep_or_its_update()
    {
        using var f = new Fixture(Fixture.Settings + Review());
        var graph = new Calendar(
            Fixture.Event("Pat 1:1", "2026-11-11T15:00", "2026-11-11T15:30", "Pat Boss"),
            Fixture.Event("Sam 1:1", "2026-11-11T16:00", "2026-11-11T16:30", "Sam Jones"));
        var engine = EngineOf(f, graph);
        f.Replies.Add("# Pat 1:1\nbody\n===COMPANION===\n# [DRAFT] Pre-read\nWords.");
        engine.WriteOne(new DateOnly(2026, 11, 11), "Pat Boss");
        f.Replies.Add("# Sam 1:1\nbody\n\n## Items\n");
        engine.WriteOne(new DateOnly(2026, 11, 11), "Sam Jones");
        var transcript = Path.Combine(f.Config.Workspace, "team", "sam.md");
        Write(transcript, "**Sam Jones** 0:01\nThe rollout moved.\n");
        f.Replies.Add("NO UPDATE");   // Pat's (every transcript)
        f.Replies.Add("> **Update 09:00, from team sam** *(automatic)*\n> - **The rollout moved.**");
        engine.Update([transcript]);

        Assert.Contains("> **Update 09:00, from team sam** *(automatic)*", File.ReadAllLines(Preps(f, "2026-11-11-sam-jones-prep.md")));
        var item = Assert.Single(Items(f));
        Assert.Equal("[\"preps/2026-11-11-pat-boss-preread.md\"]", item["files"]!.ToJsonString());
        Assert.Equal("start", (string)item["clears"]!);
    }

    // ---- the pre-read's item clears at the meeting's start --------------------------------------------------

    private static void Queue(Fixture f, string start, bool clears, string source = "preps")
    {
        var fields = new JsonObject { ["meeting"] = "Pat 1:1", ["start"] = start, ["files"] = new JsonArray("preps/x.md"), ["title"] = $"Pre-read for Pat 1:1, {start}" };
        if (clears)
            fields["clears"] = "start";
        f.Config.Review!.Open().Add(source, "prep", fields);
    }

    [Theory]
    [InlineData(9, 59, 3)]
    [InlineData(10, 0, 2)]
    [InlineData(10, 1, 2)]
    public void A_pre_reads_item_clears_once_its_meeting_has_started(int hour, int minute, int left)
    {
        using var f = new Fixture(Fixture.Settings + Review());
        Queue(f, "2026-11-12T10:00", clears: true);
        Queue(f, "2026-11-12T09:00", clears: false);            // a document's: left for its skill
        Queue(f, "2026-11-12T09:00", clears: true, source: "other");   // another tool's
        var log = new List<string>();

        var cleared = Publish.ClearStarted(f.Config, new DateTime(2026, 11, 12, hour, minute, 0), log.Add, () => new DateTime(2026, 11, 12, hour, minute, 0));

        Assert.Equal(3 - left, cleared);
        Assert.Equal(left, f.Config.Review!.Open().Items().Count);
        Assert.Equal(cleared == 1 ? ["  review: cleared Pre-read for Pat 1:1, 2026-11-12T10:00: its meeting has started"] : [], log);
    }

    [Fact]
    public void Each_run_clears_the_started_pre_reads_and_a_dry_run_only_says_so()
    {
        using var f = new Fixture(Fixture.Settings + Review(), now: new DateTime(2026, 11, 12, 10, 5, 0));
        Queue(f, "2026-11-12T10:00", clears: true);
        Queue(f, "2026-11-12T16:00", clears: true);

        Assert.Equal(0, EngineOf(f, new Calendar()).Run(dryRun: true));
        Assert.Equal(2, Items(f).Count);
        Assert.Contains("  review: would clear Pre-read for Pat 1:1, 2026-11-12T10:00: its meeting has started", f.Log);

        Assert.Equal(0, EngineOf(f, new Calendar()).Run());
        Assert.Equal("2026-11-12T16:00", (string)Assert.Single(Items(f))["start"]!);
        Assert.Contains("  review: cleared Pre-read for Pat 1:1, 2026-11-12T10:00: its meeting has started", f.Log);
    }

    [Fact]
    public void Clearing_needs_no_calendar()
    {
        using var f = new Fixture(Fixture.Settings + Review(), now: new DateTime(2026, 11, 12, 10, 5, 0));
        Queue(f, "2026-11-12T10:00", clears: true);
        Assert.Throws<CalendarUnavailableException>(() => EngineOf(f, new Calendar { Down = true }).Run());
        Assert.Empty(Items(f));
    }

    // ---- ready ----------------------------------------------------------------------------------------------

    /// <summary>Friday 13 Nov 2026, 09:00: Sam's 08:00 has started, Pat's 14:00 (with its pre-read) is to come, the
    /// weekly update is a document, Kim is nobody the settings name, a Saturday meeting isn't a working day, and Monday's
    /// Sam 1:1 is the next working day's.</summary>
    private static (Fixture F, Calendar Graph) ReadyDay(bool files = true)
    {
        var f = new Fixture(Fixture.Settings + Documents, now: new DateTime(2026, 11, 13, 9, 0, 0));
        var graph = new Calendar(
            Fixture.Event("Sam early", "2026-11-13T08:00", "2026-11-13T08:30", "Sam Jones"),
            Fixture.Event("Pat 1:1", "2026-11-13T14:00", "2026-11-13T14:30", "Pat Boss"),
            Fixture.Event("Weekly update", "2026-11-13T15:00", "2026-11-13T16:00"),
            Fixture.Event("Kim chat", "2026-11-13T16:00", "2026-11-13T16:30", "Kim Lee"),
            Fixture.Event("Saturday Sam", "2026-11-14T10:00", "2026-11-14T10:30", "Sam Jones"),
            Fixture.Event("Sam 1:1", "2026-11-16T11:00", "2026-11-16T11:30", "Sam Jones"));
        if (files)
        {
            Write(Preps(f, "2026-11-13-sam-jones-prep.md"), "# Sam early\n");
            Write(Preps(f, "2026-11-13-pat-boss-prep.md"), "# Pat 1:1\n*Written automatically.*\n\n"
                + "> **Update 08:40, from team pat-2026-11-12** *(automatic: check quotes against the transcript)*\n> - **x**\n\n"
                + "> **Update 17:30, from team pat-2026-11-11** *(automatic: check quotes against the transcript)*\n> - **y**\n\n## Items\n",
                new DateTime(2026, 11, 13, 8, 45, 0));
            Write(Preps(f, "2026-11-13-pat-boss-preread.md"), "# [DRAFT] Pre-read\n");
            Write(Preps(f, "2026-11-16-update.md"), "# [DRAFT] Weekly update\n");
            Write(Preps(f, "2026-11-14-sam-jones-prep.md"), "# Saturday\n");
            Write(Preps(f, "2026-11-16-sam-jones-prep.md"), "# Sam 1:1\n\n"
                + "> **Update 16:20, from email and Teams since the prep was written** *(automatic: check against the messages)*\n> - **z**\n\n## Items\n",
                new DateTime(2026, 11, 12, 16, 25, 0));
        }
        return (f, graph);
    }

    private static (int Code, string Out, string Err) Cli(Fixture f, IGraph graph, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var host = new PrepsHost
        {
            Out = output, Err = error, Clock = f.Clock, Graph = (_, _, _) => graph, LockPrefix = "mp-test-", Notify = (_, _) => { },
            LogEcho = output, Env = name => name == "APPDATA" ? TestTemp.RunFolder : null,
        };
        return (MeetingPreps.Cli.Run(["--config", f.Config.Path, .. args], host), output.ToString(), error.ToString());
    }

    [Fact]
    public void Ready_names_todays_still_to_come_counts_the_next_working_days_and_the_updated_ones()
    {
        var (f, graph) = ReadyDay();
        using (f)
        {
            Assert.Contains(EngineOf(f, graph).Plans(new DateOnly(2026, 11, 13), 1), p => p.Series == "Weekly update");   // planned, but a document

            var (code, output, _) = Cli(f, graph, "ready");

            Assert.Equal(0, code);
            Assert.Equal("Preps ready: today 1 (Pat 1:1 14:00 + pre-read); Mon 16 Nov 1. "
                         + "Updated since written: Pat 1:1 (transcript, 08:40), Sam 1:1 (email and Teams, 16:20)." + Environment.NewLine, output);
        }
    }

    [Fact]
    public void Ready_says_when_there_are_none()
    {
        var (f, graph) = ReadyDay(files: false);
        using (f)
        {
            var (code, output, _) = Cli(f, graph, "ready");
            Assert.Equal(0, code);
            Assert.Equal("No preps ready for the rest of today or Mon 16 Nov." + Environment.NewLine, output);

            Write(Preps(f, "2026-11-16-sam-jones-prep.md"), "# Sam 1:1\n");
            Assert.Equal("Preps ready: today none; Mon 16 Nov 1." + Environment.NewLine, Cli(f, graph, "ready").Out);
        }
    }

    [Fact]
    public void Ready_json_has_the_same_data()
    {
        var (f, graph) = ReadyDay();
        using (f)
        {
            var (code, output, _) = Cli(f, graph, "ready", "--json");

            Assert.Equal(0, code);
            var json = JsonNode.Parse(output)!.AsObject();
            Assert.Equal("2026-11-13T09:00:00+00:00", (string)json["generated"]!);
            Assert.Null(json["calendarFrom"]);
            Assert.Equal("2026-11-13", (string)json["today"]!["date"]!);
            Assert.Equal("2026-11-16", (string)json["next"]!["date"]!);
            var pat = Assert.Single(json["today"]!["preps"]!.AsArray())!.AsObject();
            Assert.Equal(("Pat 1:1", "2026-11-13T14:00:00+00:00", "manager", "Pat Boss"),
                ((string)pat["subject"]!, (string)pat["start"]!, (string)pat["kind"]!, (string)pat["with"]!));
            Assert.Equal(("preps/2026-11-13-pat-boss-prep.md", "preps/2026-11-13-pat-boss-preread.md"), ((string)pat["path"]!, (string)pat["preread"]!));
            Assert.Equal((2, "2026-11-13T08:40", "transcript", "team pat-2026-11-12"),
                ((int)pat["updates"]!, (string)pat["updatedAt"]!, (string)pat["updateSource"]!, (string)pat["updateFrom"]!));
            var sam = Assert.Single(json["next"]!["preps"]!.AsArray())!.AsObject();
            Assert.Null(sam["preread"]);
            Assert.Equal(("2026-11-12T16:20", "email and Teams"), ((string)sam["updatedAt"]!, (string)sam["updateSource"]!));
            Assert.StartsWith("Preps ready: today 1 (Pat 1:1 14:00 + pre-read); Mon 16 Nov 1.", (string)json["text"]!);
        }
    }

    [Fact]
    public void Ready_says_in_one_line_when_the_calendar_cant_be_read()
    {
        var (f, graph) = ReadyDay();
        using (f)
        {
            graph.Down = true;
            var (code, output, _) = Cli(f, graph, "ready");
            Assert.Equal(1, code);
            Assert.Equal("Preps ready: unknown, calendar unavailable (OSError: 502 Bad Gateway), and there's no copy of an earlier read." + Environment.NewLine, output);

            graph.Down = false;
            Assert.Equal(0, Cli(f, graph, "ready").Code);   // keeps a copy of the calendar
            graph.Down = true;
            var (cached, text, _) = Cli(f, graph, "ready");
            Assert.Equal(0, cached);
            Assert.EndsWith("(From the calendar as read Fri 13 Nov 09:00: meeting changes since may be missing.)" + Environment.NewLine, text);
        }
    }

    [Theory]
    [InlineData("> **Update 09:12, from team sam** *(x)*\n", "2026-11-13T10:00", null, "2026-11-13T09:12")]
    [InlineData("> **Update 17:30, from team sam** *(x)*\n", "2026-11-13T08:45", null, "2026-11-12T17:30")]
    [InlineData("> **Update 09:12, from team sam** *(x)*\n", "2026-11-14T10:00", "2026-11-13T11:00", "2026-11-13T09:12")]   // edited after the meeting
    [InlineData("## Items\n", "2026-11-13T10:00", null, null)]
    public void An_updates_day_comes_from_the_files_last_change_or_the_meetings_start(string text, string changed, string? start, string? expected)
    {
        var at = PrepFile.UpdatedAt("# P\n\n" + text, PyTime.FromIso(changed), start is null ? null : PyTime.FromIso(start));
        Assert.Equal(expected, at is { } t ? PlanJson.Local(t) : null);
    }

    // ---- plan --json: updatedAt -----------------------------------------------------------------------------

    [Fact]
    public void Plan_json_gives_each_preps_newest_update_time()
    {
        var (f, graph) = ReadyDay();
        using (f)
        {
            var (code, output, _) = Cli(f, graph, "plan", "--from", "2026-11-13", "--days", "4", "--json");
            Assert.Equal(0, code);
            var meetings = JsonNode.Parse(output)!["meetings"]!.AsArray().Select(m => m!.AsObject()).ToList();
            JsonObject Prep(string subject) => meetings.Single(m => (string)m["subject"]! == subject)["prep"]!.AsObject();
            Assert.Equal("2026-11-13T08:40", (string)Prep("Pat 1:1")["updatedAt"]!);
            Assert.True(Prep("Pat 1:1")["companion"]!.AsObject().ContainsKey("updatedAt"));
            Assert.Null(Prep("Pat 1:1")["companion"]!["updatedAt"]);
            Assert.Equal("2026-11-12T16:20", (string)Prep("Sam 1:1")["updatedAt"]!);
            Assert.Null(Prep("Sam early")["updatedAt"]);
            Assert.False(Prep("Sam early")["draft"]!.GetValue<bool>());
            Assert.True(Prep("Sam early")["read"]!.GetValue<bool>());   // a prep is read from the start
            Assert.True(Prep("Kim chat").ContainsKey("updatedAt"));
            Assert.Null(Prep("Kim chat")["updatedAt"]);
        }
    }
}
