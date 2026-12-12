using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

public sealed class DeathEntry
{
    public string MapFile { get; set; } = string.Empty;
    public string Monster { get; set; } = string.Empty;
    public MirClass Class { get; set; }
    public int LevelBand { get; set; }
    public int Deaths { get; set; }
    public DateTime LastDeathUtc { get; set; }
}

/// <summary>
/// Shared record of where and to what agents die, so one agent's death warns every other agent.
/// Deaths fade over time (half-life below) so a fixed-up server or a stronger class is not
/// punished forever.
/// </summary>
public sealed class DeathMemoryBank : MemoryBankBase<DeathEntry>
{
    private static readonly TimeSpan HalfLife = TimeSpan.FromDays(3);

    public DeathMemoryBank(string path) : base(path, "Global\\DeathMemoryBankMutex")
    {
    }

    public void RecordDeath(string mapFile, string monster, MirClass cls, int level)
    {
        string map = Path.GetFileNameWithoutExtension(mapFile ?? string.Empty);
        string mon = monster ?? string.Empty;
        int band = SkillStatsMemoryBank.BandFor(level);
        Transact(() =>
        {
            var entry = _entries.FirstOrDefault(e => e.Class == cls && e.LevelBand == band &&
                string.Equals(e.MapFile, map, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(e.Monster, mon, StringComparison.OrdinalIgnoreCase));
            if (entry == null)
            {
                entry = new DeathEntry { MapFile = map, Monster = mon, Class = cls, LevelBand = band };
                _entries.Add(entry);
            }
            entry.Deaths++;
            entry.LastDeathUtc = DateTime.UtcNow;
            return true;
        });
    }

    private static double Weight(DeathEntry e)
    {
        double age = (DateTime.UtcNow - e.LastDeathUtc).TotalSeconds;
        return e.Deaths * Math.Pow(0.5, Math.Max(0, age) / HalfLife.TotalSeconds);
    }

    /// <summary>Decayed number of deaths to this monster by this class around this level (any class counts at half weight).</summary>
    // Asked for every monster on every AI tick, so answers are cached for a few seconds.
    private readonly Dictionary<(string, MirClass, int), (long Tick, double Score)> _monsterCache = new();

    public double MonsterDeathScore(string monster, MirClass cls, int level)
    {
        int band = SkillStatsMemoryBank.BandFor(level);
        lock (_lock)
        {
            ReloadIfUpdated();
            long now = Environment.TickCount64;
            var key = (monster ?? string.Empty, cls, band);
            if (_monsterCache.TryGetValue(key, out var cached) && now - cached.Tick < 3000)
                return cached.Score;
            var computed = ComputeMonsterDeathScore(monster ?? string.Empty, cls, band);
            _monsterCache[key] = (now, computed);
            return computed;
        }
    }

    private double ComputeMonsterDeathScore(string monster, MirClass cls, int band)
    {
        {
            double score = 0;
            foreach (var e in _entries)
            {
                if (!string.Equals(e.Monster, monster, StringComparison.OrdinalIgnoreCase)) continue;
                if (Math.Abs(e.LevelBand - band) > 1) continue;
                score += Weight(e) * (e.Class == cls ? 1.0 : 0.5);
            }
            return score;
        }
    }

    /// <summary>Decayed number of deaths on this map by this class around this level.</summary>
    public double MapDeathScore(string mapFile, MirClass cls, int level)
    {
        string map = Path.GetFileNameWithoutExtension(mapFile ?? string.Empty);
        int band = SkillStatsMemoryBank.BandFor(level);
        lock (_lock)
        {
            ReloadIfUpdated();
            double score = 0;
            foreach (var e in _entries)
            {
                if (!string.Equals(e.MapFile, map, StringComparison.OrdinalIgnoreCase)) continue;
                if (Math.Abs(e.LevelBand - band) > 1) continue;
                score += Weight(e) * (e.Class == cls ? 1.0 : 0.5);
            }
            return score;
        }
    }
}
