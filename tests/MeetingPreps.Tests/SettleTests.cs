using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using WinBackground;
using MeetingPreps.Parity;

namespace MeetingPreps.Tests;

/// <summary>Every host a test makes, unless it says otherwise, has never woken: a build machine that logged on a
/// minute ago mustn't hold the tests' failures and retry them.</summary>
internal static class NeverWoken
{
    [ModuleInitializer]
    internal static void Install() => PrepsHost.DefaultSettling = new Settling(new Wakes(null), cacheFor: TimeSpan.Zero);
}

/// <summary>A wake at a fixed time (or none), and no logon.</summary>
internal sealed class Wakes(DateTime? wake) : IWakeSource
{
    public DateTime? LastWakeUtc() => wake;
    public DateTime? LogonUtc() => null;
}

public class SettleTests
{
    /// <summary>Signs in badly the first <paramref name="failures"/> times it's made, then reads an empty calendar.</summary>
    private sealed class Graphs(int failures)
    {
        public int Made { get; private set; }

        public IGraph Next() => ++Made <= failures ? new Failing() : new Empty();

        private sealed class Failing : IGraph
        {
            public JsonObject Get(string url) => throw new M365Graph.SignInNeededException("sign in");
            public IEnumerable<JsonNode?> Pages(string url, IReadOnlyDictionary<string, string>? headers = null) =>
                throw new M365Graph.SignInNeededException("sign in");
        }

        private sealed class Empty : IGraph
        {
            public JsonObject Get(string url) => [];
            public IEnumerable<JsonNode?> Pages(string url, IReadOnlyDictionary<string, string>? headers = null) => [];
        }
    }

    private static (PrepsHost Host, List<(string Title, IReadOnlyList<string> Lines)> Notified) WokenHost(Graphs graphs, Func<DateTimeOffset> now,
        Action<TimeSpan> sleep)
    {
        var notified = new List<(string, IReadOnlyList<string>)>();
        var host = new PrepsHost
        {
            Clock = new Clock { UtcNow = now, Local = ScenarioRunner.London },
            LockPrefix = "mp-test-" + Guid.NewGuid().ToString("N"),
            Notify = (title, lines) => notified.Add((title, lines)),
            Graph = (_, _) => graphs.Next(),
            Sleep = sleep,
            // woke 30 seconds before the watcher's first pass
            Settling = new Settling(new Wakes(now().UtcDateTime.AddSeconds(-30)), () => now().UtcDateTime, TimeSpan.Zero),
        };
        return (host, notified);
    }

    [Fact]
    public void A_sign_in_failing_just_after_a_wake_is_held_and_the_pass_retried_in_the_loop()
    {
        using var f = new Fixture();
        var now = new DateTimeOffset(2026, 11, 11, 9, 0, 0, TimeSpan.Zero);
        var graphs = new Graphs(failures: 2);
        var (host, notified) = WokenHost(graphs, () => now, wait => now = now.Add(wait));
        var ticks = 0;
        Assert.Equal(0, Watch.Run(f.Config, host, () => ticks++ < 1));
        Assert.Empty(notified);
        Assert.Equal(3, graphs.Made);
        var log = File.ReadAllText(f.Config.LogFile);
        Assert.Contains("settle: held, not notified: pass failed 30 s after waking (sign-in: SignInNeededException: sign in)", log);
        Assert.Contains("settle: pass worked on try 3", log);
        Assert.DoesNotContain("sign-in needed", log);
    }

    [Fact]
    public void A_failure_still_there_after_the_window_notifies_once_with_when_it_started()
    {
        using var f = new Fixture();
        var now = new DateTimeOffset(2026, 11, 11, 9, 0, 0, TimeSpan.Zero);
        var graphs = new Graphs(failures: int.MaxValue);
        var (host, notified) = WokenHost(graphs, () => now, wait => now = now.Add(wait));
        var ticks = 0;
        Assert.Equal(0, Watch.Run(f.Config, host, () => ticks++ < 1));
        var (title, lines) = Assert.Single(notified);
        Assert.Equal("meeting-preps needs a sign-in", title);
        Assert.Contains("just after waking)", lines[0]);
        Assert.StartsWith("sign in (also failing since ", lines[0]);
        Assert.True(graphs.Made > 2);
        // the last try is the first after the window: five minutes from the wake
        Assert.True(now >= new DateTimeOffset(2026, 11, 11, 9, 4, 30, TimeSpan.Zero));
        Assert.Contains("settle: pass still failing after the first 5 minutes after waking; notifying as usual", File.ReadAllText(f.Config.LogFile));
    }

    [Fact]
    public void Outside_the_window_a_failure_is_handled_at_once_as_before()
    {
        using var f = new Fixture();
        var now = new DateTimeOffset(2026, 11, 11, 9, 0, 0, TimeSpan.Zero);
        var graphs = new Graphs(failures: int.MaxValue);
        var (host, notified) = WokenHost(graphs, () => now, wait => now = now.Add(wait));
        now = now.AddMinutes(10);   // the wake was ten minutes ago
        var ticks = 0;
        Assert.Equal(0, Watch.Run(f.Config, host, () => ticks++ < 1));
        Assert.Equal(1, graphs.Made);
        Assert.Equal("sign in", Assert.Single(notified).Lines[0]);
    }

    [Theory]
    [InlineData("", 5)]
    [InlineData("settle_minutes = 0\n", 0)]
    [InlineData("settle_minutes = 12\n", 12)]
    public void Settle_minutes_is_a_top_level_setting(string line, int minutes)
    {
        using var f = new Fixture(line + Fixture.Settings);
        Assert.Equal(minutes, f.Config.SettleMinutes);
    }

    [Theory]
    [InlineData("settle_minutes = 61\n")]
    [InlineData("settle_minutes = \"five\"\n")]
    public void Settle_minutes_out_of_range_is_a_settings_error(string line)
    {
        using var f = new Fixture();
        File.WriteAllText(f.Config.Path, line + Fixture.Settings);
        var error = Assert.Throws<SettingsException>(() => Config.Load(f.Config.Path));
        Assert.Contains("settle_minutes should be a whole number of minutes from 0 to 60", error.Message);
    }

    [Fact]
    public void Settle_minutes_comes_from_the_base_file()
    {
        Assert.Contains("settle_minutes", Config.KnownKeys);
    }

    [Fact]
    public void The_run_failed_line_keeps_the_pythons_name_and_says_where_an_unnamed_access_denied_came_from()
    {
        Exception caught;
        try
        {
            Throw();
            return;
        }
        catch (UnauthorizedAccessException error)
        {
            caught = error;
        }
        var line = Watch.FailureLine(caught);
        Assert.StartsWith("PermissionError: Access to the path is denied. (in MeetingPreps.Tests.SettleTests.Throw", line);
        Assert.Equal("OSError: disk", Watch.FailureLine(new IOException("disk")));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Throw() => throw new UnauthorizedAccessException("Access to the path is denied.");
}

public class ClaudeExeTests
{
    // npm's shim for Claude Code, as installed on 2 Dec 2026, word for word.
    private const string Shim = "@ECHO off\r\nGOTO start\r\n:find_dp0\r\nSET dp0=%~dp0\r\nEXIT /b\r\n:start\r\nSETLOCAL\r\nCALL :find_dp0\r\n"
                                + "\"%dp0%\\node_modules\\@anthropic-ai\\claude-code\\bin\\claude.exe\"   %*\r\n";

    private const string ShimPath = @"C:\Users\x\AppData\Roaming\npm\claude.cmd";
    private const string Exe = @"C:\Users\x\AppData\Roaming\npm\node_modules\@anthropic-ai\claude-code\bin\claude.exe";

    [Fact]
    public void Npms_shim_is_taken_through_to_the_exe_it_runs() =>
        Assert.Equal(Exe, ClaudeExe.Behind(ShimPath, _ => Shim, path => path == Exe));

    [Fact]
    public void While_an_update_has_removed_the_exe_there_is_no_claude_yet_so_the_runner_waits()
    {
        // 2 Dec 2026, 15:39: the shim was there and its exe wasn't, and cmd.exe said
        // '"...\npm\\node_modules\@anthropic-ai\claude-code\bin\claude.exe"' is not recognized. Now the shim isn't run.
        Assert.Null(ClaudeExe.Behind(ShimPath, _ => Shim, _ => false));
        Assert.Null(ClaudeExe.Behind(ShimPath, _ => null, _ => true));   // the shim itself being replaced
    }

    [Fact]
    public void An_exe_on_the_path_or_a_shim_of_another_shape_is_run_as_found()
    {
        Assert.Equal(@"C:\tools\claude.exe", ClaudeExe.Behind(@"C:\tools\claude.exe", _ => throw new InvalidOperationException(), _ => false));
        const string Node = "@ECHO off\r\n\"%_prog%\"  \"%dp0%\\node_modules\\@anthropic-ai\\claude-code\\cli.js\" %*\r\n";
        Assert.Equal(ShimPath, ClaudeExe.Behind(ShimPath, _ => Node, _ => false));
    }

    [Fact]
    public void The_runner_waits_for_the_exe_and_then_runs_it_not_the_shim()
    {
        var folder = Directory.CreateTempSubdirectory("mp-claude-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "claude.cmd"), Shim);
            var exe = Path.Combine(folder, "node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe");
            string? Env(string name) => name switch { "PATH" => folder, "PATHEXT" => ".EXE;.CMD", _ => null };
            Assert.Null(ClaudeExe.Find(Env));
            var waits = 0;
            var runner = new ClaudeHeadless.ClaudeRunner(findExe: () => ClaudeExe.Find(Env), sleep: _ =>
            {
                if (++waits == 2)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(exe)!);
                    File.WriteAllText(exe, "");
                }
            });
            Assert.Equal(exe, runner.Exe());
            Assert.Equal(2, waits);
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }
    }
}
