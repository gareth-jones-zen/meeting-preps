using System.Text.Json.Nodes;

using MeetingPreps.Parity;

namespace MeetingPreps.Tests;

/// <summary>Every scenario the Python oracle ran, run again here: the records must be the same. Golden/scenarios.jsonl
/// is synthetic and committed, made from the Python's v0.1.1 by the oracle and scenario generator in tests/parity/ at
/// commit 4d63562 (see PLAN.md). Since 1.13.0 the results of the scenarios that write or prompt for a prep are .NET's
/// own, regenerated once for the prep's title line (no [DRAFT]), so parity with the Python ends for that template; every
/// other difference was checked to be none. MEETING_PREPS_PARITY_FILE names a larger local file (a fuzz run, or one
/// built on real settings), which never goes in the repo.</summary>
public class ParityTests
{
    public static IEnumerable<TheoryDataRow<string>> Committed() =>
        Lines(Path.Combine(AppContext.BaseDirectory, "Golden", "scenarios.jsonl")).Select(n => new TheoryDataRow<string>(n));

    private static readonly Dictionary<string, JsonObject> Cache = [];

    private static IEnumerable<string> Lines(string file)
    {
        foreach (var line in File.ReadLines(file))
        {
            if (string.IsNullOrWhiteSpace(line))
                continue;
            var node = (JsonObject)JsonNode.Parse(line)!;
            var name = (string)node["scenario"]!["name"]!;
            lock (Cache)
                Cache[file + "|" + name] = node;
            yield return file + "|" + name;
        }
    }

    private static void Check(string key)
    {
        JsonObject golden;
        lock (Cache)
            golden = Cache[key];
        var scenario = (JsonObject)golden["scenario"]!;
        var actual = JsonNode.Parse(ScenarioRunner.Run(scenario).ToJsonString());
        var difference = ScenarioRunner.Difference(golden["result"], actual, "$", (bool?)scenario["loose_message"] ?? false);
        Assert.True(difference is null, $"{scenario["name"]}: {difference}");
    }

    [Theory]
    [MemberData(nameof(Committed))]
    public void Matches_the_python(string key) => Check(key);

    /// <summary>MEETING_PREPS_REWRITE_GOLDEN=path/to/scenarios.jsonl runs every scenario in it and writes this tool's
    /// results back in place, for a deliberate change of behaviour (1.15.0: refreshes first, the 1:1 mail list without
    /// bodies, the chats read once a run, a run's duration). Every difference is listed in path.changes.txt, for checking
    /// before the file is committed. Skipped unless set.</summary>
    [Fact]
    public void Rewrite_the_goldens()
    {
        var file = Environment.GetEnvironmentVariable("MEETING_PREPS_REWRITE_GOLDEN");
        if (string.IsNullOrEmpty(file))
            Assert.Skip("MEETING_PREPS_REWRITE_GOLDEN isn't set");
        var lines = new List<string>();
        var changes = new List<string>();
        foreach (var line in File.ReadLines(file))
        {
            if (string.IsNullOrWhiteSpace(line))
            {
                lines.Add(line);
                continue;
            }
            var node = (JsonObject)JsonNode.Parse(line)!;
            var scenario = (JsonObject)node["scenario"]!;
            var actual = JsonNode.Parse(ScenarioRunner.Run(scenario).ToJsonString());
            var found = new List<string>();
            if (ScenarioRunner.Difference(node["result"], actual, "$", (bool?)scenario["loose_message"] ?? false) is not null)
                ScenarioRunner.Differences(node["result"], actual, "$", found);
            if (found.Count == 0)
            {
                lines.Add(line);   // unchanged, byte for byte
                continue;
            }
            changes.Add($"## {scenario["name"]}\n" + string.Join("\n", found));
            node["result"] = actual;
            lines.Add(PyCompat.PyJson.Dump(node));
        }
        File.WriteAllText(file, string.Join("\n", lines) + "\n");
        File.WriteAllText(file + ".changes.txt", $"{changes.Count} scenarios changed\n\n" + string.Join("\n\n", changes) + "\n");
    }

    [Fact]
    public void Matches_the_python_on_the_local_file()
    {
        var file = Environment.GetEnvironmentVariable("MEETING_PREPS_PARITY_FILE");
        if (string.IsNullOrEmpty(file))
            Assert.Skip("MEETING_PREPS_PARITY_FILE isn't set");
        var failures = new List<string>();
        var count = 0;
        foreach (var key in Lines(file).ToList())
        {
            count++;
            try
            {
                Check(key);
            }
            catch (Exception error)
            {
                failures.Add(error.Message);
            }
        }
        File.WriteAllText(file + ".net-summary.txt", $"{count} scenarios, {failures.Count} different\n" + string.Join("\n\n", failures.Take(20)));
        Assert.True(failures.Count == 0, $"{failures.Count} of {count} differ; first: {failures.FirstOrDefault()}");
    }
}
