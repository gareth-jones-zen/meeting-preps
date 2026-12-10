using System.Text.Json.Nodes;

namespace MeetingPreps.Tests;

/// <summary>1.17.0: rules files in tiers (a kit's base, an organisation's, the owner's), rules_file as a list, the
/// precedence in the prompt; a meeting with someone that isn't their regular series named for the meeting; the
/// frontmatter on every prep. Made-up people and meetings only.</summary>
public sealed class TiersAndNamesTests
{
    private sealed class Calendar(params JsonObject[] events) : IGraph
    {
        public JsonObject Get(string url) => url.StartsWith("/me/chats", StringComparison.Ordinal)
            ? new JsonObject { ["value"] = new JsonArray() }
            : new JsonObject { ["displayName"] = "Inbox" };

        public IEnumerable<JsonNode?> Pages(string url, IReadOnlyDictionary<string, string>? headers = null) =>
            url.StartsWith("/me/calendarView", StringComparison.Ordinal) ? events.Select(e => (JsonNode?)e.DeepClone()).ToList() : [];
    }

    private static void Put(Fixture f, string rel, string text)
    {
        var path = Path.Combine(f.Dir, rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private static Fixture Tiered(string kinds)
    {
        var f = new Fixture(Fixture.Settings.Replace("[kind.report]", kinds + "\n\n[kind.report]", StringComparison.Ordinal));
        return f;
    }

    private static Config Reload(Fixture f) => Config.Load(Path.Combine(f.Dir, "config.toml"));

    private static void Settings(Fixture f, string settings) =>
        File.WriteAllText(Path.Combine(f.Dir, "config.toml"), settings.ReplaceLineEndings("\n"));

    private static JsonObject Single(JsonObject e, string type = "singleInstance", string? id = null)
    {
        e["type"] = type;
        if (id is not null)
            e["id"] = id;
        return e;
    }

    // ---- discovery -------------------------------------------------------------------------------------------

    [Fact]
    public void House_rules_are_found_in_their_tiers_kit_then_layers_then_the_owners()
    {
        using var f = new Fixture();
        Put(f, "house.kit.md", "**Kit rule.** The kit's.\r\n");
        Put(f, "house.acme.md", "**Layer rule.** The organisation's.");
        Put(f, "house.md.new", "a copy an update left: never a tier");
        Put(f, "house.local.md", "a copy: never a tier");
        var config = Reload(f);
        Assert.Equal(["kit", "acme", "owner"], config.HouseRuleFiles.Single().Tiers.Select(t => t.Who));
        Assert.Equal("**Kit rule.** The kit's.", config.HouseRuleFiles[0].Tiers[0].Text);   // stripped, "\n" line ends
        Assert.Contains("## The kit's base rules", config.HouseRules, StringComparison.Ordinal);
    }

    [Fact]
    public void A_missing_owners_file_is_fine_when_a_base_exists_and_nothing_at_all_is_refused()
    {
        using var f = new Fixture();
        Put(f, "preps/direct-report.kit.md", "**Base.** Read {name}'s 1:1s.");
        var settings = Fixture.Settings.Replace("rules = \"Read {name}'s notes in team/{slug}/ longitudinally. A brace in prose {like this} is fine.\"",
            "rules_file = \"preps/direct-report.md\"", StringComparison.Ordinal);
        Settings(f, settings);
        var config = Reload(f);
        Assert.Equal(["kit"], config.Kinds["report"].RuleFiles.Single().Tiers.Select(t => t.Who));
        Assert.Equal("**Base.** Read {name}'s 1:1s.", config.Kinds["report"].Rules);   // one tier: unframed, as before

        File.Delete(Path.Combine(f.Dir, "preps", "direct-report.kit.md"));
        var error = Assert.Throws<SettingsException>(() => Reload(f));
        Assert.Contains("rules_file names a file that isn't there", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_house_rules_file_with_no_tier_at_all_is_refused_as_before()
    {
        using var f = new Fixture();
        File.Delete(Path.Combine(f.Dir, "house.md"));
        var error = Assert.Throws<SettingsException>(() => Reload(f));
        Assert.Contains("house_rules in", error.Message, StringComparison.Ordinal);
        Assert.Contains("names a file that isn't there", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Rules_file_takes_a_list_composed_in_order_by_tier()
    {
        using var f = new Fixture();
        Put(f, "preps/direct-report.kit.md", "DR base.");
        Put(f, "preps/direct-report.md", "DR owner.");
        Put(f, "preps/direct-report-lead.kit.md", "Lead base.");
        Put(f, "preps/direct-report-lead.md", "Lead owner.");
        var settings = Fixture.Settings.Replace("rules = \"Read {name}'s notes in team/{slug}/ longitudinally. A brace in prose {like this} is fine.\"",
            "rules_file = [\"preps/direct-report.md\", \"preps/direct-report-lead.md\"]", StringComparison.Ordinal);
        Settings(f, settings);
        var kind = Reload(f).Kinds["report"];
        Assert.Equal(2, kind.RuleFiles.Count);
        Assert.Equal(
            "## The kit's base rules\n\nDR base.\n\nLead base.\n\n" + BackgroundTools.Tiers.Tiers.OwnerHeading + "\n\nDR owner.\n\nLead owner.",
            kind.Rules);
    }

    [Fact]
    public void A_list_naming_a_file_with_no_tier_is_refused()
    {
        using var f = new Fixture();
        Put(f, "preps/direct-report.md", "DR owner.");
        var settings = Fixture.Settings.Replace("rules = \"Read {name}'s notes in team/{slug}/ longitudinally. A brace in prose {like this} is fine.\"",
            "rules_file = [\"preps/direct-report.md\", \"preps/nowhere.md\"]", StringComparison.Ordinal);
        Settings(f, settings);
        var error = Assert.Throws<SettingsException>(() => Reload(f));
        Assert.Contains("nowhere.md", error.Message, StringComparison.Ordinal);
    }

    // ---- precedence ------------------------------------------------------------------------------------------

    [Fact]
    public void The_prep_block_puts_kit_then_layer_then_owner_with_kind_after_house_in_each()
    {
        var house = new RuleFile("c/house-rules.md", [
            new("kit", "c/house-rules.kit.md", "House kit."), new("acme", "c/house-rules.acme.md", "House acme."), new("owner", "c/house-rules.md", "House owner.")]);
        var kind = new RuleFile("c/direct-report.md", [
            new("kit", "c/direct-report.kit.md", "Kind kit for {name}."), new("owner", "c/direct-report.md", "Kind owner.")]);
        var block = RuleText.PrepBlock([house], [kind], "Alex", t => t.Replace("{name}", "Sam", StringComparison.Ordinal));
        const string Expected = """

            The rules for this prep follow, lowest precedence first: the kit's base rules, then the organisation's, then
            Alex's own. Within each, the house rules (for every prep) come first and the rules for this kind of meeting win
            over them. Where two rules differ, the later one wins, and all of them win over the rest of this prompt except the
            title line and the italic line under it. A kit or organisation rule whose bold lead-in Alex's rules list under
            "Not for me" doesn't apply.

            ## The kit's base rules: house rules, for every prep (house-rules.kit.md)

            House kit.

            ## The kit's base rules for this kind of meeting (direct-report.kit.md)

            Kind kit for Sam.

            ## The organisation's rules (acme): house rules, for every prep (house-rules.acme.md)

            House acme.

            ## Alex's rules: house rules, for every prep (house-rules.md)

            House owner.

            ## Alex's rules for this kind of meeting (direct-report.md)

            Kind owner.

            Files these rules name have tiers too (prep-inputs.md, say): read X.kit.md, then any X.<org>.md, then X.md beside
            it, the later winning where they differ; one that isn't there is skipped.

            """;
        Assert.Equal(Expected.ReplaceLineEndings("\n"), block);
    }

    [Fact]
    public void The_prompt_carries_the_rules_after_the_tools_own_and_the_kinds_rules_are_filled()
    {
        using var f = new Fixture();
        var prompt = f.Engine(new Calendar()).PrepPrompt(f.Plan(), new DateTime(2026, 11, 11, 7, 0, 0)).Prompt;
        var mustHold = prompt.IndexOf("Must hold:", StringComparison.Ordinal);
        var rules = prompt.IndexOf("The rules for this prep follow", StringComparison.Ordinal);
        Assert.True(mustHold > 0 && rules > mustHold);
        Assert.True(prompt.IndexOf("## Alex's rules: house rules", StringComparison.Ordinal)
                    < prompt.IndexOf("## Alex's rules for this kind of meeting", StringComparison.Ordinal));
        Assert.Contains("Read Sam Jones's notes in team/sam-jones/", prompt, StringComparison.Ordinal);
        Assert.Contains("{like this}", prompt, StringComparison.Ordinal);
        Assert.Contains(RuleText.TiersLine, prompt, StringComparison.Ordinal);
        Assert.DoesNotContain("House rules, which win", prompt, StringComparison.Ordinal);   // the old sentence, which put house over kind
    }

    [Fact]
    public void An_update_gets_the_house_rules_in_their_tiers_and_unchanged_without()
    {
        var plain = RuleText.House([RuleFile.Inline("- No code names.")]);
        Assert.Equal("\nHouse rules, which win where they differ from the above:\n- No code names.\n", plain);
        var tiered = RuleText.House([new RuleFile("h.md", [new("kit", "h.kit.md", "Kit."), new("owner", "h.md", "Mine.")])]);
        Assert.Contains("lowest precedence first", tiered, StringComparison.Ordinal);
        Assert.True(tiered.IndexOf("Kit.", StringComparison.Ordinal) < tiered.IndexOf("Mine.", StringComparison.Ordinal));
        Assert.EndsWith(RuleText.TiersLine + "\n", tiered, StringComparison.Ordinal);
    }

    // ---- file names --------------------------------------------------------------------------------------------

    [Fact]
    public void A_regular_series_keeps_its_name()
    {
        using var f = new Fixture();
        var row = Planner.Classify(f.Config, Single(Fixture.Event("Sam / Alex 1:1", "2026-11-11T11:00", "2026-11-11T11:30", "Sam Jones"), "occurrence"));
        Assert.Equal(("2026-11-11-sam-jones-prep.md", "report", false), (row.File, row.Kind, row.OneOff));
        var untyped = Planner.Classify(f.Config, Fixture.Event("Sam / Alex 1:1", "2026-11-11T11:00", "2026-11-11T11:30", "Sam Jones"));
        Assert.Equal("2026-11-11-sam-jones-prep.md", untyped.File);   // no type (an old calendar copy): regular, as before
    }

    [Fact]
    public void Another_meeting_with_them_is_named_for_its_topic()
    {
        using var f = new Fixture();
        var row = Planner.Classify(f.Config, Single(Fixture.Event("RE: Catch up with Sam re the IPv6 rollout plan", "2026-11-11T14:00", "2026-11-11T14:30", "Sam Jones")));
        Assert.Equal(("2026-11-11-sam-jones-the-ipv6-rollout-plan-prep.md", true), (row.File, row.OneOff));
        Assert.Equal("report", row.Kind);   // no single_topic_kind: their own kind
    }

    [Fact]
    public void A_subject_of_only_their_names_and_filler_falls_back_to_meeting()
    {
        using var f = new Fixture();
        var row = Planner.Classify(f.Config, Single(Fixture.Event("Alex Smith / Sam Jones 1-2-1 call", "2026-11-11T14:00", "2026-11-11T14:30", "Sam Jones")));
        Assert.Equal("2026-11-11-sam-jones-meeting-prep.md", row.File);
        Assert.Equal("", Planner.TopicSlug("Sam J catch-up", ["Sam J", "Sam Jones", "Alex Smith"]));   // an alias's words too
    }

    [Fact]
    public void A_long_subject_is_cut_at_a_word_boundary()
    {
        var slug = Planner.TopicSlug("Follow-on: the supplier's withdrawal notice for legacy broadband exchanges, and what it means", ["Sam Jones"]);
        Assert.True(slug.Length <= Planner.TopicLength, slug);
        Assert.Equal("follow-on-the-supplier-s-withdrawal", slug);
        Assert.Equal("deja-vu-review", Planner.TopicSlug("Déjà vu review", []));   // ASCII
        Assert.Equal("zoe-nunez-strasse-plan", Planner.TopicSlug("Zoë Ñúñez Straße plan", []));
    }

    [Fact]
    public void Two_on_one_day_with_the_same_name_get_a_number()
    {
        using var f = new Fixture();
        var plan = Planner.PlanAll(f.Config, [
            Single(Fixture.Event("Sam 1:1", "2026-11-11T09:00", "2026-11-11T09:30", "Sam Jones")),
            Single(Fixture.Event("Sam 1:1", "2026-11-11T15:00", "2026-11-11T15:30", "Sam Jones")),
            Single(Fixture.Event("Sam 1:1", "2026-11-11T11:00", "2026-11-11T11:30", "Sam Jones"), "occurrence"),
        ]);
        Assert.Equal(["2026-11-11-sam-jones-meeting-prep.md", "2026-11-11-sam-jones-meeting-2-prep.md", "2026-11-11-sam-jones-prep.md"],
            plan.Select(p => p.File));
    }

    [Fact]
    public void Single_topic_kind_takes_another_meeting_and_drops_the_companion()
    {
        using var f = new Fixture();
        var settings = Fixture.Settings.Replace("[kind.report]", """
            [kind.single-topic]
            describe = "meeting with {name} that isn't their regular one ({usual})"
            rules = "One page."

            [kind.report]
            """, StringComparison.Ordinal).Replace("house_rules = \"house.md\"", "house_rules = \"house.md\"\nsingle_topic_kind = \"single-topic\"", StringComparison.Ordinal);
        Settings(f, settings);
        var config = Reload(f);
        var pat = Planner.Classify(config, Single(Fixture.Event("Budget follow-on", "2026-11-12T14:00", "2026-11-12T14:30", "Pat Boss")));
        Assert.Equal(("single-topic", (string?)null, "2026-11-12-pat-boss-budget-follow-on-prep.md"), (pat.Kind, pat.Companion, pat.File));
        var regular = Planner.Classify(config, Single(Fixture.Event("Pat 1:1", "2026-11-12T10:00", "2026-11-12T10:30", "Pat Boss"), "occurrence"));
        Assert.Equal(("manager", "2026-11-12-pat-boss-preread.md"), (regular.Kind, regular.Companion));

        var engine = new Engine(config, new Calendar(), _ => { }, f.Host());
        var prompt = engine.PrepPrompt(pat, new DateTime(2026, 11, 12, 7, 0, 0)).Prompt;
        Assert.Contains("meeting with Pat Boss that isn't their regular one (1:1 with Pat Boss, Alex's manager)", prompt, StringComparison.Ordinal);
    }

    [Fact]
    public void An_unknown_single_topic_kind_is_refused()
    {
        using var f = new Fixture();
        Settings(f, Fixture.Settings.Replace("house_rules = \"house.md\"", "house_rules = \"house.md\"\nsingle_topic_kind = \"nope\"", StringComparison.Ordinal));
        Assert.Throws<SettingsException>(() => Reload(f));
    }

    // ---- frontmatter -------------------------------------------------------------------------------------------

    [Fact]
    public void A_prep_starts_with_frontmatter_naming_its_meeting_and_the_title_follows_unchanged()
    {
        using var f = new Fixture();
        f.Replies.Add("# Sam Jones 1:1, Wed 11 Nov\n*Written automatically.*\n\n## In 60 seconds\n- one");
        var e = Single(Fixture.Event("Sam / Alex 1:1", "2026-11-11T11:00", "2026-11-11T11:30", "Sam Jones"), "occurrence", "AAMkAD=evt/1");
        var written = new Engine(f.Config, new Calendar(e), f.Log.Add, f.Host()).WriteOne(new DateOnly(2026, 11, 11), "Sam Jones");
        var text = File.ReadAllText(written[0]).Replace("\r\n", "\n", StringComparison.Ordinal);
        var header = BackgroundTools.Frontmatter.Frontmatter.Read(text);
        Assert.True(header.HasHeader);
        Assert.Equal(("AAMkAD=evt/1", "2026-11-11T11:00", "11:30", "Sam / Alex 1:1", "report", "Sam Jones"),
            (header.Get("event-id"), header.Get("start"), header.Get("end"), header.Get("subject"), header.Get("kind"), header.Get("person")));
        Assert.Empty(BackgroundTools.Frontmatter.Frontmatter.Check(text));
        Assert.StartsWith("# Sam Jones 1:1, Wed 11 Nov\n*Written automatically.*\n", Fixture.Body(text), StringComparison.Ordinal);
        Assert.False(PrepFile.IsDraft(text));
    }

    [Fact]
    public void A_series_prep_names_its_series()
    {
        var plan = new PlanRow("2026-11-10T11:00", "12:00", "Leads weekly") { Kind = "leads", Series = "Leads weekly", With = null };
        var head = Engine.PrepFrontmatter(plan, new DateTime(2026, 11, 9, 15, 0, 0));
        Assert.Equal("---\nstart: 2026-11-10T11:00\nend: 12:00\nsubject: Leads weekly\nkind: leads\nseries: Leads weekly\nwritten: 2026-11-09T15:00\n---\n", head);
    }
}
