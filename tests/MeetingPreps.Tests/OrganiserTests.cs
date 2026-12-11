using System.Text.Json.Nodes;

namespace MeetingPreps.Tests;

/// <summary>1.19.0: `organiser` on a series, for two meetings with one subject. The series claims only an event whose
/// organiser's name or address the pattern finds (case ignored); anything else is classified as any other meeting,
/// with a reason naming the series. Made-up names throughout.</summary>
public class OrganiserTests
{
    private const string Series = """

        [series."Team catch-up"]
        kind = "leads"
        file = "{date}-team-catch-up-prep.md"
        organiser = '^Sam Smith$'
        weekly = [{day = "Wed", start = "14:00", end = "14:50"}]
        """;

    private static Fixture Make(string series = Series) => new(Fixture.Settings + series, new DateTime(2026, 11, 11, 8, 0, 0));

    /// <summary>Wed 11 Nov 2026, 14:00-14:50, three others in it, organised by whoever's given (or no one).</summary>
    private static JsonObject Meeting(string? name, string? address = null, string subject = "Team catch-up",
        string start = "2026-11-11T14:00", string end = "2026-11-11T14:50")
    {
        var e = Fixture.Event(subject, start, end, "Sam Jones", "Kim Lee", "Robin Ash");
        if (name is null && address is null)
            e.Remove("organizer");
        else
            e["organizer"] = new JsonObject { ["emailAddress"] = new JsonObject { ["name"] = name ?? "", ["address"] = address ?? "" } };
        return e;
    }

    [Fact]
    public void The_setting_is_read_and_a_series_without_it_has_none()
    {
        using var f = Make();
        Assert.Equal("^Sam Smith$", f.Config.Series("Team catch-up")!.Organiser);
        Assert.Null(f.Config.Series("Leads weekly")!.Organiser);
    }

    [Fact]
    public void The_series_claims_its_organisers_meeting_and_not_anothers_with_the_same_subject()
    {
        using var f = Make();
        var sams = Planner.Classify(f.Config, Meeting("Sam Smith", "sam.smith@example.com"));
        Assert.Equal(("prep", "leads", "Team catch-up"), (sams.Decision, sams.Kind, sams.Series));
        Assert.Equal("2026-11-11-team-catch-up-prep.md", sams.File);

        var kims = Planner.Classify(f.Config, Meeting("Kim Lee", "kim.lee@example.com"));
        Assert.Equal("skip", kims.Decision);
        Assert.Null(kims.Series);
        Assert.Equal("group, 4 people (not the Team catch-up series: organised by Kim Lee)", kims.Why);
    }

    [Fact]
    public void Case_is_ignored_and_the_address_matches_too()
    {
        using var f = Make();
        Assert.Equal("prep", Planner.Classify(f.Config, Meeting("SAM SMITH")).Decision);
        // A name the pattern doesn't find, but an address it does
        using var byAddress = Make(Series.Replace("'^Sam Smith$'", @"'^sam\.smith@example\.com$'"));
        Assert.Equal("prep", Planner.Classify(byAddress.Config, Meeting("S. Smith (Ops)", "Sam.Smith@Example.com")).Decision);
        Assert.Equal("prep", Planner.Classify(byAddress.Config, Meeting(null, "sam.smith@example.com")).Decision);
        var kims = Planner.Classify(byAddress.Config, Meeting(null, "kim.lee@example.com"));
        Assert.Equal("group, 4 people (not the Team catch-up series: organised by kim.lee@example.com)", kims.Why);
    }

    [Fact]
    public void An_event_with_no_organiser_is_not_claimed()
    {
        using var f = Make();
        var row = Planner.Classify(f.Config, Meeting(null));
        Assert.Equal("skip", row.Decision);
        Assert.Equal("group, 4 people (not the Team catch-up series: no organiser)", row.Why);
        // An empty name and address is no organiser either, even for a pattern that finds anything
        using var any = Make(Series.Replace("'^Sam Smith$'", "'.*'"));
        Assert.Equal("skip", Planner.Classify(any.Config, Meeting("", "")).Decision);
        Assert.Equal("prep", Planner.Classify(any.Config, Meeting("Kim Lee")).Decision);
    }

    [Fact]
    public void Another_organisers_one_to_one_and_declined_meeting_say_why_too()
    {
        using var f = Make();
        var oneToOne = Fixture.Event("Team catch-up", "2026-11-11T14:00", "2026-11-11T14:50", "Robin Ash");
        oneToOne["organizer"] = new JsonObject { ["emailAddress"] = new JsonObject { ["name"] = "Robin Ash", ["address"] = "robin@example.com" } };
        var unsure = Planner.Classify(f.Config, oneToOne);
        Assert.Equal("unsure", unsure.Decision);
        Assert.Equal("1:1 with Robin Ash, who isn't in the settings (not the Team catch-up series: organised by Robin Ash)", unsure.Why);
        var declined = Meeting("Kim Lee");
        declined["showAs"] = "free";
        Assert.Equal("shown as free (not the Team catch-up series: organised by Kim Lee)", Planner.Classify(f.Config, declined).Why);
    }

    [Fact]
    public void Subjects_still_match_exactly_with_or_without_organiser()
    {
        using var f = Make();
        var other = Planner.Classify(f.Config, Meeting("Sam Smith", subject: "Team Catch-Up"));
        Assert.Equal(("skip", "group, 4 people"), (other.Decision, other.Why));
        using var plain = Make(Series.Replace("organiser = '^Sam Smith$'", ""));   // the line itself (CRLF or LF)
        Assert.Null(plain.Config.Series("Team catch-up")!.Organiser);
        Assert.Equal("skip", Planner.Classify(plain.Config, Meeting("Sam Smith", subject: "Team Catch-Up")).Decision);
        // Without organiser the series claims anyone's meeting with its subject, as before 1.19.0
        Assert.Equal("prep", Planner.Classify(plain.Config, Meeting("Kim Lee")).Decision);
        Assert.Equal("prep", Planner.Classify(plain.Config, Meeting(null)).Decision);
    }

    [Fact]
    public void A_declined_slot_is_put_back_when_another_organisers_meeting_has_its_subject()
    {
        using var f = Make();
        var day = new DateOnly(2026, 11, 11);   // a Wednesday
        var plan = Planner.PlanAll(f.Config, [Meeting("Kim Lee", start: "2026-11-11T09:00", end: "2026-11-11T09:30")], day, 1);
        Assert.Equal(2, plan.Count);
        var kims = plan.Single(p => p.Start == "2026-11-11T09:00");
        Assert.Equal(("skip", null), (kims.Decision, kims.Series));
        var putBack = plan.Single(p => p.Start == "2026-11-11T14:00");   // the made-up event has no organiser, and is the series'
        Assert.Equal(("prep", "Team catch-up", "not in your calendar, so probably declined"), (putBack.Decision, putBack.Series, putBack.NotAttending));

        // Its own meeting that day, held or cancelled, still means nothing is put back
        Assert.Single(Planner.PlanAll(f.Config, [Meeting("Sam Smith")], day, 1));
        var cancelled = Meeting("Sam Smith");
        cancelled["isCancelled"] = true;
        Assert.Equal("cancelled", Assert.Single(Planner.PlanAll(f.Config, [cancelled], day, 1)).Why);
    }

    [Fact]
    public void Plan_json_gives_the_reason()
    {
        using var f = Make();
        var day = new DateOnly(2026, 11, 11);
        var plan = Planner.PlanAll(f.Config, [Meeting("Sam Smith"), Meeting("Kim Lee", start: "2026-11-11T16:00", end: "2026-11-11T16:30")], day, 1);
        var meetings = PlanJson.Build(f.Config, f.Engine(), plan, day, 1, f.Clock)["meetings"]!.AsArray();
        Assert.Equal(2, meetings.Count);
        Assert.Equal("Team catch-up", (string?)meetings[0]!["series"]);
        Assert.Null(meetings[0]!["skip"]);
        Assert.Null(meetings[1]!["series"]);
        Assert.Equal("Kim Lee", (string?)meetings[1]!["organizer"]);
        Assert.Equal("group, 4 people (not the Team catch-up series: organised by Kim Lee)", (string?)meetings[1]!["skip"]);
    }

    private static string Refused(string toml)
    {
        using var f = new Fixture();
        var bad = Path.Combine(f.Dir, "bad.toml");
        File.WriteAllText(bad, "me = \"a\"\nemail = \"a@b\"\n[kind.k]\ndescribe = \"d\"\n[kind.doc]\ndescribe = \"d\"\ndocument = true\n" + toml);
        return Assert.Throws<SettingsException>(() => Config.Load(bad)).Message;
    }

    [Fact]
    public void The_settings_refuse_what_cant_work()
    {
        Assert.Contains("did you mean organiser?", Refused("[series.\"S\"]\nkind = \"k\"\nfile = \"{date}.md\"\norganizer = 'Sam'\n"));
        Assert.Contains("a leave series has no meeting", Refused("[series.\"S\"]\nkind = \"k\"\nfile = \"{date}.md\"\nleave = \"return\"\norganiser = 'Sam'\n"));
        Assert.Contains("a monthly series has no meeting", Refused("[series.\"S\"]\nkind = \"doc\"\nfile = \"{month}.md\"\nmonthly = true\norganiser = 'Sam'\n"));
        Assert.Contains("not a person", Refused("[person.\"Sam Smith\"]\nkind = \"k\"\nfile = \"{date}.md\"\norganiser = 'Sam'\n"));
        var bad = Refused("[series.\"Team catch-up\"]\nkind = \"k\"\nfile = \"{date}.md\"\norganiser = '^(Sam'\n");
        Assert.Contains("[series.\"Team catch-up\"]", bad);
        Assert.Contains("organiser isn't a valid regular expression", bad);
        Assert.Contains("should be a pattern", Refused("[series.\"S\"]\nkind = \"k\"\nfile = \"{date}.md\"\norganiser = 3\n"));
    }
}
