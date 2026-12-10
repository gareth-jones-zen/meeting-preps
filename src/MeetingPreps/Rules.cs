using BackgroundTools.Tiers;
using PyCompat;

namespace MeetingPreps;

/// <summary>One rules file named in the settings (house_rules, rules_file, companion_rules_file, update_rules_file),
/// found in its tiers with background-tools-lib's Tiers (1.17.0): <c>X.kit.md</c> (a kit's base), any
/// <c>X.&lt;org&gt;.md</c> (an organisation's layer), then <c>X.md</c> (the owner's), each tier's text stripped. Rules
/// given inline (rules = "...") are one owner's tier with no path.</summary>
public sealed record RuleFile(string Path, IReadOnlyList<Tier> Tiers)
{
    public static RuleFile Inline(string text) => new("", [new Tier(BackgroundTools.Tiers.Tiers.Owner, "", text)]);

    /// <summary>The file's tiers, read and stripped, line endings as "\n" (as the settings' own reader gave them before
    /// tiers); null when neither it nor any tier of it exists.</summary>
    public static RuleFile? Find(string path) =>
        BackgroundTools.Tiers.Tiers.TryRead(path) is { } tiers
            ? new RuleFile(path, tiers.Select(t => t with
            {
                Text = PyStr.Strip(t.Text.TrimStart('﻿').Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n')),
            }).ToList())
            : null;
}

/// <summary>How rules in tiers are put together for a prompt.</summary>
public static class RuleText
{
    /// <summary>The line after the rules (1.17.0): a file the rules name (prep-inputs.md, say) can have tiers too.</summary>
    public const string TiersLine =
        "Files these rules name have tiers too (prep-inputs.md, say): read X.kit.md, then any X.<org>.md, then X.md beside\n" +
        "it, the later winning where they differ; one that isn't there is skipped.";

    /// <summary>A tier's place in the order: the kit's, then each layer's (by its word), then the owner's.</summary>
    private static (int Level, string Word) Rank(Tier t) => t.IsKit ? (0, "") : t.IsOwner ? (2, "") : (1, t.Who);

    /// <summary>Whether any file has a tier besides the owner's own (a kit's base or a layer's).</summary>
    public static bool Tiered(IEnumerable<RuleFile> files) => files.Any(f => f.Tiers.Any(t => !t.IsOwner));

    /// <summary>The files' tiers in reading order: by tier (the kit's, each layer's, the owner's), and within a tier in
    /// the order the files are given.</summary>
    public static IEnumerable<(Tier Tier, RuleFile File, int Index)> Ordered(IReadOnlyList<RuleFile> files) =>
        files.SelectMany((f, i) => f.Tiers.Select(t => (Tier: t, File: f, Index: i)))
            .OrderBy(x => Rank(x.Tier).Level).ThenBy(x => Rank(x.Tier).Word, StringComparer.Ordinal).ThenBy(x => x.Index);

    /// <summary>The rules as one text, for a document's rules, a pre-read's, and the update rules. No tiers but the owner's:
    /// each file's text, joined by a blank line (one file reads exactly as before tiers). With tiers: each tier under
    /// Tiers' own headings (the kit's base, the organisation's, the owner's, which win), its files in order.</summary>
    public static string Compose(IReadOnlyList<RuleFile> files)
    {
        if (!Tiered(files) || files.Sum(f => f.Tiers.Count) == 1)   // one tier alone reads as it is, as Tiers.Compose
            return string.Join("\n\n", files.SelectMany(f => f.Tiers).Select(t => t.Text).Where(t => t.Length > 0));
        var parts = new List<string>();
        foreach (var group in Ordered(files).GroupBy(x => Rank(x.Tier)))
        {
            var first = group.First().Tier;
            var heading = first.IsKit ? BackgroundTools.Tiers.Tiers.KitHeading
                : first.IsOwner ? BackgroundTools.Tiers.Tiers.OwnerHeading
                : $"{BackgroundTools.Tiers.Tiers.LayerHeading} ({first.Who})";
            var texts = group.Select(x => x.Tier.Text).Where(t => t.Length > 0).ToList();
            parts.Add(heading + "\n\n" + string.Join("\n\n", texts));
        }
        return string.Join("\n\n", parts);
    }

    /// <summary>A prep's rules (1.17.0): the house rules and the kind's, each in its tiers, as one block in precedence
    /// order, lowest first: the kit's (house, then kind), each layer's (house, then kind), then the owner's (house, then
    /// kind). Each section is headed by whose it is and which; fill fills a kind file's text ({name}, {slug}...). Empty
    /// when there are no rules at all.</summary>
    public static string PrepBlock(IReadOnlyList<RuleFile> house, IReadOnlyList<RuleFile> kind, string owner, Func<string, string> fill)
    {
        var all = house.Select(f => (File: f, House: true)).Concat(kind.Select(f => (File: f, House: false))).ToList();
        var sections = all.SelectMany((x, i) => x.File.Tiers.Select(t => (Tier: t, x.File, x.House, Index: i)))
            .Where(x => x.Tier.Text.Length > 0)
            .OrderBy(x => Rank(x.Tier).Level).ThenBy(x => Rank(x.Tier).Word, StringComparer.Ordinal).ThenBy(x => x.Index)
            .Select(x =>
            {
                var whose = x.Tier.IsKit ? "The kit's base rules" : x.Tier.IsOwner ? $"{owner}'s rules" : $"The organisation's rules ({x.Tier.Who})";
                var which = x.House ? ": house rules, for every prep" : " for this kind of meeting";
                var name = x.Tier.Path.Length > 0 ? $" ({System.IO.Path.GetFileName(x.Tier.Path)})" : "";
                return $"## {whose}{which}{name}\n\n{(x.House ? x.Tier.Text : fill(x.Tier.Text))}";
            })
            .ToList();
        if (sections.Count == 0)
            return "";
        return "\n" + Precedence.Replace("{owner}", owner, StringComparison.Ordinal) + "\n\n" + string.Join("\n\n", sections) + "\n\n" + TiersLine + "\n";
    }

    /// <summary>The sentence above a prep's rules: what wins (1.17.0; until then the house rules won over the kind's).</summary>
    public const string Precedence =
        "The rules for this prep follow, lowest precedence first: the kit's base rules, then the organisation's, then\n" +
        "{owner}'s own. Within each, the house rules (for every prep) come first and the rules for this kind of meeting win\n" +
        "over them. Where two rules differ, the later one wins, and all of them win over the rest of this prompt except the\n" +
        "title line and the italic line under it. A kit or organisation rule whose bold lead-in {owner}'s rules list under\n" +
        "\"Not for me\" doesn't apply.";

    /// <summary>The house rules for an update or a refresh, introduced, or nothing. Without tiers, exactly as before
    /// 1.17.0; with them, in their tiers (lowest first), then the tiers line.</summary>
    public static string House(IReadOnlyList<RuleFile> house)
    {
        var text = Compose(house);
        if (PyStr.Strip(text).Length == 0)
            return "";
        if (!Tiered(house))
            return $"\nHouse rules, which win where they differ from the above:\n{PyStr.Strip(text)}\n";
        return "\nHouse rules, which win where they differ from the above. They come in tiers, lowest precedence first (the kit's\n"
               + "base, then the organisation's, then the owner's own), the later winning where they differ:\n"
               + PyStr.Strip(text) + "\n\n" + TiersLine + "\n";
    }
}
