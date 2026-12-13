using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

/// <summary>
/// How many agents are on each map right now (all agents in this process). The map picker uses it so a thousand
/// bots do not all crowd the one map with the best average rate, where every kill is fought over.
/// </summary>
public static class MapPopulation
{
    private static readonly object Gate = new();
    private static Dictionary<string, int> _counts = new(StringComparer.OrdinalIgnoreCase);
    private static DateTime _updated = DateTime.MinValue;

    /// <summary>Roughly how many bots a map can feed before each extra one only takes kills from the others.</summary>
    public const int CrowdSoftLimit = 40;

    public static Dictionary<string, int> Snapshot()
    {
        lock (Gate)
        {
            if (DateTime.UtcNow - _updated > TimeSpan.FromSeconds(20))
            {
                var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var agent in TradeBroker.Snapshot())
                {
                    string? file = agent.CurrentMapFileName;
                    if (string.IsNullOrEmpty(file)) continue;
                    string map = Path.GetFileNameWithoutExtension(file);
                    counts[map] = counts.TryGetValue(map, out var c) ? c + 1 : 1;
                }
                _counts = counts;
                _updated = DateTime.UtcNow;
            }
            return _counts;
        }
    }

    public static int Count(string map) =>
        Snapshot().TryGetValue(Path.GetFileNameWithoutExtension(map), out var c) ? c : 0;

    /// <summary>Divides a map's score: 1 for an empty map, growing as it fills past the soft limit.</summary>
    public static double CrowdFactor(string map)
    {
        int crowd = Count(map);
        return 1.0 + Math.Max(0, crowd - CrowdSoftLimit) / (double)CrowdSoftLimit;
    }
}
