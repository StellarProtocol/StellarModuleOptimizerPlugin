using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Stellar.Abstractions.Domain.Inventory;
using Xunit;
using Xunit.Abstractions;

namespace Stellar.ModuleOptimizer.Tests;

/// <summary>
/// Proof that Normal finds the true best set: on 200 seeded synthetic inventories of 60-75 modules, Normal's #1 score
/// must equal the #1 of a brute force over ALL C(n, 5) sets (same <see cref="ComboEvaluator"/>, which
/// <c>ComboEvaluator_matches_combat_power_and_floor_gate</c> pins to <see cref="CombatPower"/>), for four floor
/// shapes per inventory: none, loose, tight (near each attr's max) and all-targets-floored, with 1-4 targets.
/// The top-10 agreement is measured and printed (run with <c>--logger "console;verbosity=detailed"</c>).
///
/// At 60-75 modules the shipped pool covers most of the inventory, so the same cases also run with a STRESS tuning
/// (a 16-module pool): there the pool alone misses the best set most of the time and local search has to find it.
/// The brute force runs once per inventory for all four cases, in parallel across inventories.
/// </summary>
public class NormalVsBruteForceTests
{
    private const int Seeds = 200;
    private const int TopK = 10;
    private const int AllCategories = 7;

    // Inventory size range. Up to 90 was the target, but brute force is C(n, 5) per inventory (C(90,5) = 44M) and
    // 200 inventories of 60-90 took ~9 s wall on a 28-thread box; 60-75 keeps the suite at a few seconds.
    private const int MinModules = 60;
    private const int MaxModules = 75;

    internal static readonly NormalTuning Stress = new(
        PoolSize: 16, AttrReserve: 1, StartCount: 8, ShortlistSize: 32, PolishCount: 2,
        PolishWidth: NormalTuning.WholeInventory);

    private readonly ITestOutputHelper _out;

    public NormalVsBruteForceTests(ITestOutputHelper output) => _out = output;

    internal sealed record Case(string Kind, int[] Targets, Dictionary<int, int> Floors);

    internal sealed record World(int Seed, List<ModuleInfo> Mods, long[] Worn, Case[] Cases, int[][] BruteTop);

    private static readonly Lazy<World[]> Worlds = new(BuildWorlds, LazyThreadSafetyMode.ExecutionAndPublication);
    private static double _bruteSeconds;

    [Fact]
    public void Normal_top_score_equals_brute_force_with_the_shipped_tuning()
        => Compare(NormalTuning.Default, "default", requireAllTop1: true);

    [Fact]
    public void Normal_top_score_equals_brute_force_with_a_pool_far_smaller_than_the_inventory()
        => Compare(Stress, "stress (pool 16)", requireAllTop1: true);

    internal void CompareForExperiment(NormalTuning tuning, string label) => Compare(tuning, label, requireAllTop1: false);

    private void Compare(NormalTuning tuning, string label, bool requireAllTop1)
    {
        var worlds = Worlds.Value;
        var results = new (int[] Scores, double Ms)[worlds.Length][];
        var sw = Stopwatch.StartNew();
        Parallel.For(0, worlds.Length, w =>
        {
            var world = worlds[w];
            results[w] = new (int[], double)[world.Cases.Length];
            for (var c = 0; c < world.Cases.Length; c++)
            {
                var cs = world.Cases[c];
                var req = new OptimizeRequest(world.Mods, cs.Targets, AllCategories, TopK, cs.Floors, world.Worn,
                    OptimizeMode.Normal, 0);
                var t = Stopwatch.GetTimestamp();
                var run = ModuleOptimizerEngine.Run(req, new OptimizeProgress(), CancellationToken.None, tuning);
                var ms = (Stopwatch.GetTimestamp() - t) * 1000d / Stopwatch.Frequency;
                results[w][c] = (run.Combos.Select(x => x.Score).ToArray(), ms);
            }
        });
        sw.Stop();

        int cases = 0, feasible = 0, top1 = 0, fullTop10 = 0;
        long overlapSum = 0, overlapMax = 0;
        double normalMs = 0, worstMs = 0;
        var misses = new List<string>();
        var perKind = new SortedDictionary<string, (int Cases, int Top1)>();
        for (var w = 0; w < worlds.Length; w++)
        {
            for (var c = 0; c < worlds[w].Cases.Length; c++)
            {
                var expected = worlds[w].BruteTop[c];
                var (actual, ms) = results[w][c];
                cases++;
                normalMs += ms;
                worstMs = Math.Max(worstMs, ms);
                var kind = worlds[w].Cases[c].Kind;
                perKind.TryGetValue(kind, out var k);
                var hit = expected.Length == 0 ? actual.Length == 0 : actual.Length > 0 && actual[0] == expected[0];
                if (expected.Length > 0) feasible++;
                if (hit) top1++;
                else misses.Add($"seed {worlds[w].Seed} {kind}: normal {(actual.Length > 0 ? actual[0] : -1)} vs brute {expected[0]}");
                perKind[kind] = (k.Cases + 1, k.Top1 + (hit ? 1 : 0));

                // Positional top-10 agreement: Normal's i-th best score == the true i-th best score (tie-proof).
                var overlap = 0;
                for (var i = 0; i < expected.Length && i < actual.Length; i++)
                {
                    if (actual[i] == expected[i]) overlap++;
                }
                overlapSum += overlap;
                overlapMax += expected.Length;
                if (overlap == expected.Length && actual.Length == expected.Length) fullTop10++;
            }
        }

        _out.WriteLine($"[NormalVsBrute] tuning={label}: {cases} cases ({feasible} feasible) over {worlds.Length} inventories");
        _out.WriteLine($"  #1 matches: {top1}/{cases}   full top-10 matches: {fullTop10}/{cases}   " +
            $"top-10 positional overlap: {overlapSum}/{overlapMax} = {100.0 * overlapSum / Math.Max(1, overlapMax):F2}%");
        foreach (var (kind, (n, hits)) in perKind) _out.WriteLine($"  {kind,-6}: #1 {hits}/{n}");
        _out.WriteLine($"  normal: total {normalMs / 1000:F2}s cpu, mean {normalMs / cases:F1}ms, worst {worstMs:F1}ms; " +
            $"wall {sw.Elapsed.TotalSeconds:F2}s; brute force (built once) {_bruteSeconds:F2}s wall");
        foreach (var miss in misses.Take(20)) _out.WriteLine("  MISS " + miss);

        if (requireAllTop1) Assert.True(misses.Count == 0, $"{misses.Count} #1 misses, first: {misses.FirstOrDefault()}");
    }

    private static World[] BuildWorlds()
    {
        var worlds = new World[Seeds];
        var sw = Stopwatch.StartNew();
        var inputs = new (int Seed, List<ModuleInfo> Mods, long[] Worn, Case[] Cases)[Seeds];
        for (var s = 0; s < Seeds; s++)
        {
            var seed = 1000 + s;
            var rnd = new Random(seed);
            var mods = SyntheticInventory.Generate(rnd, MinModules + rnd.Next(MaxModules - MinModules + 1));
            var worn = Enumerable.Range(0, mods.Count).OrderBy(_ => rnd.Next()).Take(5).Select(i => mods[i].Uuid).ToArray();
            var cases = new[]
            {
                MakeCase(rnd, mods, "none"),
                MakeCase(rnd, mods, "loose"),
                MakeCase(rnd, mods, "tight"),
                MakeCase(rnd, mods, "all"),
            };
            inputs[s] = (seed, mods, worn, cases);
        }

        // Biggest inventories first, one at a time per thread: C(75,5) is 3x C(60,5), so a plain range split
        // leaves one thread finishing the big ones long after the rest are idle.
        var order = Enumerable.Range(0, Seeds).OrderByDescending(s => inputs[s].Mods.Count).ThenBy(s => s).ToArray();
        Parallel.ForEach(Partitioner.Create(order, EnumerablePartitionerOptions.NoBuffering), s =>
        {
            var (seed, mods, worn, cases) = inputs[s];
            worlds[s] = new World(seed, mods, worn, cases, BruteForce.TopScores(mods, cases, TopK));
        });
        _bruteSeconds = sw.Elapsed.TotalSeconds;
        return worlds;
    }

    // 1-4 targets drawn from attrs with at least 3 carriers. Floors are set
    // from each attr's best-5 sum, so they are individually reachable; a
    // "tight" pair may still be jointly impossible (then both sides must be empty).
    private static Case MakeCase(Random rnd, List<ModuleInfo> mods, string kind)
    {
        var carriers = SyntheticInventory.AllAttrs
            .Where(a => mods.Count(m => m.Parts.Any(p => p.AttrId == a)) >= 3).ToArray();
        var targets = carriers.OrderBy(_ => rnd.Next()).Take(1 + rnd.Next(4)).ToArray();
        var floors = new Dictionary<int, int>();
        int Best5(int attr) => mods.Select(m => m.Parts.Where(p => p.AttrId == attr).Sum(p => p.Value))
            .OrderByDescending(v => v).Take(5).Sum();
        switch (kind)
        {
            case "loose":
                foreach (var a in targets.Take(2)) floors[a] = Math.Max(1, Best5(a) / 2);
                break;
            case "tight":
                foreach (var a in targets.Take(2)) floors[a] = Math.Max(1, Best5(a) * 8 / 10);
                break;
            case "all":
                foreach (var a in targets) floors[a] = Math.Max(1, Best5(a) * 6 / 10);
                break;
        }
        return new Case(kind, targets, floors);
    }
}
