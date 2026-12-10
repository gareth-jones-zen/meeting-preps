using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using ClaudeHeadless;
using MeetingPreps.Parity;
using PyCompat;

namespace MeetingPreps.Tests;

/// <summary>1.15.0: two preps written at once with their writes one at a time, refreshes first, the leave read kept under
/// its window, `plan` writing nothing, the calendar copy written only when it changes, the 1:1 mail read without bodies,
/// the chats paged, the Graph client's notices in the log, and each run's duration.</summary>
public sealed class ConcurrencyTests : IDisposable
{
    private static readonly DateTime Now = new(2026, 11, 11, 8, 0, 0);   // a Wednesday
    private readonly string root = TestTemp.NewFolder("conc");
    private readonly List<string> log = [];

    public void Dispose() => TestTemp.Delete(root);

    private static readonly string[] People = ["Sam Jones", "Kim Lee", "Lee Park", "Max Moss"];

    private static string Slug(string name) => name.ToLowerInvariant().Replace(' ', '-');

    /// <summary>A repository for the workspace (the settings in its tools/), [git] committing, after_write, and the state
    /// outside it.</summary>
    private (Config Config, GitRepo Repo) Setup(bool git = true, string extra = "", string folder = "repo")
    {
        var at = Path.Combine(root, folder);
        var repo = git ? new GitRepo(at) : null;   // without [git], a plain folder (git is slow to set up)
        var state = Path.Combine(root, "state").Replace('\\', '/');
        var text = "me = \"Alex Smith\"\nemail = \"alex@example.com\"\norg_domain = \"example.com\"\nworkspace = \"..\"\n"
                   + "output = \"meetings/preps\"\nowner = \"Alex\"\n"
                   + $"state_file = \"{state}/state.json\"\nlog_file = \"{state}/log.txt\"\nafter_write = [\"after\"]\n" + extra + "\n"
                   + (git ? "[git]\nrepo = \"..\"\n\n" : "")
                   + "[kind.report]\ndescribe = \"weekly 1:1 with {name}\"\nrules = \"Read the notes.\"\n\n"
                   + string.Concat(People.Select(p =>
                       $"[person.\"{p}\"]\nkind = \"report\"\nslug = \"{Slug(p)}\"\nfile = \"{{date}}-{Slug(p)}-prep.md\"\n\n"));
        var path = Path.Combine(at, "tools", "meeting-preps.toml");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        return (Config.Load(path), repo!);
    }

    /// <summary>A 1:1 with each person, from 11:00, half an hour apart: due at 07:00, so all due at 08:00.</summary>
    private static List<JsonObject> Meetings(params string[] people) =>
        people.Select((p, i) =>
        {
            var start = new DateTime(2026, 11, 11, 11, 0, 0).AddMinutes(30 * i);
            return Fixture.Event($"{p.Split(' ')[0]} 1:1", PyTime.Iso(start, "minutes"), PyTime.Iso(start.AddMinutes(30), "minutes"), p);
        }).ToList();

    /// <summary>The calendar, the mail given, no chats; every URL asked for, from any thread.</summary>
    private sealed class Graph(List<JsonObject> events, params JsonObject[] mail) : IGraph
    {
        public ConcurrentQueue<(string Url, IReadOnlyDictionary<string, string>? Headers)> Asked { get; } = new();
        public Func<string, JsonObject?>? Answer { get; set; }

        public JsonObject Get(string url) => Get(url, null);

        public JsonObject Get(string url, IReadOnlyDictionary<string, string>? headers)
        {
            Asked.Enqueue((url, headers));
            if (Answer?.Invoke(url) is { } given)
                return given;
            return url.StartsWith("/me/chats", StringComparison.Ordinal) ? new JsonObject { ["value"] = new JsonArray() }
                : new JsonObject { ["displayName"] = "Inbox" };
        }

        public IEnumerable<JsonNode?> Pages(string url, IReadOnlyDictionary<string, string>? headers = null)
        {
            Asked.Enqueue((url, headers));
            return url.StartsWith("/me/calendarView", StringComparison.Ordinal) ? events.Select(e => (JsonNode?)e.DeepClone()).ToList()
                : url.StartsWith("/me/messages", StringComparison.Ordinal) ? mail.Select(m => (JsonNode?)m.DeepClone()).ToList()
                : [];
        }
    }

    /// <summary>Claude, faked: a prep's reply (a refresh's update block), how many ran at once at most, and something to
    /// do during each run.</summary>
    private sealed class Claude : IClaudeRunner
    {
        private int running;
        private int most;
        public ConcurrentQueue<string> Prompts { get; } = new();
        public Action<string>? During { get; set; }
        public int MostAtOnce => Volatile.Read(ref most);
        public int Running => Volatile.Read(ref running);

        public JsonObject Run(IReadOnlyList<string> command, string prompt, string cwd, TimeSpan timeout)
        {
            Prompts.Enqueue(prompt);
            var now = Interlocked.Increment(ref running);
            int seen;
            while ((seen = Volatile.Read(ref most)) < now && Interlocked.CompareExchange(ref most, now, seen) != seen)
            {
            }
            try
            {
                During?.Invoke(prompt);
                var reply = prompt.Contains("starts within the hour", StringComparison.Ordinal)
                    ? "> **Update 08:00, from email and Teams** *(automatic)*\n> - **Kim moved the review.**"
                    : $"# Prep {Prompts.Count}\n*Written automatically.*\n\n## Items\n- one";
                return new JsonObject { ["result"] = reply, ["num_turns"] = 1, ["session_id"] = "s" };
            }
            finally
            {
                Interlocked.Decrement(ref running);
            }
        }
    }

    /// <summary>after_write, checking that no two are ever inside at once.</summary>
    private sealed class Hooks : IProcessRunner
    {
        private int inside;
        public int Overlaps;
        public ConcurrentQueue<string> Reports { get; } = new();

        public WinBackground.Completed Run(ProcessRequest request)
        {
            if (Interlocked.Increment(ref inside) > 1)
                Interlocked.Increment(ref Overlaps);
            Thread.Sleep(30);
            Reports.Enqueue(request.Stdin ?? "");
            Interlocked.Decrement(ref inside);
            return new WinBackground.Completed(0, "", "");
        }
    }

    private readonly List<string> notes = [];
    private readonly List<IReadOnlyList<string>> retries = [];

    private PrepsHost Host(Claude claude, Hooks? hooks = null, int concurrency = 2, string? prefix = null) => new()
    {
        Clock = Clock.Fixed(Now, ScenarioRunner.London), Claude = claude, Processes = hooks ?? new Hooks(), Concurrency = concurrency,
        Retry = (argv, _, _) =>
        {
            lock (retries)
                retries.Add(argv);
            return retries.Count == 1;
        },
        Notify = (title, _) =>
        {
            lock (notes)
                notes.Add(title);
        },
        LockPrefix = prefix ?? "mp-test-" + Guid.NewGuid().ToString("N"), Out = TextWriter.Null, Err = TextWriter.Null,
    };

    private Engine Engine(Config config, IGraph graph, PrepsHost host) => new(config, graph, Log, host);

    private void Log(string line)
    {
        lock (log)
            log.Add(line);   // two engines at once each lock only their own
    }

    /// <summary>Whether a prompt is the prep for a 1:1 with this person (its first line; the diary names everyone).</summary>
    private static bool For(string prompt, string person) =>
        prompt.StartsWith($"Write Alex's prep for their weekly 1:1 with {person}:", StringComparison.Ordinal);

    private static string PrepPath(Config config, string person) => Path.Combine(config.Output, $"2026-11-11-{Slug(person)}-prep.md");

    [Fact]
    public void Two_preps_are_written_at_once_and_each_is_written_and_committed_alone()
    {
        var (config, repo) = Setup();
        var claude = new Claude { During = _ => SpinWait.SpinUntil(() => false, 0) };
        // Each run waits (up to 5 s) for a second to be running: with two at once it never waits long.
        claude.During = _ => SpinWait.SpinUntil(() => claude.Running >= 2, TimeSpan.FromSeconds(5));
        var hooks = new Hooks();
        var engine = Engine(config, new Graph(Meetings(People)), Host(claude, hooks));

        Assert.Equal(0, engine.Run());

        Assert.Equal(2, claude.MostAtOnce);
        Assert.Equal(0, hooks.Overlaps);   // after_write one at a time
        Assert.Equal(4, hooks.Reports.Count);
        Assert.All(People, p => Assert.True(File.Exists(PrepPath(config, p)), p));
        var commits = repo.Commits();
        Assert.Equal(4, commits.Count);
        foreach (var commit in commits)
        {
            // each commit is one prep, alone: its own file and nothing else
            var files = commit!["files"]!.AsArray();
            var only = Assert.Single(files);
            var message = (string)commit["message"]!;
            var person = People.Single(p => ((string)only!).EndsWith($"2026-11-11-{Slug(p)}-prep.md", StringComparison.Ordinal));
            Assert.StartsWith($"Prep for {person.Split(' ')[0]} 1:1, Wed 11 Nov", message);
        }
        Assert.Empty(repo.Status());   // nothing left staged or changed
        Assert.Contains("  writing up to 2 at once", log);
        Assert.Contains(log, l => l.StartsWith("run: done in ", StringComparison.Ordinal) && l.EndsWith("s: 4 written", StringComparison.Ordinal));

        // Never written twice: the next run finds them all there.
        var before = claude.Prompts.Count;
        Assert.Equal(0, Engine(config, new Graph(Meetings(People)), Host(claude, hooks)).Run());
        Assert.Equal(before, claude.Prompts.Count);
        Assert.Equal(4, repo.Commits().Count);
    }

    [Fact]
    public async Task Two_runs_at_once_never_write_a_prep_twice()
    {
        var (config, _) = Setup(git: false);
        var claude = new Claude { During = _ => Thread.Sleep(100) };
        var prefix = "mp-test-" + Guid.NewGuid().ToString("N");   // the same locks, as two processes on one settings file share
        var runs = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
            Engine(config, new Graph(Meetings(People)), Host(claude, prefix: prefix)).Run())).ToArray();
        var codes = await Task.WhenAll(runs);
        Assert.All(codes, c => Assert.Equal(0, c));
        Assert.Equal(4, claude.Prompts.Count(p => p.StartsWith("Write Alex's prep", StringComparison.Ordinal)));
        Assert.All(People, p => Assert.True(File.Exists(PrepPath(config, p))));
    }

    /// <summary>Kim's 1:1 at 08:30 has its prep, and an email since: its refresh is due. The others' preps are due.</summary>
    private (Config, Graph) RefreshDay()
    {
        var (config, _) = Setup(git: false);
        var kim = Fixture.Event("Kim 1:1", "2026-11-11T08:30", "2026-11-11T09:00", "Kim Lee");
        var events = Meetings("Sam Jones", "Lee Park", "Max Moss").Prepend(kim).ToList();
        Directory.CreateDirectory(config.Output);
        File.WriteAllText(PrepPath(config, "Kim Lee"), "# Kim\n*Written automatically.*\n\n## Items\n- one\n");
        var mail = new JsonObject
        {
            ["id"] = "m1", ["subject"] = "The review", ["bodyPreview"] = "Moved to Friday", ["receivedDateTime"] = "2099-01-01T00:00:00Z",
            ["parentFolderId"] = "i",
            ["from"] = new JsonObject { ["emailAddress"] = new JsonObject { ["name"] = "Kim Lee", ["address"] = "kim@example.com" } },
            ["toRecipients"] = new JsonArray(new JsonObject { ["emailAddress"] = new JsonObject { ["name"] = "Alex Smith", ["address"] = "alex@example.com" } }),
        };
        return (config, new Graph(events, mail));
    }

    [Fact]
    public void Refreshes_come_before_the_preps()
    {
        var (config, graph) = RefreshDay();
        var claude = new Claude();
        Assert.Equal(0, Engine(config, graph, Host(claude, concurrency: 1)).Run());
        var prompts = claude.Prompts.ToList();
        Assert.Equal(4, prompts.Count);
        Assert.Contains("starts within the hour", prompts[0]);   // the refresh first, then the three preps
        Assert.All(prompts.Skip(1), p => Assert.StartsWith("Write Alex's prep", p));
        Assert.Contains("Kim moved the review", File.ReadAllText(PrepPath(config, "Kim Lee")));
        Assert.Equal(1, log.Count(l => l.StartsWith("refresh: checking", StringComparison.Ordinal)));   // looked at once a run
    }

    [Fact]
    public void A_refresh_never_waits_behind_the_batch()
    {
        var (config, graph) = RefreshDay();
        var claude = new Claude();
        var waited = 0;
        // Every prep waits until the refresh has been run: if the refresh queued behind the batch, it would wait for ever.
        claude.During = prompt =>
        {
            if (!prompt.Contains("starts within the hour", StringComparison.Ordinal)
                && !SpinWait.SpinUntil(() => claude.Prompts.Any(p => p.Contains("starts within the hour", StringComparison.Ordinal)), TimeSpan.FromSeconds(10)))
                Interlocked.Increment(ref waited);
        };
        Assert.Equal(0, Engine(config, graph, Host(claude)).Run());
        Assert.Equal(0, waited);
        Assert.Contains("Kim moved the review", File.ReadAllText(PrepPath(config, "Kim Lee")));
        Assert.All(["Sam Jones", "Lee Park", "Max Moss"], p => Assert.True(File.Exists(PrepPath(config, p))));
    }

    [Fact]
    public void At_the_usage_limit_with_two_running_one_job_is_queued_and_one_notice_given()
    {
        var (config, repo) = Setup();
        var claude = new Claude();
        var reset = new DateTimeOffset(2026, 11, 11, 13, 0, 0, TimeSpan.Zero);
        // The first prep is written; the second, running beside it, meets the limit; nothing new starts after.
        claude.During = prompt =>
        {
            SpinWait.SpinUntil(() => claude.Running >= 2, TimeSpan.FromSeconds(5));
            if (For(prompt, "Kim Lee"))
                throw new LimitReachedException(reset, "You've hit your limit");
            Thread.Sleep(200);
        };
        Assert.Equal(0, Engine(config, new Graph(Meetings(People)), Host(claude)).Run());
        Assert.Equal(2, claude.Prompts.Count);   // Sam and Kim, side by side; Lee and Max never started
        Assert.True(File.Exists(PrepPath(config, "Sam Jones")), string.Join("\n", log));   // the one running finished, and was written
        Assert.False(File.Exists(PrepPath(config, "Kim Lee")));
        Assert.Single(repo.Commits());
        var argv = Assert.Single(retries);
        Assert.Equal(["--config", config.Path, "run"], argv.Skip(1));
        Assert.Equal(["Claude usage limit reached"], notes);
        Assert.Contains(log, l => l.Contains("stopped at the usage limit", StringComparison.Ordinal));
    }

    [Fact]
    public void Both_meeting_the_limit_queue_one_job()
    {
        var (config, _) = Setup(git: false);
        var claude = new Claude();
        var reset = new DateTimeOffset(2026, 11, 11, 13, 0, 0, TimeSpan.Zero);
        claude.During = _ =>
        {
            SpinWait.SpinUntil(() => claude.Running >= 2, TimeSpan.FromSeconds(5));
            throw new LimitReachedException(reset, "You've hit your limit");
        };
        Assert.Equal(0, Engine(config, new Graph(Meetings(People)), Host(claude)).Run());
        Assert.Equal(2, claude.Prompts.Count);
        Assert.Single(retries);
        Assert.Equal(["Claude usage limit reached"], notes);
        Assert.DoesNotContain(People, p => File.Exists(PrepPath(config, p)));
    }

    [Fact]
    public void A_failure_beside_another_prep_is_its_own()
    {
        var (config, _) = Setup(git: false);
        var claude = new Claude
        {
            During = prompt =>
            {
                if (For(prompt, "Lee Park"))
                    throw new ClaudeRunException("claude exited 1");
            },
        };
        Assert.Equal(1, Engine(config, new Graph(Meetings(People)), Host(claude)).Run());
        Assert.Equal(["Prep failed"], notes);
        Assert.Equal(3, People.Count(p => File.Exists(PrepPath(config, p))));
        Assert.Contains(log, l => l.Contains("3 written, 1 failed", StringComparison.Ordinal));
    }

    private const string TwoDocuments = """

        [kind.update]
        describe = "weekly update"
        rules = "Write the update."
        document = true

        [kind.review]
        describe = "weekly review"
        rules = "Write the review; read this week's update."
        document = true

        [series."Weekly update"]
        kind = "update"
        folder = "comms/weekly-updates"
        file = "{date}-update.md"
        weekly = [{day = "Wed", start = "14:00", end = "15:00"}]
        due_same_day_at = "07:00"

        [series."Weekly review draft"]
        kind = "review"
        folder = "reviews/weekly"
        file = "{date}-weekly-review.md"
        weekly = [{day = "Wed", start = "15:30", end = "16:00"}]
        due_same_day_at = "07:00"
        """;

    [Fact]
    public void Documents_due_in_one_run_are_written_one_after_another_so_the_review_can_read_the_update()
    {
        var (config, _) = Setup(git: false, extra: TwoDocuments);
        var updates = Path.Combine(root, "repo", "comms", "weekly-updates");
        bool? updateThere = null;
        var aloneForReview = false;
        var claude = new Claude();
        claude.During = prompt =>
        {
            if (prompt.StartsWith("Write Alex's weekly review,", StringComparison.Ordinal))
            {
                updateThere = Directory.Exists(updates) && Directory.EnumerateFiles(updates, "*.md").Any();
                aloneForReview = claude.Running == 1;
            }
            else
                Thread.Sleep(50);   // the preps and the update take a while: a review run beside them would overlap
        };
        var engine = Engine(config, new Graph(Meetings(People)), Host(claude));

        Assert.Equal(0, engine.Run());

        Assert.True(updateThere, "the review was written before the update");
        Assert.True(aloneForReview, "the review was written beside something else");
        Assert.Equal(2, claude.MostAtOnce);   // the preps and the update still go two at a time
        var prompts = claude.Prompts.ToList();
        Assert.Equal(6, prompts.Count);
        Assert.StartsWith("Write Alex's weekly review,", prompts[^1], StringComparison.Ordinal);
        Assert.Contains(log, l => l.EndsWith("s: 6 written", StringComparison.Ordinal));
    }

    [Fact]
    public void Concurrent_preps_is_a_setting_from_one_to_four()
    {
        var (config, _) = Setup(git: false);
        Assert.Equal(2, config.ConcurrentPreps);
        Assert.Equal(1, Setup(git: false, extra: "concurrent_preps = 1", folder: "one").Config.ConcurrentPreps);
        string[] refused = ["0", "5", "\"two\"", "1.5"];
        for (var i = 0; i < refused.Length; i++)
        {
            var bad = refused[i];
            Assert.Contains("concurrent_preps",
                Assert.Throws<SettingsException>(() => Setup(git: false, extra: $"concurrent_preps = {bad}", folder: $"bad{i}")).Message);
        }
        Assert.Contains("concurrent_preps", Config.KnownKeys);   // a base file can give it
        // The setting is what a run uses unless its host (or the tests' default, 1) says otherwise.
        Assert.Equal(PrepsHost.DefaultConcurrency ?? 2, new Engine(config, new Fixture.NoGraph(), Log, new PrepsHost()).Concurrency);
        Assert.Equal(3, new Engine(config, new Fixture.NoGraph(), Log, new PrepsHost { Concurrency = 3 }).Concurrency);
    }

    // ---- rec 6: the leave read, plan, the calendar copy ----------------------------------------------------------

    private const string LeaveSettings = """

        [kind.re-entry]
        describe = "re-entry pack"
        rules = "Back {return_day}."
        document = true

        [series."Re-entry pack"]
        kind = "re-entry"
        leave = "return"
        file = "{return_day}.md"
        """;

    private sealed class Recording(params JsonObject[] events) : IGraph
    {
        public List<string> Urls { get; } = [];

        public JsonObject Get(string url)
        {
            Urls.Add(url);
            return url.StartsWith("/me/chats", StringComparison.Ordinal) ? new JsonObject { ["value"] = new JsonArray() } : [];
        }

        public IEnumerable<JsonNode?> Pages(string url, IReadOnlyDictionary<string, string>? headers = null)
        {
            Urls.Add(url);
            return url.StartsWith("/me/calendarView", StringComparison.Ordinal) ? events.Select(e => (JsonNode?)e.DeepClone()).ToList() : [];
        }

        public int LeaveReads => Urls.Count(u => u.Contains("categories", StringComparison.Ordinal));
    }

    [Fact]
    public void The_leave_read_is_kept_under_its_window_so_the_watcher_ready_and_plan_share_it()
    {
        using var f = new Fixture(Fixture.Settings + LeaveSettings, Now);
        var graph = new Recording(Fixture.Event("Sam 1:1", "2026-11-11T11:00", "2026-11-11T11:30", "Sam Jones"));
        var today = DateOnly.FromDateTime(Now);
        new Engine(f.Config, graph, f.Log.Add, f.Host()).Upcoming(Now);                 // the watcher: to Thursday
        Assert.Equal(1, graph.LeaveReads);
        new Engine(f.Config, graph, f.Log.Add, f.Host()).Plans(today, 2);              // ready: today and the next working day
        new Engine(f.Config, graph, f.Log.Add, f.Host()).PlanRows(today, 5);           // plan: plan_days
        new Engine(f.Config, graph, f.Log.Add, f.Host()).PlanRows(today.AddDays(1), 7);
        Assert.Equal(1, graph.LeaveReads);   // until 1.15.0, three reads: each span was a key of its own
        // Only what the leave rules read.
        var url = Uri.UnescapeDataString(graph.Urls.Single(u => u.Contains("categories", StringComparison.Ordinal)));
        Assert.Contains("isAllDay,categories", url);
        Assert.DoesNotContain("webLink", url);
        Assert.DoesNotContain("onlineMeeting", url);
        var kept = (JsonObject)PyJson.Parse(File.ReadAllText(f.Config.StateFile))!["leave"]!;
        Assert.Equal(("2026-09-30", "2026-12-31"), ((string)kept["from"]!, (string)kept["to"]!));   // 42 days before, 8 + 42 after
        Assert.Equal("5", (string)kept["min_working_days"]!);

        // A span outside it is read for itself, and doesn't replace the kept one.
        new Engine(f.Config, graph, f.Log.Add, f.Host()).PlanRows(today.AddDays(60), 1);
        Assert.Equal(2, graph.LeaveReads);
        Assert.Equal("2026-09-30", (string)((JsonObject)PyJson.Parse(File.ReadAllText(f.Config.StateFile))!["leave"]!)["from"]!);
        new Engine(f.Config, graph, f.Log.Add, f.Host()).Upcoming(Now);
        Assert.Equal(2, graph.LeaveReads);

        // A copy kept before 1.15.0 (a key of its own span) is read again once.
        var state = (JsonObject)PyJson.Parse(File.ReadAllText(f.Config.StateFile))!;
        state["leave"] = new JsonObject { ["key"] = "2026-09-30/2026-12-29/5", ["read"] = PyTime.Iso(Now, "seconds"), ["periods"] = new JsonArray() };
        File.WriteAllText(f.Config.StateFile, PyJson.Dump(state, 2));
        new Engine(f.Config, graph, f.Log.Add, f.Host()).Upcoming(Now);
        new Engine(f.Config, graph, f.Log.Add, f.Host()).Upcoming(Now);
        Assert.Equal(3, graph.LeaveReads);
    }

    private static (int Code, string Out) Cli(Fixture f, IGraph graph, DateTime now, params string[] args)
    {
        var output = new StringWriter();
        var host = new PrepsHost
        {
            Out = output, Err = TextWriter.Null, Clock = Clock.Fixed(now, ScenarioRunner.London), Claude = new Fixture.Claude(f),
            Processes = new Fixture.Processes(f), Notify = (_, _) => { }, Graph = (_, _, _) => graph, LockPrefix = "mp-test-", Env = _ => null,
        };
        return (MeetingPreps.Cli.Run(["--config", Path.Combine(f.Dir, "config.toml"), .. args], host), output.ToString());
    }

    private static Dictionary<string, (string Text, DateTime Written)> Snapshot(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
            .Where(p => !p.EndsWith("log.txt", StringComparison.Ordinal))
            .ToDictionary(p => p, p => (File.ReadAllText(p), File.GetLastWriteTimeUtc(p)));

    [Fact]
    public void Plan_writes_nothing()
    {
        using var f = new Fixture(Fixture.Settings + LeaveSettings, Now);
        var graph = new Recording(Fixture.Event("Sam 1:1", "2026-11-11T11:00", "2026-11-11T11:30", "Sam Jones"));
        var before = Snapshot(f.Dir);
        Assert.Equal(0, Cli(f, graph, Now, "plan").Code);
        Assert.Equal(0, Cli(f, graph, Now, "plan", "--json").Code);
        Assert.Equal(0, Cli(f, graph, Now, "prompt", "2026-11-11", "Sam Jones").Code);
        Assert.False(File.Exists(f.Config.StateFile));
        Assert.False(File.Exists(f.Config.CalendarCache));
        Assert.Equal(before.Keys.Order(), Snapshot(f.Dir).Keys.Order());

        // With the copies there (the watcher's), two hours on, when they'd be read again: still nothing changes.
        new Engine(f.Config, graph, f.Log.Add, f.Host()).Upcoming(Now);
        Assert.True(File.Exists(f.Config.StateFile) && File.Exists(f.Config.CalendarCache));
        var kept = Snapshot(f.Dir);
        var reads = graph.LeaveReads;
        Assert.Equal(0, Cli(f, graph, Now.AddHours(2), "plan").Code);
        Assert.Equal(reads + 1, graph.LeaveReads);   // read, as the copy is over an hour old, and not kept
        Assert.Equal(kept, Snapshot(f.Dir));
    }

    [Fact]
    public void The_calendar_copy_is_written_only_when_it_changes()
    {
        using var f = new Fixture(now: Now);
        var sam = Fixture.Event("Sam 1:1", "2026-11-11T11:00", "2026-11-11T11:30", "Sam Jones");
        new Engine(f.Config, new Recording(sam), f.Log.Add, f.Host()).Upcoming(Now);
        var old = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(f.Config.CalendarCache, old);

        new Engine(f.Config, new Recording(sam), f.Log.Add, f.Host()).Upcoming(Now);
        Assert.Equal(old, File.GetLastWriteTimeUtc(f.Config.CalendarCache));   // the same calendar: left as it is

        var later = Fixture.Event("Kim catch-up", "2026-11-11T15:00", "2026-11-11T15:30", "Kim Lee");
        new Engine(f.Config, new Recording(sam, later), f.Log.Add, f.Host()).Upcoming(Now);
        Assert.NotEqual(old, File.GetLastWriteTimeUtc(f.Config.CalendarCache));   // changed: written
        Assert.Contains("Kim catch-up", File.ReadAllText(f.Config.CalendarCache));

        // Unchanged but over an hour old: written again, so its time says when it was last read.
        File.SetLastWriteTimeUtc(f.Config.CalendarCache, old);
        var host = new PrepsHost
        {
            Clock = Clock.Fixed(Now.AddMinutes(61), ScenarioRunner.London), Claude = new Fixture.Claude(f), Notify = (_, _) => { },
            LockPrefix = "mp-test-", Out = TextWriter.Null, Err = TextWriter.Null,
        };
        new Engine(f.Config, new Recording(sam, later), f.Log.Add, host).Upcoming(Now.AddMinutes(61));
        Assert.NotEqual(old, File.GetLastWriteTimeUtc(f.Config.CalendarCache));
        Assert.Contains("\"read\": \"2026-11-11T09:01:00\"", File.ReadAllText(f.Config.CalendarCache));
    }

    // ---- the 1:1 mail without bodies, the chats paged ---------------------------------------------------------------

    private static JsonObject Email(string id, string from, string subject, string received) => new()
    {
        ["id"] = id, ["subject"] = subject, ["bodyPreview"] = "Short preview", ["receivedDateTime"] = received, ["parentFolderId"] = "i",
        ["from"] = new JsonObject { ["emailAddress"] = new JsonObject { ["name"] = from, ["address"] = from.Split(' ')[0].ToLowerInvariant() + "@example.com" } },
        ["toRecipients"] = new JsonArray(new JsonObject { ["emailAddress"] = new JsonObject { ["name"] = "Alex Smith", ["address"] = "alex@example.com" } }),
    };

    [Fact]
    public void A_one_to_ones_mail_is_listed_without_bodies_and_only_the_kept_ones_are_read()
    {
        using var f = new Fixture(now: Now);
        var graph = new Graph([], Email("m1", "Kim Lee", "Budget", "2026-11-10T09:00:00Z"), Email("m2", "Sam Jones", "Rollout", "2026-11-10T10:00:00Z"),
            Email("m3", "Lee Park", "Lunch", "2026-11-10T11:00:00Z"))
        {
            Answer = url => url.StartsWith("/me/messages/m2?", StringComparison.Ordinal)
                ? new JsonObject { ["body"] = new JsonObject { ["content"] = "The rollout moves to Monday. " + new string('x', 200) } }
                : null,
        };
        var text = Context.Mail(graph, f.Config, "Sam Jones", f.Clock);
        var asked = graph.Asked.ToList();
        Assert.All(asked.Where(a => a.Url.StartsWith("/me/messages?", StringComparison.Ordinal) || a.Url.StartsWith("/me/mailFolders/sentitems", StringComparison.Ordinal)),
            a =>
            {
                Assert.EndsWith("parentFolderId", a.Url);   // no body in the list
                Assert.Null(a.Headers);
            });
        var body = Assert.Single(asked, a => a.Url.StartsWith("/me/messages/", StringComparison.Ordinal));
        Assert.Equal("/me/messages/m2?$select=body", body.Url);   // only Sam's
        Assert.Equal("outlook.body-content-type=\"text\"", body.Headers!["Prefer"]);
        Assert.Contains("Full text:\n    The rollout moves to Monday.", text);
        Assert.DoesNotContain("Budget", text);

        // A body that can't be read leaves the email's line, and says so in the log.
        var failing = new Graph([], Email("m2", "Sam Jones", "Rollout", "2026-11-10T10:00:00Z"))
        {
            Answer = url => url.StartsWith("/me/messages/", StringComparison.Ordinal) ? throw new IOException("404 Not Found") : null,
        };
        var lines = new List<string>();
        var shown = Context.Mail(failing, f.Config, "Sam Jones", f.Clock, log: lines.Add);
        Assert.Contains("Rollout | Short preview", shown);
        Assert.DoesNotContain("Full text", shown);
        Assert.Contains(lines, l => l.Contains("an email's body couldn't be read", StringComparison.Ordinal));

        // A group's mail never reads a body.
        var group = new Graph([], Email("m2", "Sam Jones", "Rollout", "2026-11-10T10:00:00Z"));
        Context.Mail(group, f.Config, null, f.Clock);
        Assert.DoesNotContain(group.Asked, a => a.Url.StartsWith("/me/messages/", StringComparison.Ordinal));
    }

    [Fact]
    public void Every_page_of_chats_is_read()
    {
        using var f = new Fixture(now: Now);
        JsonObject Chat(string id, params string[] members) => new()
        {
            ["id"] = id, ["chatType"] = members.Length == 2 ? "oneOnOne" : "group",
            ["members"] = new JsonArray(members.Select(m => (JsonNode)new JsonObject { ["displayName"] = m }).ToArray()),
        };
        var graph = new Graph([])
        {
            Answer = url => url switch
            {
                "/me/chats?$expand=members&$top=50" => new JsonObject
                {
                    ["value"] = new JsonArray(Chat("c1", "Alex Smith", "Kim Lee")), ["@odata.nextLink"] = "https://graph.microsoft.com/v1.0/me/chats?page=2",
                },
                "https://graph.microsoft.com/v1.0/me/chats?page=2" => new JsonObject { ["value"] = new JsonArray(Chat("c2", "Alex Smith", "Sam Jones")) },
                _ when url.StartsWith("/chats/c2/messages", StringComparison.Ordinal) => new JsonObject
                {
                    ["value"] = new JsonArray(new JsonObject
                    {
                        ["messageType"] = "message", ["createdDateTime"] = "2026-11-10T09:00:00Z", ["body"] = new JsonObject { ["content"] = "On page two" },
                        ["from"] = new JsonObject { ["user"] = new JsonObject { ["displayName"] = "Sam Jones" } },
                    }),
                },
                _ => new JsonObject { ["value"] = new JsonArray() },
            },
        };
        Assert.Contains("Sam Jones: On page two", Context.Teams(graph, "Sam Jones", f.Clock));   // until 1.15.0, only the first 50 chats

        // At most 20 pages, and the log says when there were more.
        var endless = new Graph([]) { Answer = url => url.Contains("chats", StringComparison.Ordinal)
            ? new JsonObject { ["value"] = new JsonArray(), ["@odata.nextLink"] = "https://graph.microsoft.com/v1.0/me/chats?more" } : null };
        var lines = new List<string>();
        Context.Chats(endless, lines.Add);
        Assert.Equal(Context.ChatPages, endless.Asked.Count);
        Assert.Contains("  Teams: over 1000 chats; the rest weren't read", lines);
    }

    // ---- rec 1: the Graph client's notices in the log ------------------------------------------------------------------

    [Fact]
    public void The_watcher_gives_the_graph_client_its_log()
    {
        using var f = new Fixture(now: Now);
        Action<string>? given = null;
        var ticks = 0;
        var host = new PrepsHost
        {
            Clock = f.Clock, Claude = new Fixture.Claude(f), Notify = (_, _) => { }, LockPrefix = "mp-test-" + Guid.NewGuid().ToString("N"),
            Graph = (_, _, graphLog) =>
            {
                given = graphLog;
                graphLog("  Graph retry 1 in 5s: GET /me/calendarView");   // as the client would say it
                return new Recording();
            },
            Sleep = _ => { },
        };
        Assert.Equal(0, Watch.Run(f.Config, host, () => ticks++ < 1));
        Assert.NotNull(given);
        var written = File.ReadAllText(f.Config.LogFile);
        Assert.Contains("Graph retry 1 in 5s: GET /me/calendarView", written);
        Assert.Matches(@"run: done in \d+\.\d s", written);   // every run's last line says how long it took
        Assert.DoesNotContain("asleep", written);              // and nothing about sleep when there was none

        // The real client takes it too.
        Assert.NotNull(GraphReader.ClientFor(f.Config, false, _ => { }));
    }

    // ---- 1.15.1: the done line is timed awake ----------------------------------------------------------------------------

    private static string DoneLine(Func<(TimeSpan Awake, TimeSpan Asleep)> timer)
    {
        using var f = new Fixture(now: Now);
        var ticks = 0;
        var started = 0;
        var host = new PrepsHost
        {
            Clock = f.Clock, Claude = new Fixture.Claude(f), Notify = (_, _) => { }, LockPrefix = "mp-test-" + Guid.NewGuid().ToString("N"),
            Graph = (_, _, _) => new Recording(),
            Sleep = _ => { },
            RunTimer = () =>
            {
                started++;
                return timer;
            },
        };
        Assert.Equal(0, Watch.Run(f.Config, host, () => ticks++ < 1));
        Assert.Equal(1, started);   // one timer a run, started when the run starts
        return File.ReadAllLines(f.Config.LogFile).Single(line => line.Contains("run: done in", StringComparison.Ordinal));
    }

    [Fact]
    public void The_done_line_is_the_runs_time_awake_and_says_when_the_machine_slept_during_it()
    {
        // The other tools logged "took 127908.8s" for a run frozen by a weekend's sleep (6 Dec 2026); this one had the
        // same wall-clock difference.
        Assert.EndsWith("run: done in 12.4 s, plus 35 h 31 min asleep", DoneLine(() => (TimeSpan.FromSeconds(12.4), new TimeSpan(35, 31, 36))));
    }

    [Fact]
    public void The_done_line_is_as_it_was_when_the_machine_did_not_sleep()
    {
        Assert.EndsWith("run: done in 41.2 s", DoneLine(() => (TimeSpan.FromSeconds(41.23), TimeSpan.Zero)));
    }
}
