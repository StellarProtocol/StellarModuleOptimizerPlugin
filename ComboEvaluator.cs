using System;
using System.Collections.Generic;
using Stellar.Abstractions.Domain.Inventory;

namespace Stellar.ModuleOptimizer;

internal sealed class ComboEvaluator
{
    internal ComboEvaluator(IReadOnlyList<ModuleInfo> modules, IReadOnlyList<int> targetIds,
        IReadOnlyDictionary<int, int>? minSums) => throw new NotImplementedException();
    internal void Add(int module) => throw new NotImplementedException();
    internal void Remove(int module) => throw new NotImplementedException();
    internal bool MeetsFloors() => throw new NotImplementedException();
    internal int Score() => throw new NotImplementedException();
}
