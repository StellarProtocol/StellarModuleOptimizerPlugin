using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Stellar.Abstractions.Domain.Inventory;
using Xunit;
using Xunit.Abstractions;

namespace Stellar.ModuleOptimizer.Tests;

/// <summary>
/// Normal on a real-size synthetic inventory (1,900 modules, all categories in the mask), printed per phase so the
/// speed can be compared across changes — run with <c>--logger "console;verbosity=detailed"</c>. Only a generous
/// sanity bound is asserted (a CI box can be slow); the real budget is ~1 s in game.
/// </summary>
public class NormalTimingTests
{
    private readonly ITestOutputHelper _out;

    public NormalTimingTests(ITestOutputHelper output) => _out = output;

    [Theory]
    [InlineData(0, 0, 0)]       // no floors
    [InlineData(2404, 1114, 12)] // the in-game case: Life Wave >= 12, Elite Strike >= 12
    [InlineData(2404, 1409, 20)] // tight
    public void Normal_timing_on_a_1900_module_inventory(int attrA, int attrB, int floor)
    {
        var mods = SyntheticInventory.Generate(new Random(4242), 1900);
        var targets = attrA == 0 ? new[] { 2404, 1114 } : new[] { attrA, attrB };
        var floors = attrA == 0 ? new Dictionary<int, int>() : new Dictionary<int, int> { [attrA] = floor, [attrB] = floor };
        var req = new OptimizeRequest(mods, targets, 7, 10, floors, Array.Empty<long>(), OptimizeMode.Normal, 0);

        ModuleOptimizerEngine.Run(req, new OptimizeProgress(), CancellationToken.None); // warm-up (JIT)
        var sw = Stopwatch.StartNew();
        var result = ModuleOptimizerEngine.Run(req, new OptimizeProgress(), CancellationToken.None);
        sw.Stop();

        var s = result.Normal!;
        _out.WriteLine(
            $"[Timing] n={s.Candidates} floors {attrA}/{attrB}>={floor}: {sw.Elapsed.TotalMilliseconds:F0}ms " +
            $"pool={s.PoolSize} leaves={s.PoolLeaves:N0} ({s.PoolMs:F0}ms) starts={s.Starts} swaps={s.SwapEvals:N0} " +
            $"improved={s.Improvements} ({s.SwapMs:F0}ms) polish={s.PolishEvals:N0} improved={s.PolishImprovements} " +
            $"({s.PolishMs:F0}ms) checked={result.Checked:N0} top={string.Join(",", result.Combos.Select(c => c.Score))}");
        Assert.Equal(OptimizeOutcome.Completed, result.Outcome);
        Assert.True(sw.Elapsed.TotalSeconds < 30, "Normal took far longer than its ~1 s budget");
    }
}
