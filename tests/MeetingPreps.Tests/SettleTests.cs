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
    internal static void Install()
    {
        PrepsHost.DefaultSettling = new Settling(new Wakes(null), cacheFor: TimeSpan.Zero);
        // One prep at a time unless a test says otherwise (ConcurrencyTests do): most tests check the order of Claude runs.
        PrepsHost.DefaultConcurrency = 1;
    }
}

/// <summary>A wake at a fixed time (or none), and no logon.</summary>
internal sealed class Wakes(DateTime? wake) : IWakeSource
{
    public DateTime? LastWakeUtc() => wake;
    public DateTime? LogonUtc() => null;
}

public class SettleTests
{
    /// <summary>Signs in badly (or, throttled, gets Graph's 429) the first <paramref name="failures"/> times it's made,
    /// then reads an empty calendar.</summary>
    private sealed class Graphs(int failures, bool throttled = false)
    {
        public int Made { get; private set; }

        public IGraph Next() => ++Made <= failures ? throttled ? new Throttled() : new Failing() : new Empty();

        private sealed class Throttled : IGraph
        {
            private static M365Graph.GraphRequestException Error(string url) => new(System.Net.HttpStatusCode.TooManyRequests, "GET", url,
                "{\"error\":{\"code\":\"ApplicationThrottled\"}}");

            public JsonObject Get(string url) => throw Error(url);
            public IEnumerable<JsonNode?> Pages(string url, IReadOnlyDictionary<string, string>? headers = null) => throw Error(url);
        }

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
            Graph = (_, _, _) => graphs.Next(),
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
    public void Graph_throttling_the_calendar_just_after_a_wake_with_no_copy_to_plan_from_is_held()
    {
        // 1.14.3: every tool runs at once on a wake and Graph throttles the burst (3 Dec 2026). With no copy of an
        // earlier read, the calendar's 429 is inside CalendarUnavailableException, so the pass is held, not failed.
        using var f = new Fixture();
        Assert.False(File.Exists(f.Config.CalendarCache));
        var now = new DateTimeOffset(2026, 11, 11, 9, 0, 0, TimeSpan.Zero);
        var graphs = new Graphs(failures: 2, throttled: true);
        var (host, notified) = WokenHost(graphs, () => now, wait => now = now.Add(wait));
        var ticks = 0;
        Assert.Equal(0, Watch.Run(f.Config, host, () => ticks++ < 1));
        Assert.Empty(notified);
        Assert.Equal(3, graphs.Made);
        var log = File.ReadAllText(f.Config.LogFile);
        Assert.Contains("settle: held, not notified: pass failed 30 s after waking (throttled: CalendarUnavailableException: "
                        + "calendar unavailable (HTTP 429 Too Many Requests), and there's no copy of an earlier read)", log);
        Assert.Contains("settle: pass worked on try 3", log);
        Assert.DoesNotContain("run failed", log);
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
    // npm's shim for Claude Code, as installed on 2 Dec 2026, word for word. The shim's reading moved to
    // background-tools-lib (NpmShim, ClaudeRunner.Which) in 1.14.1, with its tests; this checks the runner this tool
    // makes still waits for the exe behind it and runs that, not the shim.
    private const string Shim = "@ECHO off\r\nGOTO start\r\n:find_dp0\r\nSET dp0=%~dp0\r\nEXIT /b\r\n:start\r\nSETLOCAL\r\nCALL :find_dp0\r\n"
                                + "\"%dp0%\\node_modules\\@anthropic-ai\\claude-code\\bin\\claude.exe\"   %*\r\n";

    [Fact]
    public void The_runner_waits_for_the_exe_and_then_runs_it_not_the_shim()
    {
        var folder = Directory.CreateTempSubdirectory("mp-claude-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "claude.cmd"), Shim);
            var exe = Path.Combine(folder, "node_modules", "@anthropic-ai", "claude-code", "bin", "claude.exe");
            string? Env(string name) => name switch { "PATH" => folder, "PATHEXT" => ".EXE;.CMD", _ => null };
            Assert.Null(ClaudeHeadless.ClaudeRunner.Which("claude", Env));
            var waits = 0;
            var runner = new ClaudeHeadless.ClaudeRunner(findExe: () => ClaudeHeadless.ClaudeRunner.Which("claude", Env), sleep: _ =>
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
