using System.Text.Json.Nodes;
using BackgroundTools.Outbound;

namespace MeetingPreps.Tests;

/// <summary>1.20.0: the owner's need-to-know terms, from the outbound guard's tiers beside the settings file. The prep
/// prompts carry the guard's block (the words go to the model); nothing printed, logged, raised or notified carries
/// a term; a group prep naming one is raised by alias. A made-up term ("Kestrel", heard as "kes trel", alias
/// "code name A") and made-up people and meetings only.</summary>
public sealed class NeedToKnowTests
{
    private const string Term = "Kestrel";

    private const string OwnerTier = """
        [[term]]
        alias = "code name A"
        term = "Kestrel"
        heard = ["kes trel"]
        patterns = ['\bkx-\d{3}\b']
        why = "Need-to-know (made up, for the tests)"

        """;

    private static string Scored => Fixture.Settings + $"""


        [score]
        enabled = true

        [review]
        file = "queue.json"
        source = "preps"
        lock = "mp-review-test-{Guid.NewGuid():N}"
        """;

    /// <summary>A fixture with the guard's tiers: the kit's (the library's own) and, unless null, the owner's.</summary>
    private static Fixture Make(string? owner = OwnerTier, string? settings = null, DateTime? now = null)
    {
        var f = new Fixture(settings, now ?? new DateTime(2026, 11, 11, 8, 0, 0));
        File.WriteAllText(Path.Combine(f.Dir, "outbound-guard-kit.toml"), OutboundGuard.KitTierText);
        if (owner is not null)
            File.WriteAllText(Path.Combine(f.Dir, "outbound-guard.toml"), owner.ReplaceLineEndings("\n"));
        return f;
    }

    private static void NoTerm(string text)
    {
        Assert.DoesNotContain(Term, text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("kes trel", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("kx-123", text, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class Calendar(params JsonObject[] events) : IGraph
    {
        public JsonObject Get(string url) => url.StartsWith("/me/chats", StringComparison.Ordinal) ? new JsonObject { ["value"] = new JsonArray() } : [];

        public IEnumerable<JsonNode?> Pages(string url, IReadOnlyDictionary<string, string>? headers = null) =>
            url.StartsWith("/me/calendarView", StringComparison.Ordinal) ? events.Select(e => (JsonNode?)e.DeepClone()) : [];
    }

    private static (int Code, string Out, string Err) Cli(Fixture f, IGraph graph, params string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var host = f.Host();
        var h = new PrepsHost
        {
            Out = output, Err = error, LogEcho = output, Clock = host.Clock, Claude = host.Claude, Processes = host.Processes, Retry = host.Retry,
            Notify = host.Notify, Graph = (_, _, _) => graph, LockPrefix = "mp-test-", Stdin = () => new StringReader(""),
            Env = name => name == "APPDATA" ? TestTemp.RunFolder : null,
        };
        return (MeetingPreps.Cli.Run(["--config", Path.Combine(f.Dir, "config.toml"), .. args], h), output.ToString(), error.ToString());
    }

    private static string Put(Fixture f, string rel, string text)
    {
        var path = Path.Combine(f.Config.Workspace, rel.Replace('/', '\\'));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return path;
    }

    // ---- the prompts -------------------------------------------------------------------------------------------

    [Fact]
    public void A_prep_prompt_ends_its_rules_with_the_terms_block_never_the_patterns()
    {
        using var f = Make();
        var (prompt, _) = f.Engine(new Calendar()).PrepPrompt(f.Plan(), f.Clock.Now());
        var block = prompt.IndexOf("**Need-to-know terms.**", StringComparison.Ordinal);
        Assert.True(block > prompt.IndexOf("- No code names.", StringComparison.Ordinal), "after the house rules");
        Assert.True(block < prompt.IndexOf("Diary", block, StringComparison.Ordinal), "before the context");
        Assert.Contains("code name A: *Kestrel* (also heard as *kes trel*)", prompt);
        Assert.Contains("The house rules below say where a prep may name them", prompt);
        Assert.DoesNotContain("kx-", prompt);
    }

    [Fact]
    public void With_no_terms_the_prompts_are_as_they_were()
    {
        using var plain = new Fixture();
        using var kitOnly = Make(owner: null);
        var before = plain.Engine(new Calendar()).PrepPrompt(plain.Plan(), plain.Clock.Now()).Prompt;
        var after = kitOnly.Engine(new Calendar()).PrepPrompt(kitOnly.Plan(), kitOnly.Clock.Now()).Prompt;
        Assert.DoesNotContain("Need-to-know terms", after);
        Assert.Equal(before.Replace(plain.Dir, ""), after.Replace(kitOnly.Dir, ""));
        Assert.Equal("", kitOnly.Config.Terms.RedactedBlock());
        Assert.Equal("Kestrel", kitOnly.Config.Terms.Redact("Kestrel"));
    }

    [Fact]
    public void Prompt_prints_the_aliases_while_the_model_is_given_the_words()
    {
        using var f = Make();
        var calendar = new Calendar(Fixture.Event("Sam 1:1", "2026-11-11T11:00", "2026-11-11T11:30", "Sam Jones"));
        var (code, output, _) = Cli(f, calendar, "prompt", "2026-11-11", "Sam Jones");
        Assert.Equal(0, code);
        Assert.Contains("[need-to-know terms: code name A]", output);
        NoTerm(output);

        f.Replies.Add("# Sam 1:1\n\n## Items\n- Ask about Kestrel.\n");
        Assert.Equal(0, Cli(f, calendar, "write", "2026-11-11", "Sam Jones").Code);
        Assert.Contains("code name A: *Kestrel*", Assert.Single(f.Prompts));
        // the prep is the owner's record: it keeps the term as written
        Assert.Contains("Ask about Kestrel.", File.ReadAllText(Path.Combine(f.Config.Output, "2026-11-11-sam-jones-prep.md")));
    }

    [Fact]
    public void An_update_prompt_ends_its_house_rules_with_the_block()
    {
        using var f = Make();
        File.WriteAllText(Path.Combine(f.Config.Output, "2026-11-11-sam-jones-prep.md"), "# Sam\n\n## Items\n");
        var theirs = Path.Combine(f.Dir, "work", "sam.md");
        File.WriteAllText(theirs, "**Sam Jones** 0:01\nThe rollout moved.\n");
        var engine = new Engine(f.Config, new Calendar(Fixture.Event("Sam 1:1", "2026-11-11T11:00", "2026-11-11T11:30", "Sam Jones")), f.Log.Add, f.Host());
        engine.Update([theirs]);
        var prompt = Assert.Single(f.Prompts);
        Assert.True(prompt.IndexOf("**Need-to-know terms.**", StringComparison.Ordinal) > prompt.IndexOf("- No code names.", StringComparison.Ordinal));
        Assert.Contains("code name A: *Kestrel*", prompt);
    }

    // ---- nothing shown carries a term -----------------------------------------------------------------------------

    [Fact]
    public void A_failed_prep_shows_no_term_on_screen_in_the_log_or_in_a_notification()
    {
        using var f = Make();
        var calendar = new Calendar(Fixture.Event("Kestrel with Sam", "2026-11-11T11:00", "2026-11-11T11:30", "Sam Jones"));
        var plan = Cli(f, calendar, "plan", "2026-11-11", "1");
        Assert.Equal(0, plan.Code);
        Assert.Contains("[code name A] with Sam", plan.Out);
        NoTerm(plan.Out);

        f.Replies.Add("Kestrel kes trel kx-123: no title, so not a prep");
        var (code, output, error) = Cli(f, calendar, "write", "2026-11-11", "Sam Jones");
        Assert.Equal(1, code);
        Assert.Contains("[code name A]", output + error);
        NoTerm(output + error);
        NoTerm(File.ReadAllText(f.Config.LogFile));
        Assert.Contains("Kestrel", Assert.Single(f.Prompts));   // the model was given it

        f.Failure = new InvalidOperationException("Kestrel fell over");
        Assert.Equal(1, Cli(f, calendar, "run").Code);
        var note = Assert.Single(f.Notes);
        Assert.Equal("Prep failed", note.Title);
        Assert.Contains("[code name A] with Sam", note.Lines[0]);
        NoTerm(string.Join("\n", note.Lines));
        NoTerm(File.ReadAllText(f.Config.LogFile));
    }

    [Fact]
    public void Review_items_are_redacted_but_keep_their_paths()
    {
        using var f = Make();
        var fields = f.Config.Terms.Redact(new JsonObject
        {
            ["title"] = "Prep for Kestrel review", ["meeting"] = "Kestrel review", ["details"] = new JsonArray("kx-123 on line 4"),
            ["files"] = new JsonArray("preps/2026-11-11-kestrel-prep.md"), ["prep"] = "preps/2026-11-11-kestrel-prep.md",
        });
        Assert.Equal("Prep for [code name A] review", (string)fields["title"]!);
        Assert.Equal("[code name A] review", (string)fields["meeting"]!);
        Assert.Equal("[code name A] on line 4", (string)fields["details"]![0]!);
        Assert.Equal("preps/2026-11-11-kestrel-prep.md", (string)fields["files"]![0]!);   // mark-read finds the item by its file
        Assert.Equal("preps/2026-11-11-kestrel-prep.md", (string)fields["prep"]!);
    }

    // ---- the group check ------------------------------------------------------------------------------------------

    [Fact]
    public void A_group_prep_naming_a_term_is_raised_by_alias_and_line()
    {
        using var f = Make(settings: Scored);
        var path = Put(f, "preps/2026-11-17-leads-prep.md",
            "---\nstart: 2026-11-17T11:00\nend: 12:00\nsubject: Leads weekly\nkind: leads\nseries: Leads weekly\nwritten: 2026-11-01T07:00\n---\n"
            + "# Leads\n\n## Items\n- The kes trel work is late.\n- Not kestrels.\n");
        var plan = f.Plan("2026-11-17T11:00", "leads", null, "2026-11-17-leads-prep.md");
        plan.Series = "Leads weekly";
        f.Engine().Check(plan, path);
        var item = Assert.Single(f.Config.Review!.Open().Items());
        Assert.Equal("never-terms", (string)item["check"]!);
        Assert.Equal("need-to-know term (code name A) on line(s) 12", (string)item["details"]![0]!);
        NoTerm(item.ToJsonString());
        Assert.DoesNotContain("estrel", item.ToJsonString(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void A_one_to_one_prep_may_name_a_term()
    {
        using var f = Make(settings: Scored);
        var path = Put(f, "preps/2026-11-11-sam-jones-prep.md",
            "---\nstart: 2026-11-11T11:00\nend: 11:30\nsubject: Sam 1:1\nkind: report\nperson: Sam Jones\nwritten: 2026-11-01T07:00\n---\n# Sam\n\n- Kestrel.\n");
        f.Engine().Check(f.Plan(), path);
        Assert.Empty(f.Config.Review!.Open().Items());
    }

    // ---- tiers that don't read --------------------------------------------------------------------------------------

    [Fact]
    public void An_owner_tier_that_wont_read_stops_the_prep_naming_the_file_only()
    {
        using var f = Make(owner: "[[term]]\nalias = \"code name A\"\nterm = \"Kestrel\nnot toml at all");
        var error = Assert.Throws<SettingsException>(() => f.Engine(new Calendar()).PrepPrompt(f.Plan(), f.Clock.Now()));
        Assert.Contains("outbound-guard.toml", error.Message);
        NoTerm(error.Message);

        var calendar = new Calendar(Fixture.Event("Sam 1:1", "2026-11-11T11:00", "2026-11-11T11:30", "Sam Jones"));
        var (code, output, err) = Cli(f, calendar, "write", "2026-11-11", "Sam Jones");
        Assert.Equal(1, code);
        Assert.Contains("outbound-guard.toml", output + err);
        Assert.Empty(f.Prompts);   // nothing written without the terms
    }

    [Fact]
    public void Terms_without_the_kit_tier_stop_the_prep_too()
    {
        using var f = Make();
        File.Delete(Path.Combine(f.Dir, "outbound-guard-kit.toml"));
        var error = Assert.Throws<SettingsException>(() => f.Engine(new Calendar()).PrepPrompt(f.Plan(), f.Clock.Now()));
        Assert.Contains("outbound-guard-kit.toml", error.Message);
    }
}
