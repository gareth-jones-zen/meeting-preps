using System.ComponentModel;
using System.Text.Json.Nodes;
using ClaudeHeadless;
using PyCompat;
using WinBackground;

namespace MeetingPreps.Tests;

/// <summary>hook_queue (1.5.0): the hook queues the update at the front of the claude-headless queue and starts the
/// runner, for the transcripts hook_include and hook_exclude let through; nothing runs Claude there and then.</summary>
public sealed class HookQueueTests
{
    [Fact]
    public void The_hook_queues_an_update_of_the_transcripts_it_wants_at_the_front()
    {
        using var f = new Fixture("hook_queue = true\nhook_include = [\"team/*.md\", \"meetings/*.md\"]\nhook_exclude = [\"*/performance-reviews/*\", \"*/summaries/*\"]\n"
                                  + Fixture.Settings);
        string Write(string rel)
        {
            var path = Path.Combine(f.Config.Workspace, rel.Replace('/', '\\'));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, "**Sam Jones** 0:01\nHello.\n");
            return rel;
        }
        var oneToOne = Write("team/sam-jones/one-to-ones/2026-11-11.md");
        var review = Write("team/sam-jones/performance-reviews/2026-09-review-transcript.md");
        var weekly = Write("comms/weekly-updates/2026-11-16.md");
        var queue = new JobQueue(Path.Combine(f.Dir, "queue"));
        queue.Add(["earlier", "job"], f.Dir);
        var started = 0;
        var host = new PrepsHost
        {
            Out = new StringWriter(), Err = new StringWriter(), Clock = f.Clock, Queue = queue,
            StartDetached = (_, _) => { started++; return new DetachedStart(4120, null, ""); },
            Exe = @"C:\tools\meeting-preps.exe", LockPrefix = "mp-test-",
            Claude = new Fixture.Claude(f), Graph = (_, _, _) => throw new InvalidOperationException("the queued hook reads no calendar"),
            Stdin = () => new StringReader($"{{\"written\": [\"{oneToOne}\", \"{review}\", \"{weekly}\"]}}"),
        };
        var previous = Environment.CurrentDirectory;
        Environment.CurrentDirectory = f.Config.Workspace;   // doc-filer runs its hook in the repo, with paths relative to it
        try
        {
            Assert.Equal(0, MeetingPreps.Cli.Run(["--config", f.Config.Path, "hook"], host));
        }
        finally
        {
            Environment.CurrentDirectory = previous;
        }
        var first = queue.Pending()[0];
        Assert.Equal([@"C:\tools\meeting-preps.exe", "--config", f.Config.Path, "update", Path.Combine(f.Config.Workspace, @"team\sam-jones\one-to-ones\2026-11-11.md")], first.Argv);
        Assert.Equal(2, queue.Pending().Count);
        Assert.Equal(1, started);
        Assert.Empty(f.Prompts);
    }

    [Fact]
    public void Nothing_wanted_queues_nothing_and_starts_nothing()
    {
        using var f = new Fixture("hook_queue = true\nhook_include = [\"team/*.md\"]\n" + Fixture.Settings);
        var queue = new JobQueue(Path.Combine(f.Dir, "queue"));
        var started = 0;
        var host = new PrepsHost
        {
            Out = new StringWriter(), Err = new StringWriter(), Clock = f.Clock, Queue = queue,
            StartDetached = (_, _) => { started++; return new DetachedStart(4120, null, ""); },
            Stdin = () => new StringReader("{\"written\": [\"nothing.md\"]}"),
        };
        Assert.Equal(0, MeetingPreps.Cli.Run(["--config", f.Config.Path, "hook"], host));
        Assert.Empty(queue.Pending());
        Assert.Equal(0, started);
    }

    /// <summary>1.15.2: the hook's runner, its command line, and what the log says about its start.</summary>
    private static (Fixture F, JobQueue Queue, PrepsHost Host, List<(string Exe, IReadOnlyList<string> Args)> Starts) Hooked(
        Func<string, IReadOnlyList<string>, DetachedStart> start)
    {
        var f = new Fixture("hook_queue = true\nhook_include = [\"team/*.md\"]\n" + Fixture.Settings);
        var transcript = Path.Combine(f.Config.Workspace, @"team\sam-jones\one-to-ones\2026-11-11.md");
        Directory.CreateDirectory(Path.GetDirectoryName(transcript)!);
        File.WriteAllText(transcript, "**Sam Jones** 0:01\nHello.\n");
        var queue = new JobQueue(Path.Combine(f.Dir, "queue"));
        var starts = new List<(string, IReadOnlyList<string>)>();
        var host = new PrepsHost
        {
            Out = new StringWriter(), Err = new StringWriter(), Clock = f.Clock, Queue = queue,
            Exe = @"C:\tools\meeting-preps.exe", BackgroundExe = @"C:\tools\meeting-preps-background.exe",
            StartDetached = (exe, args) => { starts.Add((exe, args)); return start(exe, args); },
            Graph = (_, _, _) => throw new InvalidOperationException("the queued hook reads no calendar"),
            Stdin = () => new StringReader(PyJson.Dump(new JsonObject { ["written"] = new JsonArray(transcript) })),
        };
        return (f, queue, host, starts);
    }

    [Fact]
    public void The_runner_is_started_with_the_settings_and_its_start_logged()
    {
        var (f, queue, host, starts) = Hooked((_, _) => new DetachedStart(4120, null, ""));
        using var owned = f;
        Assert.Equal(0, MeetingPreps.Cli.Run(["--config", f.Config.Path, "hook"], host));
        var (exe, args) = Assert.Single(starts);
        Assert.Equal(@"C:\tools\meeting-preps-background.exe", exe);
        Assert.Equal(["--config", f.Config.Path, "run-queue"], args);
        var log = File.ReadAllText(f.Config.LogFile);
        Assert.Contains("  hook: queued an update of upcoming preps against 1 transcript(s): team/sam-jones/one-to-ones/2026-11-11.md\r\n", log);
        Assert.Contains("  hook: queue runner started (pid 4120)\r\n", log);
        Assert.Single(queue.Pending());
    }

    [Fact]
    public void A_runner_that_fails_at_start_is_logged_with_what_it_said()
    {
        var (f, queue, host, _) = Hooked((_, _) =>
            new DetachedStart(4120, 2, "No settings file at C:\\Users\\x\\AppData\\Roaming\\meeting-preps\\config.toml. Run `meeting-preps config` to create one.\n"));
        using var owned = f;
        Assert.Equal(0, MeetingPreps.Cli.Run(["--config", f.Config.Path, "hook"], host));
        Assert.Contains("  hook: the queue runner exited 2 at start: No settings file at C:\\Users\\x\\AppData\\Roaming\\meeting-preps\\config.toml. "
                        + "Run `meeting-preps config` to create one.; the update waits for claude-headless's next run (up to 15 min)\r\n",
            File.ReadAllText(f.Config.LogFile));
        Assert.Single(queue.Pending());   // still queued for the next run
    }

    [Fact]
    public void A_runner_that_cannot_be_started_is_logged_and_the_hook_still_succeeds()
    {
        var (f, queue, host, _) = Hooked((_, _) => throw new Win32Exception(2));
        using var owned = f;
        Assert.Equal(0, MeetingPreps.Cli.Run(["--config", f.Config.Path, "hook"], host));
        Assert.Contains("  hook: couldn't start the queue runner ([WinError 2] The system cannot find the file specified): "
                        + "the update waits for claude-headless's next run (up to 15 min)\r\n", File.ReadAllText(f.Config.LogFile));
        Assert.Single(queue.Pending());
    }

    [Fact]
    public void The_runners_command_line_gets_past_the_settings_where_the_old_one_stopped()
    {
        // The fault of 19 Nov to 8 Dec 2026: `run-queue` with no --config loads the default settings file first, finds
        // none and exits 2. The command line the hook now gives the runner gets through to the (empty) queue.
        var (f, queue, host, starts) = Hooked((_, _) => new DetachedStart(4120, null, ""));
        using var owned = f;
        Assert.Equal(0, MeetingPreps.Cli.Run(["--config", f.Config.Path, "hook"], host));
        queue.Take();   // the update itself isn't run here: it would read the calendar
        var nowhere = TestTemp.NewFolder("no-settings");
        var runner = new PrepsHost
        {
            Out = new StringWriter(), Err = new StringWriter(), Clock = f.Clock, Queue = queue,
            Env = name => name is "APPDATA" or "LOCALAPPDATA" or "USERPROFILE" ? nowhere : null,
        };
        Assert.Equal(2, MeetingPreps.Cli.Run(["run-queue"], runner));
        Assert.StartsWith("No settings file at ", runner.Err.ToString());
        Assert.Equal(0, MeetingPreps.Cli.Run([.. starts[0].Args], runner));
        Assert.Equal("0 job(s) run; 0 still queued.", runner.Out.ToString()!.Trim());
    }

    [Fact]
    public void Hook_settings_are_checked()
    {
        using var f = new Fixture();
        File.WriteAllText(Path.Combine(f.Dir, "bad.toml"), "hook_queue = \"yes\"\n" + Fixture.Settings);
        Assert.Throws<SettingsException>(() => Config.Load(Path.Combine(f.Dir, "bad.toml")));
    }
}
