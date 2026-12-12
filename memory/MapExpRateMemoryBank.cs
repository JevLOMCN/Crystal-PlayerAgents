using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

public sealed class MapExpRateEntry
{
    public string MapFile { get; set; } = string.Empty;
    public MirClass Class { get; set; }
    public ushort Level { get; set; }
    public double ExpPerHour { get; set; }
    // Number of sessions averaged into ExpPerHour. Older files have 0 and are treated as 1.
    public int Samples { get; set; }
    public DateTime LastUpdatedUtc { get; set; }
}

public sealed class MapExpRateMemoryBank : MemoryBankBase<MapExpRateEntry>
{
    // Newer samples count more than old ones so the bank follows server rate changes.
    private const int MaxEffectiveSamples = 8;
    // How far (in levels) neighbouring data may be borrowed when there is no exact record.
    private const int NeighbourLevelRange = 2;

    private readonly Dictionary<(string, MirClass, ushort), MapExpRateEntry> _lookup = new();
    public MapExpRateMemoryBank(string path) : base(path, "Global\\MapExpRateMemoryBankMutex")
    {
        foreach (var e in _entries)
            _lookup[(e.MapFile, e.Class, e.Level)] = e;
    }

    protected override void OnLoaded()
    {
        _lookup.Clear();
        foreach (var e in _entries)
            _lookup[(e.MapFile, e.Class, e.Level)] = e;
    }

    /// <summary>Folds a new session's exp/hour into a running average instead of keeping only the best ever.</summary>
    public void AddRate(string mapFile, MirClass playerClass, ushort level, double expPerHour)
    {
        var normalized = Path.GetFileNameWithoutExtension(mapFile);
        var key = (normalized, playerClass, level);
        Transact(() =>
        {
            if (_lookup.TryGetValue(key, out var existing))
            {
                int n = Math.Min(Math.Max(existing.Samples, 1), MaxEffectiveSamples);
                existing.ExpPerHour = (existing.ExpPerHour * n + expPerHour) / (n + 1);
                existing.Samples = Math.Max(existing.Samples, 1) + 1;
                existing.LastUpdatedUtc = DateTime.UtcNow;
            }
            else
            {
                var entry = new MapExpRateEntry
                {
                    MapFile = normalized,
                    Class = playerClass,
                    Level = level,
                    ExpPerHour = expPerHour,
                    Samples = 1,
                    LastUpdatedUtc = DateTime.UtcNow
                };
                _entries.Add(entry);
                _lookup[key] = entry;
            }
            return true;
        });
    }

    /// <summary>
    /// Expected exp/hour per map for this class and level. Exact-level records win; when a map
    /// has none, records within a couple of levels are used so sparse data still helps.
    /// </summary>
    public Dictionary<string, double> GetRatesForLevel(MirClass playerClass, ushort level)
    {
        lock (_lock)
        {
            ReloadIfUpdated();
            var result = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in _entries
                .Where(e => e.Class == playerClass && e.ExpPerHour > 0 && Math.Abs(e.Level - level) <= NeighbourLevelRange)
                .GroupBy(e => e.MapFile))
            {
                var exact = group.FirstOrDefault(e => e.Level == level);
                if (exact != null)
                {
                    result[group.Key] = exact.ExpPerHour;
                    continue;
                }
                // Weight nearer levels higher; discount a little because it is borrowed data.
                double weightSum = 0, total = 0;
                foreach (var e in group)
                {
                    double w = 1.0 / (1 + Math.Abs(e.Level - level));
                    weightSum += w;
                    total += e.ExpPerHour * w;
                }
                result[group.Key] = total / weightSum * 0.9;
            }
            return result;
        }
    }

    public string? GetBestMapFile(MirClass playerClass, ushort level)
    {
        var rates = GetRatesForLevel(playerClass, level);
        var candidates = rates.OrderByDescending(kv => kv.Value).Take(3).Select(kv => kv.Key).ToList();
        if (candidates.Count == 0)
            return null;

        return candidates[Random.Shared.Next(candidates.Count)];
    }

    public bool HasRates(MirClass playerClass, ushort level)
    {
        lock (_lock)
        {
            ReloadIfUpdated();
            return _entries.Any(e => e.Class == playerClass && e.Level == level && e.ExpPerHour > 0);
        }
    }
}
