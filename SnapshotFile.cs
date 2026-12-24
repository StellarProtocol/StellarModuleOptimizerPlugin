using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using Stellar.Abstractions.Domain.Inventory;

namespace Stellar.ModuleOptimizer;

/// <summary>
/// Developer-only dump of exactly what the search engine receives (config <c>search.dump_snapshot</c>), so a real
/// inventory can be replayed offline by the benchmark test (<c>MODOPT_SNAPSHOT=&lt;file&gt;</c>). One JSON object:
/// <code>
/// { "version": 1, "categoryMask": 1, "topN": 10, "mode": "Normal",
///   "targets": [2404, 1114], "minSums": { "2404": 12 }, "seedUuids": [ ... ],
///   "modules": [ { "uuid": 123, "configId": 5500101, "category": 1, "parts": [[2404, 5], [1114, 3]] } ] }
/// </code>
/// <c>category</c> is the <see cref="ModuleCategory"/> integer (the mask bit is <c>1 &lt;&lt; (category - 1)</c>);
/// each part is <c>[attrId, value]</c>. Module names are not written (they are not needed to replay a search).
/// UnityEngine-free, so the round trip is unit-tested.
/// </summary>
internal static class SnapshotFile
{
    internal const string FileName = "stellar.moduleoptimizer.snapshot.json";
    private const string ConfigFileName = "stellar.moduleoptimizer.config.json";

    internal static void Write(string path, OptimizeRequest req)
    {
        using var stream = File.Create(path);
        using var w = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = false });
        w.WriteStartObject();
        w.WriteNumber("version", 1);
        w.WriteNumber("categoryMask", req.CategoryMask);
        w.WriteNumber("topN", req.TopN);
        w.WriteString("mode", req.Mode.ToString());
        w.WriteStartArray("targets");
        foreach (var id in req.TargetIds) w.WriteNumberValue(id);
        w.WriteEndArray();
        w.WriteStartObject("minSums");
        foreach (var kv in req.MinSums.OrderBy(kv => kv.Key)) w.WriteNumber(kv.Key.ToString(CultureInfo.InvariantCulture), kv.Value);
        w.WriteEndObject();
        w.WriteStartArray("seedUuids");
        foreach (var uuid in req.SeedUuids) w.WriteNumberValue(uuid);
        w.WriteEndArray();
        w.WriteStartArray("modules");
        foreach (var m in req.Modules)
        {
            w.WriteStartObject();
            w.WriteNumber("uuid", m.Uuid);
            w.WriteNumber("configId", m.ConfigId);
            w.WriteNumber("category", (int)m.Category);
            w.WriteStartArray("parts");
            foreach (var part in m.Parts)
            {
                w.WriteStartArray();
                w.WriteNumberValue(part.AttrId);
                w.WriteNumberValue(part.Value);
                w.WriteEndArray();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        w.WriteEndArray();
        w.WriteEndObject();
    }

    /// <summary>Reads a dump back into a request (Normal mode, no time limit).</summary>
    internal static OptimizeRequest Read(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        var root = doc.RootElement;
        var modules = new List<ModuleInfo>();
        foreach (var m in root.GetProperty("modules").EnumerateArray())
        {
            var parts = new List<ModulePart>();
            foreach (var part in m.GetProperty("parts").EnumerateArray())
            {
                var attr = part[0].GetInt32();
                parts.Add(new ModulePart(attr, $"attr{attr}", part[1].GetInt32()));
            }
            var uuid = m.GetProperty("uuid").GetInt64();
            modules.Add(new ModuleInfo(uuid, IntOr(m, "configId", 0), $"m{uuid}", 0,
                (ModuleCategory)m.GetProperty("category").GetInt32(), parts));
        }
        var minSums = new Dictionary<int, int>();
        foreach (var kv in root.GetProperty("minSums").EnumerateObject())
        {
            minSums[int.Parse(kv.Name, CultureInfo.InvariantCulture)] = kv.Value.GetInt32();
        }
        return new OptimizeRequest(
            modules,
            root.GetProperty("targets").EnumerateArray().Select(e => e.GetInt32()).ToArray(),
            root.GetProperty("categoryMask").GetInt32(),
            IntOr(root, "topN", 10),
            minSums,
            root.GetProperty("seedUuids").EnumerateArray().Select(e => e.GetInt64()).ToArray(),
            OptimizeMode.Normal,
            0);
    }

    /// <summary>
    /// Where the dump goes: next to the plugin config file (<c>stellar/plugins/</c>, one level above the plugin's own
    /// folder). Probes the plugin folder and two parents for the config file; falls back to the plugin folder's parent.
    /// </summary>
    internal static string DefaultPath(string? assemblyLocation)
    {
        var pluginDir = string.IsNullOrEmpty(assemblyLocation) ? null : Path.GetDirectoryName(assemblyLocation);
        var dir = pluginDir;
        for (var up = 0; up < 3 && !string.IsNullOrEmpty(dir); up++)
        {
            if (File.Exists(Path.Combine(dir, ConfigFileName))) return Path.Combine(dir, FileName);
            dir = Path.GetDirectoryName(dir);
        }
        var fallback = string.IsNullOrEmpty(pluginDir) ? null : Path.GetDirectoryName(pluginDir);
        return Path.Combine(fallback ?? pluginDir ?? AppContext.BaseDirectory, FileName);
    }

    private static int IntOr(JsonElement e, string name, int fallback)
        => e.TryGetProperty(name, out var v) ? v.GetInt32() : fallback;
}
