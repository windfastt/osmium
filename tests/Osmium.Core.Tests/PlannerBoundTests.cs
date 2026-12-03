using Osmium.Core.Pipeline;
using Osmium.Core.Planning;
using static Osmium.Core.Tests.PlannerFixtures;

namespace Osmium.Core.Tests;

/// <summary>Planning many groups holds the samples of only a few at a time.</summary>
public class PlannerBoundTests
{
    /// <summary>Counts how many trial calls, each holding its group's sample, are waiting at once.</summary>
    private sealed class CountingTrials : ITrialRunner
    {
        private int _now;
        public int Most;

        public async Task<long[]> RunAsync(IReadOnlyList<PipelineSpec> specs, byte[] sample, CancellationToken ct)
        {
            int n = Interlocked.Increment(ref _now);
            lock (this) Most = Math.Max(Most, n);
            await Task.Delay(2, ct);
            Interlocked.Decrement(ref _now);
            return specs.Select(s => (long)(sample.Length / 2 + s.ToString().Length)).ToArray();
        }
    }

    [Fact]
    public async Task AThousandOneFileGroupsArePlannedAFewAtATime()
    {
        using var t = new TempDir();
        string dir = t.Sub("in");
        Directory.CreateDirectory(dir);
        for (int i = 0; i < 1000; i++) File.WriteAllBytes(Path.Combine(dir, $"f{i:D4}.txt"), Synthetic.Text(8192, seed: (ulong)i + 1));
        var own = new Rule { Id = "own", Match = new RuleMatch { Globs = ["*.txt"] }, Actions = new RuleActions { Solid = "own" } };
        var trials = new CountingTrials();
        var options = Options(Profile.Max, trials, threads: 2) with { Rules = RuleSet.Combine(RuleSet.BuiltIn(), new RuleSet { Rules = [own] }) };

        var plan = await new Planner(options).BuildAsync(Scanner.Scan([dir], ct: Ct), Ct);

        Assert.Equal(1000, plan.Groups.Count);
        Assert.All(plan.Groups, g => Assert.NotNull(g.Spec));
        Assert.InRange(trials.Most, 1, Planner.GroupsAtOnce(2));
    }
}
