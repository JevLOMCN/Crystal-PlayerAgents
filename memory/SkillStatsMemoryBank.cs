using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// What the agents have measured about one skill against one monster for one class and level band.
/// Nothing here is hardcoded: every number is observed from the server at runtime, so the same
/// bot works unchanged on a database with different damage, MP costs or levels.
/// </summary>
public sealed class SkillStatEntry
{
    public MirClass Class { get; set; }
    public Spell Spell { get; set; }
    /// <summary>Monster name, or empty for stats not tied to a monster.</summary>
    public string Monster { get; set; } = string.Empty;
    /// <summary>Player level / LevelBandSize.</summary>
    public int LevelBand { get; set; }
    public long Uses { get; set; }
    /// <summary>Uses that landed at least one hit.</summary>
    public long Hits { get; set; }
    public long Damage { get; set; }
    public long MpSpent { get; set; }
    /// <summary>Total time (ms) between uses of this skill on the same fight, used to learn real cycle time.</summary>
    public long CycleMs { get; set; }
    public long CycleSamples { get; set; }
}

/// <summary>An in-memory batch of observations an agent flushes into the shared bank.</summary>
public sealed class SkillStatDelta
{
    public long Uses, Hits, Damage, MpSpent, CycleMs, CycleSamples;
}

public readonly record struct SkillScore(long Uses, double AvgDamage, double HitRate, double MpPerUse, double CycleMs, bool FromMonster);

public sealed class SkillStatsMemoryBank : MemoryBankBase<SkillStatEntry>
{
    public const int LevelBandSize = 5;
    // Uses needed before an agent trusts the numbers over trying the skill itself.
    public const int TrustedUses = 6;

    // Observations from every agent in this process are collected here and written to disk together
    // every few seconds, so many agents do not each rewrite the file.
    private readonly object _pendingLock = new();
    private readonly Dictionary<(MirClass Class, Spell Spell, string Monster, int Band), SkillStatDelta> _pending = new();
    private readonly System.Threading.Timer _flushTimer;

    public SkillStatsMemoryBank(string path) : base(path, "Global\\SkillStatsMemoryBankMutex")
    {
        _flushTimer = new System.Threading.Timer(_ =>
        {
            try { FlushPending(); } catch { }
        }, null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
    }

    public static int BandFor(int level) => Math.Max(0, level) / LevelBandSize;

    public void Merge(MirClass cls, IEnumerable<KeyValuePair<(Spell Spell, string Monster, int Band), SkillStatDelta>> deltas)
    {
        lock (_pendingLock)
        {
            foreach (var kv in deltas)
            {
                var key = (cls, kv.Key.Spell, kv.Key.Monster, kv.Key.Band);
                if (!_pending.TryGetValue(key, out var p))
                    _pending[key] = p = new SkillStatDelta();
                p.Uses += kv.Value.Uses;
                p.Hits += kv.Value.Hits;
                p.Damage += kv.Value.Damage;
                p.MpSpent += kv.Value.MpSpent;
                p.CycleMs += kv.Value.CycleMs;
                p.CycleSamples += kv.Value.CycleSamples;
            }
        }
    }

    /// <summary>Writes the buffered observations to the shared file.</summary>
    public void FlushPending()
    {
        List<KeyValuePair<(MirClass Class, Spell Spell, string Monster, int Band), SkillStatDelta>> batch;
        lock (_pendingLock)
        {
            if (_pending.Count == 0) return;
            batch = _pending.ToList();
            _pending.Clear();
        }

        if (!WriteBatch(batch))
        {
            // Could not get the file lock in time: keep the data for the next flush.
            Merge(batch);
        }
    }

    private void Merge(List<KeyValuePair<(MirClass Class, Spell Spell, string Monster, int Band), SkillStatDelta>> batch)
    {
        lock (_pendingLock)
        {
            foreach (var kv in batch)
            {
                if (!_pending.TryGetValue(kv.Key, out var p))
                    _pending[kv.Key] = p = new SkillStatDelta();
                p.Uses += kv.Value.Uses;
                p.Hits += kv.Value.Hits;
                p.Damage += kv.Value.Damage;
                p.MpSpent += kv.Value.MpSpent;
                p.CycleMs += kv.Value.CycleMs;
                p.CycleSamples += kv.Value.CycleSamples;
            }
        }
    }

    private bool WriteBatch(List<KeyValuePair<(MirClass Class, Spell Spell, string Monster, int Band), SkillStatDelta>> list)
    {
        if (list.Count == 0) return true;

        return Transact(() =>
        {
            foreach (var kv in list)
            {
                var (cls, spell, monster, band) = kv.Key;
                var d = kv.Value;
                var entry = _entries.FirstOrDefault(e => e.Class == cls && e.Spell == spell && e.LevelBand == band &&
                    string.Equals(e.Monster, monster, StringComparison.OrdinalIgnoreCase));
                if (entry == null)
                {
                    entry = new SkillStatEntry { Class = cls, Spell = spell, Monster = monster, LevelBand = band };
                    _entries.Add(entry);
                }
                entry.Uses += d.Uses;
                entry.Hits += d.Hits;
                entry.Damage += d.Damage;
                entry.MpSpent += d.MpSpent;
                entry.CycleMs += d.CycleMs;
                entry.CycleSamples += d.CycleSamples;

                // Keep totals bounded so the averages keep following the current server settings.
                if (entry.Uses > 5000)
                {
                    entry.Uses /= 2; entry.Hits /= 2; entry.Damage /= 2; entry.MpSpent /= 2;
                    entry.CycleMs /= 2; entry.CycleSamples /= 2;
                }
            }
            return true;
        });
    }

    /// <summary>
    /// Best available knowledge of how this skill performs for this class against this monster,
    /// borrowing from nearby levels and then from all monsters when the specific data is thin.
    /// </summary>
    // Query / TotalUses run for every candidate skill on every attack by every agent, so results are cached briefly.
    private const long CacheMs = 3000;
    private readonly Dictionary<(MirClass, Spell, string, int), (long Tick, SkillScore Score)> _queryCache = new();
    private readonly Dictionary<(MirClass, Spell), (long Tick, long Uses)> _usesCache = new();

    public SkillScore Query(MirClass cls, Spell spell, string monster, int level)
    {
        int band = BandFor(level);
        lock (_lock)
        {
            ReloadIfUpdated();

            long now = Environment.TickCount64;
            var cacheKey = (cls, spell, monster ?? string.Empty, band);
            if (_queryCache.TryGetValue(cacheKey, out var cached) && now - cached.Tick < CacheMs)
                return cached.Score;

            var result = QueryUncached(cls, spell, monster ?? string.Empty, band);
            _queryCache[cacheKey] = (now, result);
            return result;
        }
    }

    private SkillScore QueryUncached(MirClass cls, Spell spell, string monster, int band)
    {
        {
            var forSpell = _entries.Where(e => e.Class == cls && e.Spell == spell && Math.Abs(e.LevelBand - band) <= 1).ToList();
            if (forSpell.Count == 0)
                forSpell = _entries.Where(e => e.Class == cls && e.Spell == spell).ToList();

            var specific = forSpell.Where(e => string.Equals(e.Monster, monster, StringComparison.OrdinalIgnoreCase)).ToList();
            bool fromMonster = specific.Sum(e => e.Uses) >= TrustedUses;
            return Summarise(fromMonster ? specific : forSpell, fromMonster);
        }
    }

    private readonly Dictionary<(MirClass, string, int), (long Tick, long Uses)> _monsterUsesCache = new();

    /// <summary>Total attacks (any skill) by this class on this monster around this level: how much exposure we have to it.</summary>
    public long MonsterExposure(MirClass cls, string monster, int level)
    {
        int band = BandFor(level);
        lock (_lock)
        {
            ReloadIfUpdated();
            long now = Environment.TickCount64;
            var key = (cls, monster ?? string.Empty, band);
            if (_monsterUsesCache.TryGetValue(key, out var cached) && now - cached.Tick < CacheMs)
                return cached.Uses;
            long total = _entries
                .Where(e => e.Class == cls && Math.Abs(e.LevelBand - band) <= 1 &&
                            string.Equals(e.Monster, monster, StringComparison.OrdinalIgnoreCase))
                .Sum(e => e.Uses);
            _monsterUsesCache[key] = (now, total);
            return total;
        }
    }

    /// <summary>How many times any agent of this class has tried the skill, regardless of monster.</summary>
    public long TotalUses(MirClass cls, Spell spell)
    {
        long stored;
        lock (_lock)
        {
            ReloadIfUpdated();
            long now = Environment.TickCount64;
            if (_usesCache.TryGetValue((cls, spell), out var cached) && now - cached.Tick < CacheMs)
                stored = cached.Uses;
            else
            {
                stored = _entries.Where(e => e.Class == cls && e.Spell == spell).Sum(e => e.Uses);
                _usesCache[(cls, spell)] = (now, stored);
            }
        }

        // Include what this process has seen but not written to disk yet.
        long pending = 0;
        lock (_pendingLock)
        {
            foreach (var kv in _pending)
                if (kv.Key.Class == cls && kv.Key.Spell == spell)
                    pending += kv.Value.Uses;
        }
        return stored + pending;
    }

    private static SkillScore Summarise(List<SkillStatEntry> rows, bool fromMonster)
    {
        long uses = rows.Sum(e => e.Uses);
        if (uses == 0)
            return new SkillScore(0, 0, 0, 0, 0, fromMonster);

        long cycleSamples = rows.Sum(e => e.CycleSamples);
        return new SkillScore(
            uses,
            (double)rows.Sum(e => e.Damage) / uses,
            (double)rows.Sum(e => e.Hits) / uses,
            (double)rows.Sum(e => e.MpSpent) / uses,
            cycleSamples > 0 ? (double)rows.Sum(e => e.CycleMs) / cycleSamples : 0,
            fromMonster);
    }
}
