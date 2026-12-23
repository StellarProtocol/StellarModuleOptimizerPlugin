using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using Stellar.Abstractions.Domain.Inventory;
using Xunit;
using Xunit.Abstractions;
using static Stellar.ModuleOptimizer.Tests.PrefilterMultiAttrTests;

namespace Stellar.ModuleOptimizer.Tests;

/// <summary>A fact that only runs when <c>MODOPT_SNAPSHOT</c> names a snapshot file — CI never sets it.</summary>
public sealed class SnapshotFactAttribute : FactAttribute
{
    public SnapshotFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(SnapshotBenchmarkTests.SnapshotVar)))
        {
            Skip = $"dev benchmark: set {SnapshotBenchmarkTests.SnapshotVar}=<path to {SnapshotFile.FileName}> to run";
        }
    }
}

/// <summary>A fact that only runs when <c>MODOPT_WRITE_SYNTH</c> names an output path.</summary>
public sealed class WriteSynthFactAttribute : FactAttribute
{
    public WriteSynthFactAttribute()
    {
        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(SnapshotBenchmarkTests.WriteSynthVar)))
        {
            Skip = $"dev helper: set {SnapshotBenchmarkTests.WriteSynthVar}=<output path> to write a synthetic snapshot";
        }
    }
}

/// The developer snapshot (config <c>search.dump_snapshot</c>): a round trip that always runs, and the real-data
/// benchmark (dev-only, SKIPPED unless <c>MODOPT_SNAPSHOT</c> points to a dump written in game): Normal vs Exact on
/// the dumped inventory, for the dumped request and the three
/// floor sets from the 2026-12-23 in-game report (Attack mask 1). Prints, per set: time, #1 score, top-10 and the
/// gap Exact − Normal. Exact's limit is 600 s unless <c>MODOPT_EXACT_LIMIT</c> (seconds) says otherwise.
/// Run: <c>MODOPT_SNAPSHOT=... dotnet test -c Release --filter "FullyQualifiedName~Normal_vs_exact"
/// --logger "console;verbosity=detailed"</c>.
/// </summary>
public class SnapshotBenchmarkTests
{
    internal const string SnapshotVar = "MODOPT_SNAPSHOT";
    internal const string WriteSynthVar = "MODOPT_WRITE_SYNTH";
    private const int AttackMask = 1;

    private readonly ITestOutputHelper _out;

    public SnapshotBenchmarkTests(ITestOutputHelper output) => _out = output;

    [SnapshotFact]
    public void Normal_vs_exact_on_a_real_inventory()
    {
        var path = Environment.GetEnvironmentVariable(SnapshotVar)!;
        var dumped = SnapshotFile.Read(path);
        var limit = double.TryParse(Environment.GetEnvironmentVariable("MODOPT_EXACT_LIMIT"), NumberStyles.Float,
            CultureInfo.InvariantCulture, out var l) ? l : 600;
        _out.WriteLine($"[Bench] {path}: {dumped.Modules.Count} modules, {dumped.SeedUuids.Count} seeds, exact limit {limit}s");

        var sets = new List<(string Name, IReadOnlyList<int> Targets, Dictionary<int, int> Floors, int Mask)>
        {
            ("as dumped", dumped.TargetIds, new Dictionary<int, int>(dumped.MinSums), dumped.CategoryMask),
            ("LW>=12 ES>=12", new[] { 2404, 1114 }, new() { [2404] = 12, [1114] = 12 }, AttackMask),
            ("LW20 CF20 Int16 ASPD16", new[] { 2404, 1409, 1112, 1408 },
                new() { [2404] = 20, [1409] = 20, [1112] = 16, [1408] = 16 }, AttackMask),
            ("LW24 ES21 ASPD20 CF3", new[] { 2404, 1114, 1408, 1409 },
                new() { [2404] = 24, [1114] = 21, [1408] = 20, [1409] = 3 }, AttackMask),
        };

        foreach (var (name, targets, floors, mask) in sets)
        {
            var normal = Time(dumped, targets, floors, mask, OptimizeMode.Normal, 0, out var normalMs);
            var exact = Time(dumped, targets, floors, mask, OptimizeMode.Exact, limit, out var exactMs);
            var n1 = normal.Combos.Count > 0 ? normal.Combos[0].Score : (int?)null;
            var e1 = exact.Combos.Count > 0 ? exact.Combos[0].Score : (int?)null;
            var s = normal.Normal;
            _out.WriteLine($"[Bench] {name} (mask {mask}):");
            _out.WriteLine($"  Normal {normalMs,9:F0} ms  #1 {n1?.ToString() ?? "-",5}  top10 [{Scores(normal)}]" +
                (s is null ? "" : $"  (candidates {s.Candidates}, pool {s.PoolSize}, starts {s.Starts}, " +
                    $"ms pool/climb/polish {s.PoolMs:F0}/{s.SwapMs:F0}/{s.PolishMs:F0})"));
            _out.WriteLine($"  Exact  {exactMs,9:F0} ms  #1 {e1?.ToString() ?? "-",5}  top10 [{Scores(exact)}]  " +
                $"outcome {exact.Outcome} used {exact.ModeUsed} checked {exact.Checked:N0}");
            _out.WriteLine($"  gap (Exact - Normal) #1: {(n1.HasValue && e1.HasValue ? (e1 - n1).ToString() : n1 == e1 ? "0 (both empty)" : "n/a")}" +
                $"   top-10 positional matches: {Overlap(normal, exact)}/{exact.Combos.Count}");
            Assert.NotEqual(OptimizeOutcome.Cancelled, normal.Outcome);
        }
    }

    // Dev helper: a synthetic real-size snapshot (1,900 modules) to exercise the benchmark without a game dump.
    [WriteSynthFact]
    public void Write_a_synthetic_snapshot()
    {
        var path = Environment.GetEnvironmentVariable(WriteSynthVar)!;
        var mods = SyntheticInventory.Generate(new Random(20261224), 1900);
        var req = new OptimizeRequest(mods, new[] { 2404, 1114 }, AttackMask, 10,
            new Dictionary<int, int> { [2404] = 12, [1114] = 12 }, mods.Where(m => (int)m.Category == 1).Take(5).Select(m => m.Uuid).ToArray(),
            OptimizeMode.Normal, 0);
        SnapshotFile.Write(path, req);
        _out.WriteLine($"[Bench] wrote {mods.Count} synthetic modules to {path}");
    }

    // The developer dump (search.dump_snapshot) reads back as the same request.
    [Fact]
    public void Snapshot_round_trips()
    {
        var mods = SyntheticInventory.Generate(new Random(3), 40);
        var req = new OptimizeRequest(mods, new[] { LifeWave, CritFocus }, 5, 12,
            new Dictionary<int, int> { [LifeWave] = 12, [CritFocus] = 4 }, new[] { mods[3].Uuid, mods[7].Uuid },
            OptimizeMode.Normal, 0);
        var path = Path.Combine(Path.GetTempPath(), $"modopt-snapshot-{Guid.NewGuid():N}.json");
        try
        {
            SnapshotFile.Write(path, req);
            var back = SnapshotFile.Read(path);

            Assert.Equal(req.CategoryMask, back.CategoryMask);
            Assert.Equal(req.TopN, back.TopN);
            Assert.Equal(req.TargetIds, back.TargetIds);
            Assert.Equal(req.MinSums.OrderBy(kv => kv.Key), back.MinSums.OrderBy(kv => kv.Key));
            Assert.Equal(req.SeedUuids, back.SeedUuids);
            Assert.Equal(mods.Count, back.Modules.Count);
            for (var i = 0; i < mods.Count; i++)
            {
                Assert.Equal(mods[i].Uuid, back.Modules[i].Uuid);
                Assert.Equal(mods[i].Category, back.Modules[i].Category);
                Assert.Equal(mods[i].Parts.Select(p => (p.AttrId, p.Value)), back.Modules[i].Parts.Select(p => (p.AttrId, p.Value)));
            }
            var a = ModuleOptimizerEngine.Run(req, new OptimizeProgress(), CancellationToken.None);
            var b = ModuleOptimizerEngine.Run(back, new OptimizeProgress(), CancellationToken.None);
            Assert.Equal(RoundKeys(a.Combos), RoundKeys(b.Combos));
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static List<string> RoundKeys(List<ModuleCombo> combos)
        => combos.Select(c => $"{c.Score}:{string.Join(",", c.Modules.Select(m => m.Uuid).OrderBy(u => u))}").ToList();

    private static OptimizeResult Time(OptimizeRequest dumped, IReadOnlyList<int> targets, Dictionary<int, int> floors,
        int mask, OptimizeMode mode, double limit, out double ms)
    {
        var req = dumped with
        {
            TargetIds = targets, MinSums = floors, CategoryMask = mask, TopN = 10, Mode = mode, ExactTimeLimitSeconds = limit,
        };
        var t = Stopwatch.GetTimestamp();
        var result = ModuleOptimizerEngine.Run(req, new OptimizeProgress(), CancellationToken.None);
        ms = (Stopwatch.GetTimestamp() - t) * 1000d / Stopwatch.Frequency;
        return result;
    }

    private static string Scores(OptimizeResult r) => string.Join(", ", r.Combos.Select(c => c.Score));

    private static int Overlap(OptimizeResult normal, OptimizeResult exact)
    {
        var hits = 0;
        for (var i = 0; i < exact.Combos.Count && i < normal.Combos.Count; i++)
        {
            if (normal.Combos[i].Score == exact.Combos[i].Score) hits++;
        }
        return hits;
    }
}
