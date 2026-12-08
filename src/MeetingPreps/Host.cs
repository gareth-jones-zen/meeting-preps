using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using ClaudeHeadless;
using PyCompat;
using WinBackground;

namespace MeetingPreps;

/// <summary>A program ran out of time (Python's subprocess.TimeoutExpired).</summary>
public sealed class ProcessTimeoutException(string message) : TimeoutException(message);

/// <summary>A program meeting-preps starts: the after_write hook, or a kind's context command.</summary>
public sealed record ProcessRequest(IReadOnlyList<string> Argv, string Cwd, string? Stdin,
    IReadOnlyDictionary<string, string> ExtraEnv, TimeSpan Timeout);

/// <summary>Starts programs. Tests and parity checks give a fake that records the request.</summary>
public interface IProcessRunner
{
    /// <summary>Runs it, with no window, and returns its exit code and output (UTF-8, bad bytes replaced, universal
    /// newlines, as Python's text mode with errors="replace"). Throws if it can't start or runs out of time.</summary>
    Completed Run(ProcessRequest request);
}

/// <summary>Everything the tool touches outside itself, so tests and parity checks can give it fakes: Claude, the
/// seat's queue, Graph, the clock, notifications, the programs it starts and where it writes output.</summary>
public sealed class PrepsHost
{
    public TextWriter Out { get; init; } = Console.Out;
    public TextWriter Err { get; init; } = Console.Error;

    /// <summary>Where log lines are echoed (the console exe: stdout; the background exe: nowhere).</summary>
    public TextWriter? LogEcho { get; init; }

    public Func<TextReader> Stdin { get; init; } = () => Console.In;
    public Func<string, string?> Env { get; init; } = Config.Environment;
    public Clock Clock { get; init; } = Clock.System;

    /// <summary>Starts a run's timer (1.15.1): what it returns gives the run's time awake and asleep so far, for the done
    /// line. Null is background-tools-lib's AwakeClock, which doesn't count sleep, or, for a host given its own
    /// <see cref="Clock"/>, that clock (a test's fixed clock keeps its "done in 0.0 s"); tests of the line give fixed times.</summary>
    public Func<Func<(TimeSpan Awake, TimeSpan Asleep)>>? RunTimer { get; init; }

    private IClaudeRunner? claude;

    /// <summary>Claude Code, headless. Created on first use, so a fake can be given instead. The library's Which takes
    /// npm's shim through to its exe, and the runner waits for a missing one (1.14.1; this tool's own ClaudeExe before).</summary>
    public IClaudeRunner Claude
    {
        get => claude ??= new ClaudeRunner(Queue, findExe: () => ClaudeRunner.Which("claude", Env));
        init => claude = value;
    }

    /// <summary>Where wakes and the logon come from, for <see cref="Settle"/>: the machine's unless
    /// <see cref="DefaultSettling"/> or the host says otherwise.</summary>
    public Settling Settling { get; init; } = DefaultSettling ?? Settling.Default;

    /// <summary>The Settling a host gets when it isn't given one: null is the machine's. The test project sets one that
    /// has never woken, so a build machine that has just logged on doesn't hold the tests' failures.</summary>
    public static Settling? DefaultSettling { get; set; }

    /// <summary>Settle's options for one piece of work: this host's wakes, and its Sleep for the waits (so a test's
    /// fake clock moves with them).</summary>
    public SettleOptions SettleFor(string what) => new()
    {
        Settling = Settling,
        What = what,
        Delay = (wait, _) =>
        {
            Sleep(wait);
            return System.Threading.Tasks.Task.CompletedTask;
        },
    };

    public JobQueue Queue { get; init; } = JobQueue.Default;

    /// <summary>Queue a job that met the usage limit; true if this limit is news (so it's notified once).</summary>
    public Func<IReadOnlyList<string>, string, DateTimeOffset, bool>? Retry { get; init; }

    public bool QueueRetry(IReadOnlyList<string> argv, string cwd, DateTimeOffset reset) =>
        Retry is not null ? Retry(argv, cwd, reset) : Queue.Retry(argv, cwd, reset);

    public Action<string, IReadOnlyList<string>> Notify { get; init; } = Toast.Notify;

    public IProcessRunner Processes { get; init; } = new ProcessRunner();

    /// <summary>The Graph for these settings; interactive null decides by whether there's a console. The log gets the Graph
    /// client's retries, slow calls and waits for an Outlook slot (1.15.0).</summary>
    public Func<Config, bool?, Action<string>, IGraph> Graph { get; init; } =
        (config, interactive, log) => new GraphReader(MeetingPreps.GraphReader.ClientFor(config, interactive, log));

    /// <summary>How many preps a run writes at once, overriding concurrent_preps; null takes <see cref="DefaultConcurrency"/>,
    /// then the settings.</summary>
    public int? Concurrency { get; init; }

    /// <summary>The Concurrency a host gets when it isn't given one: null is the settings'. The test project sets 1, so
    /// tests that check the order of Claude runs see one at a time; the tests of concurrency set their own.</summary>
    public static int? DefaultConcurrency { get; set; }

    /// <summary>meeting-preps.exe: what a job queued at the usage limit runs.</summary>
    public string Exe { get; init; } = Path.Combine(AppContext.BaseDirectory, "meeting-preps.exe");

    /// <summary>meeting-preps-background.exe: what the autostart task runs.</summary>
    public string BackgroundExe { get; init; } = Path.Combine(AppContext.BaseDirectory, "meeting-preps-background.exe");

    /// <summary>Starts a program in the background: background-tools-lib's Shell.StartDetached (windowless, none of this
    /// process's handles, a 2-second watch for an early exit). Tests give a fake.</summary>
    public Func<string, IReadOnlyList<string>, DetachedStart> StartDetached { get; init; } = (exe, args) => Shell.StartDetached(exe, args);

    /// <summary>Starts the queue runner (this tool's own windowless `run-queue`, with these settings) and returns in about
    /// 2 seconds (the runner holds a lock, so a second one just exits), saying in the log how it went.
    /// <para>1.15.2: until then the runner was started without `--config`, so it found no settings file and exited 2
    /// before any log was open: every queued update since 19 Nov 2026 waited for claude-headless's 15-minute run. And it
    /// was started with Process.Start, so it held the hook's output open, and whatever ran the hook (doc-filer) waited
    /// for the whole queue. Now it's given the settings, inherits nothing, and a runner that fails at start is logged
    /// here, with what it said.</para></summary>
    public void StartQueueRunner(Config config, Action<string> log)
    {
        DetachedStart started;
        try
        {
            started = StartDetached(BackgroundExe, ["--config", config.Path, "run-queue"]);
        }
        catch (Win32Exception error)
        {
            log($"hook: couldn't start the queue runner ({Shell.WinErrorText(error)}): the update waits for claude-headless's next run (up to 15 min)");
            return;
        }
        log(started.FailedAtStart
            ? $"hook: the queue runner {started.Describe()}; the update waits for claude-headless's next run (up to 15 min)"
            : $"hook: queue runner {started.Describe()}");
    }

    public ITask Task { get; init; } = new ScheduledTask(Autostart.TaskName, Autostart.Description, Autostart.Results);

    /// <summary>Waiting between watcher ticks; tests give one that advances a fake clock.</summary>
    public Action<TimeSpan> Sleep { get; init; } = Thread.Sleep;

    /// <summary>Lock names are taken as given; tests prefix them so they never meet a real run's.</summary>
    public string LockPrefix { get; init; } = "";
}

/// <summary>The real process runner: no window, the environment plus the extra variables.</summary>
public sealed class ProcessRunner : IProcessRunner
{
    private static readonly UTF8Encoding Utf8 = new(false);

    public Completed Run(ProcessRequest request)
    {
        var info = new ProcessStartInfo(request.Argv[0])
        {
            WorkingDirectory = request.Cwd,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
        };
        foreach (var arg in request.Argv.Skip(1))
            info.ArgumentList.Add(arg);
        foreach (var (key, value) in request.ExtraEnv)
            info.Environment[key] = value;
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Couldn't start {request.Argv[0]}");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            if (request.Stdin is not null)
                process.StandardInput.Write(request.Stdin);
            process.StandardInput.Close();
        }
        catch (IOException)
        {
            // it didn't read its input: carry on and see how it ended
        }
        if (!process.WaitForExit(request.Timeout))
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }
            throw new ProcessTimeoutException(
                $"Command '{PyMore.ListRepr(request.Argv)}' timed out after {request.Timeout.TotalSeconds:0} seconds");
        }
        process.WaitForExit();
        return new Completed(process.ExitCode, PyStr.UniversalNewlines(stdout.Result), PyStr.UniversalNewlines(stderr.Result));
    }
}
