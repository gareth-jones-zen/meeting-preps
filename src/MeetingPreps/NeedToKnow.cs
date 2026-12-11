using System.Text.Json.Nodes;
using BackgroundTools.Outbound;

namespace MeetingPreps;

/// <summary>The owner's need-to-know terms (1.20.0), from the outbound guard's tiers beside the settings file
/// (background-tools-lib's Outbound): <c>outbound-guard-kit.toml</c>, any <c>outbound-guard-&lt;org&gt;.toml</c>, then
/// <c>outbound-guard.toml</c>, the owner's terms with their aliases and how transcripts mis-hear them.
///
/// - **Every drafting prompt gets the guard's block** after its rules (PromptBlock): each term, its heard forms and its
///   alias (never its patterns), and the line saying the house rules decide where a prep may name them. With no terms
///   there's no block, and the prompts are exactly as before.
/// - **Nothing the tool prints, logs, raises or notifies carries a term** (Redact): each becomes <c>[alias]</c>.
///   <c>prompt</c> prints the block as <c>[need-to-know terms: code name A, ...]</c>.
/// - **A group's prep naming a term is raised** as the <c>never-terms</c> check, by alias and line (FindTerms).
/// - Tiers that are there but don't read stop the writing (a prep, an update, a refresh fails, logged and notified),
///   saying which file, never what's in it.</summary>
public sealed class NeedToKnow
{
    private readonly OutboundGuard? guard;

    private NeedToKnow(OutboundGuard? guard, string? problem)
    {
        this.guard = guard;
        Problem = problem;
    }

    /// <summary>None at all: no tiers, or not read yet.</summary>
    public static NeedToKnow None { get; } = new(null, null);

    /// <summary>Why the tiers didn't read (names the file only), or null.</summary>
    public string? Problem { get; }

    /// <summary>The tiers in a config folder: none when there are no tier files at all.</summary>
    public static NeedToKnow Load(string configFolder)
    {
        var tiers = GuardTiers.Find(configFolder);
        if (!tiers.Any(t => File.Exists(t.Path)))
            return None;
        try
        {
            return new NeedToKnow(OutboundGuard.Load(tiers), null);
        }
        catch (OutboundGuardException error)
        {
            return new NeedToKnow(null, error.Message);
        }
    }

    /// <summary>The block for a prep's prompt (empty with no terms). Throws when the tiers don't read: nothing is
    /// written without the terms the owner has.</summary>
    public string PromptBlock()
    {
        if (Problem is { } problem)
            throw new SettingsException($"{problem} (so a prep can't be given the need-to-know terms)");
        return guard?.PromptBlock(PromptUse.Prep) ?? "";
    }

    /// <summary>What a console shows in the block's place: "[need-to-know terms: code name A]\n", or "".</summary>
    public string RedactedBlock() => guard?.PromptBlockRedacted() ?? "";

    /// <summary>Each term, heard form or pattern match becomes [alias]; unchanged with no terms, or tiers that don't
    /// read (writing stops then, so what's printed is the tool's own words).</summary>
    public string Redact(string? text) => guard is not null ? guard.Redact(text) : text ?? "";

    /// <summary>The terms in some text, by alias and line, never the words.</summary>
    public IReadOnlyList<TermHit> FindTerms(string? text) => guard?.FindTerms(text) ?? [];

    /// <summary>The fields of a review item that name files: kept as they are, as mark-read and the briefing find a
    /// prep by its path (a file name is the owner's own record).</summary>
    private static readonly HashSet<string> PathFields = new(StringComparer.Ordinal) { "files", "preps", "prep", "from" };

    /// <summary>A review item's fields with every string redacted (a title, a meeting, a detail), but its paths.</summary>
    public JsonObject Redact(JsonObject fields) =>
        guard is null ? fields : new JsonObject(fields.Select(p => KeyValuePair.Create(p.Key, PathFields.Contains(p.Key) ? p.Value?.DeepClone() : RedactNode(p.Value))));

    private JsonNode? RedactNode(JsonNode? node) => node switch
    {
        JsonObject o => new JsonObject(o.Select(p => KeyValuePair.Create(p.Key, RedactNode(p.Value)))),
        JsonArray a => new JsonArray(a.Select(RedactNode).ToArray()),
        JsonValue v when v.TryGetValue<string>(out var text) => JsonValue.Create(Redact(text)),
        _ => node?.DeepClone(),
    };

    /// <summary>A log whose lines are redacted first.</summary>
    public Action<string> Log(Action<string> log) => line => log(Redact(line));

    /// <summary>"\n" + the block, to follow a prompt's rules; "" with no terms.</summary>
    internal string After()
    {
        var block = PromptBlock();
        return block.Length > 0 ? "\n" + block : "";
    }
}
