using System.Text.Json.Nodes;
using PyCompat;
using RepoCommit;

namespace MeetingPreps;

/// <summary>After each file written (a prep, an update, a refresh): [git] commits it, and [review] puts it in a review
/// queue. Each is optional; with neither, nothing happens here. Only files inside the repository ([git] repo, or the
/// workspace without [git]) count, so preps written somewhere else (a trial folder) are neither committed nor queued.
/// Nothing here stops a run: a failure is logged.</summary>
/// <summary>What a write was, for its commit subject and the review queue: a document (a document kind or a leave
/// document, a draft to act on) or a prep (only to be read), and the pre-read written with a prep, if one was.</summary>
public sealed record Written(bool Document, string? Preread = null)
{
    public static readonly Written Prep = new(false);
    public static readonly Written Doc = new(true);

    /// <summary>Whether the write leaves something to act on: a document, or a pre-read to check and send.</summary>
    public bool Draft => Document || Preread is not null;
}

public static class Publish
{
    /// <summary>The field a pre-read's review item carries: it's cleared once its meeting has started.</summary>
    public const string Clears = "clears";

    /// <summary>The commit's subject for each kind of write. A prep's says [DRAFT] only when it's a document or comes
    /// with a pre-read (since 1.13.0: a prep alone is only to be read).</summary>
    public static string Subject(string type, string meeting, string start, string? from, bool draft = true) => type switch
    {
        "prep" => $"Prep for {meeting}, {When(start)}{(draft ? " [DRAFT]" : "")}",
        "update" => $"Update the {meeting} prep from {from ?? ""}",
        "refresh" => $"Update the {meeting} prep from email and Teams",
        _ => throw new ArgumentException($"Not a kind of write: {type}", nameof(type)),
    };

    /// <summary>The meeting's start as "Wed 18 Nov 08:45" (the time as written, whatever its offset).</summary>
    public static string When(string start) => PyTime.Strftime(PyTime.FromIsoFormat(start, TimeZoneInfo.Utc).DateTime, "%a %d %b %H:%M");

    /// <summary>The review item's title: "Weekly 1-2-1 - Sam, 2026-11-11 10:00".</summary>
    public static string Title(string meeting, string start) => $"{meeting}, {PyStr.Head(start, 16).Replace('T', ' ')}";

    /// <summary>The files that count, relative to the repository (or the workspace) with forward slashes: those that
    /// exist and are inside it.</summary>
    public static List<string> Inside(Config config, IEnumerable<string> written)
    {
        var root = config.Git?.Repo ?? config.Workspace;
        return written.Where(File.Exists).Select(path => Config.RelativeTo(PyPath.Resolve(path), root))
            .OfType<string>().Where(path => path != ".").ToList();
    }

    /// <summary>originals: a copy of each file written inside the workspace, as written, at the same relative path under
    /// the originals folder, replacing the copy from the last write. So with no git, what the person changed in a draft is
    /// the file against its original. Nothing here stops a run: a failure is logged.</summary>
    public static void Keep(Config config, IEnumerable<string> written, Action<string> log)
    {
        if (config.Originals is not { } originals)
            return;
        foreach (var path in written.Where(File.Exists))
        {
            if (Config.RelativeTo(PyPath.Resolve(path), config.Workspace) is not { } relative || relative == ".")
                continue;
            try
            {
                var copy = Path.Combine(originals, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
                File.Copy(path, copy, overwrite: true);
                log($"  originals: kept {relative} as written");
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                log($"  originals: couldn't keep {relative}: {error.Message}");
            }
        }
    }

    /// <summary>originals, then [git] and [review], for one write: type is prep, update or refresh; written the files, in
    /// full; what, whether it's a document and which file is the pre-read. git not set up here (not installed, not a
    /// repository) is the library's one log line a process, and nothing else. With [review] queue = "documents" (the
    /// default), only a document's writes are queued, and a prep's pre-read, alone, as an item that clears at the
    /// meeting's start; with "all", every write is, as before 1.13.0.</summary>
    public static void After(Config config, string type, string meeting, string start, IReadOnlyList<string> written, string? from,
        Written what, Action<string> log, Func<DateTime> clock, string? itemType = null)
    {
        Keep(config, written, log);
        if (config.Git is null && config.Review is null)
            return;
        var files = Inside(config, written);
        if (files.Count == 0)
            return;   // written outside the repository: a trial, nothing to commit or queue
        if (config.Git is { Commit: true } git)
        {
            try
            {
                var settings = Config.RelativeTo(config.Path, git.Repo) ?? Path.GetFileName(config.Path);
                var message = Committer.Message(Subject(type, meeting, start, from, what.Draft),
                    $"Written automatically by meeting-preps ({settings}).", git.Trailers);
                git.Open(line => log("  " + line)).Commit(message, files.Select(f => Path.Combine(git.Repo, f)), push: git.Push);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                log($"  git: commit failed: {error.Message}");
            }
        }
        if (config.Review is { } review)
        {
            JsonObject? fields = null;
            var queued = type;
            if (config.ReviewMode == ReviewQueueMode.All || what.Document)
            {
                fields = new JsonObject
                {
                    ["meeting"] = meeting, ["start"] = start,
                    ["files"] = new JsonArray(files.Select(f => (JsonNode?)JsonValue.Create(f)).ToArray()),
                    ["title"] = Title(meeting, start),
                };
                if (!string.IsNullOrEmpty(from))
                    fields["from"] = from;
            }
            else if (type == "prep" && what.Preread is { } preread && Inside(config, [preread]) is [var file])
            {
                // the pre-read alone: the prep is only to be read, the pre-read to check and send before the meeting
                fields = new JsonObject
                {
                    ["meeting"] = meeting, ["start"] = start,
                    ["files"] = new JsonArray(JsonValue.Create(file)),
                    ["title"] = $"Pre-read for {Title(meeting, start)}",
                    [Clears] = "start",
                };
                queued = "pre-read";
            }
            if (fields is not null)
            {
                try
                {
                    review.Open(clock).Add(review.Source, type == "prep" && itemType is { Length: > 0 } ? itemType : type, config.Terms.Redact(fields));
                    log($"  review: queued the {queued} under {review.Source}");
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    log($"  review queue failed: {error.Message}");
                }
            }
        }
    }

    /// <summary>[git] alone, for a file that's a record rather than something to act on (a scorecard, 1.18.0): committed
    /// with its own subject, never queued or given to after_write. Nothing here stops a run: a failure is logged.</summary>
    public static void Commit(Config config, string subject, IReadOnlyList<string> written, Action<string> log)
    {
        if (config.Git is not { Commit: true } git)
            return;
        var files = Inside(config, written);
        if (files.Count == 0)
            return;
        try
        {
            var settings = Config.RelativeTo(config.Path, git.Repo) ?? Path.GetFileName(config.Path);
            var message = Committer.Message(subject, $"Written automatically by meeting-preps ({settings}).", git.Trailers);
            git.Open(line => log("  " + line)).Commit(message, files.Select(f => Path.Combine(git.Repo, f)), push: git.Push);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            log($"  git: commit failed: {error.Message}");
        }
    }

    /// <summary>Clears this tool's review items marked to clear at their meeting's start (a pre-read's) once it has
    /// started: start (local wall-clock yyyy-MM-ddTHH:mm) at or before now. Each run does it; nothing here stops a
    /// run (a failure is logged). Returns how many were cleared (or would be, with dryRun).</summary>
    public static int ClearStarted(Config config, DateTime now, Action<string> log, Func<DateTime> clock, bool dryRun = false)
    {
        if (config.Review is not { } review)
            return 0;
        try
        {
            var queue = review.Open(clock);
            var started = queue.Items(review.Source)
                .Where(item => item[Clears] is JsonValue c && Py.Str(c) == "start" && item["start"] is JsonValue s
                               && TryStart(Py.Str(s)) is { } at && at <= now)
                .ToList();
            if (started.Count == 0)
                return 0;
            foreach (var item in started)
                log($"  review: {(dryRun ? "would clear" : "cleared")} {(item["title"] is JsonValue t ? Py.Str(t) : "an item")}: its meeting has started");
            if (!dryRun)
                queue.Done(started.Select(item => Py.Str(item["id"])));
            return started.Count;
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            log($"  review queue failed: {error.Message}");
            return 0;
        }
    }

    private static DateTime? TryStart(string start)
    {
        try
        {
            return PyTime.FromIso(start);
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
