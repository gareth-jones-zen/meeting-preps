using System.Text.RegularExpressions;
using ClaudeHeadless;

namespace MeetingPreps;

/// <summary>
/// Which claude to run: the program behind npm's <c>claude.cmd</c> shim, not the shim.
/// <para>npm's shim is a batch file whose last line runs <c>"%dp0%\node_modules\@anthropic-ai\claude-code\bin\claude.exe"</c>.
/// When Claude Code updates itself (another session's auto-updater reinstalls the npm package), the shim can be there
/// while the exe under it isn't, and cmd.exe answers "'"...\npm\\node_modules\...\claude.exe"' is not recognized"
/// (the doubled backslash is the shim's own, %dp0% ending in one, and harmless). That failed a prep update on
/// 2 Dec 2026, 15:39. So the shim is read and the exe it names is run directly: while it's missing, there's no claude
/// yet, and the library's ClaudeRunner waits for it (up to two minutes) as it does for a missing shim. Running the exe
/// itself also keeps cmd.exe's own parsing away from the arguments. A shim of any other shape (an older Claude Code
/// run through node) is run as before.</para>
/// </summary>
public static partial class ClaudeExe
{
    [GeneratedRegex(@"""%dp0%\\*(?<path>[^""%]+\.exe)""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ShimTarget();

    /// <summary>claude on the PATH (or npm's shim), with npm's shim taken through to its exe; null while there's
    /// none (ClaudeRunner waits and looks again).</summary>
    public static string? Find(Func<string, string?> env) =>
        ClaudeRunner.Which("claude", env) is { } found ? Behind(found, ReadShim, File.Exists) : null;

    /// <summary>The exe a .cmd shim runs, if it's there; null if the shim names one that isn't (an update in
    /// progress); the path itself for anything that isn't an npm shim naming an exe.</summary>
    public static string? Behind(string path, Func<string, string?> read, Func<string, bool> exists)
    {
        if (!path.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase))
            return path;
        var text = read(path);
        if (text is null)
            return null;   // there a moment ago and unreadable now: being replaced
        if (ShimTarget().Match(text) is not { Success: true } match)
            return path;
        var folder = Path.GetDirectoryName(path) ?? "";
        var target = Path.GetFullPath(Path.Combine(folder, match.Groups["path"].Value.Replace('/', '\\')));
        return exists(target) ? target : null;
    }

    private static string? ReadShim(string path)
    {
        try
        {
            return File.ReadAllText(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
