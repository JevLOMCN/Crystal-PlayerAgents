using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

public sealed class MonsterEntry
{
    public string Name { get; set; } = string.Empty;
    public int Damage { get; set; }
    public int RepulseAt { get; set; }
    public bool CanTame { get; set; }
    public int TameAttempts { get; set; }
    public List<string> SeenOnMaps { get; set; } = new();

    // Learned from the server at runtime so nothing is hardcoded to one database.
    public long ExpTotal { get; set; }
    public int ExpSamples { get; set; }
    public double AverageExp => ExpSamples > 0 ? (double)ExpTotal / ExpSamples : 0;
}

public sealed class MonsterMemoryBank : MemoryBankBase<MonsterEntry>
{
    private readonly Dictionary<string, MonsterEntry> _lookup = new();

    // Frequent observations (every kill / every hit taken, from every agent) are collected here and written
    // to disk in one go every few seconds, instead of rewriting the whole file for each one.
    private readonly object _pendingLock = new();
    private readonly Dictionary<string, (long Exp, int Samples)> _pendingExp = new();
    private readonly Dictionary<string, int> _pendingDamage = new();
    private readonly System.Threading.Timer _flushTimer;

    public MonsterMemoryBank(string path) : base(path, "Global\\MonsterMemoryBankMutex")
    {
        foreach (var e in _entries)
            _lookup[e.Name] = e;

        _flushTimer = new System.Threading.Timer(_ =>
        {
            try { FlushPending(); } catch { }
        }, null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
    }

    /// <summary>Writes buffered observations to the shared file.</summary>
    public void FlushPending()
    {
        Dictionary<string, (long Exp, int Samples)> exp;
        Dictionary<string, int> dmg;
        lock (_pendingLock)
        {
            if (_pendingExp.Count == 0 && _pendingDamage.Count == 0) return;
            exp = new(_pendingExp);
            dmg = new(_pendingDamage);
            _pendingExp.Clear();
            _pendingDamage.Clear();
        }

        bool ok = Transact(() =>
        {
            foreach (var (name, v) in exp)
            {
                var e = GetOrAdd(name);
                e.ExpTotal += v.Exp;
                e.ExpSamples += v.Samples;
                if (e.ExpSamples > 200)
                {
                    e.ExpTotal /= 2;
                    e.ExpSamples /= 2;
                }
            }
            foreach (var (name, d) in dmg)
            {
                var e = GetOrAdd(name);
                if (d > e.Damage) e.Damage = d;
            }
            return true;
        });

        if (!ok)
        {
            // Could not get the file lock in time: keep the data for the next flush.
            lock (_pendingLock)
            {
                foreach (var (name, v) in exp)
                {
                    _pendingExp.TryGetValue(name, out var cur);
                    _pendingExp[name] = (cur.Exp + v.Exp, cur.Samples + v.Samples);
                }
                foreach (var (name, d) in dmg)
                    if (!_pendingDamage.TryGetValue(name, out var cur) || d > cur)
                        _pendingDamage[name] = d;
            }
        }
    }

    private MonsterEntry GetOrAdd(string name)
    {
        if (!_lookup.TryGetValue(name, out var entry))
        {
            entry = new MonsterEntry { Name = name };
            _entries.Add(entry);
            _lookup[name] = entry;
        }
        return entry;
    }

    protected override void OnLoaded()
    {
        _lookup.Clear();
        foreach (var e in _entries)
            _lookup[e.Name] = e;
    }

    // Get-or-create the entry and apply a change inside one cross-process transaction.
    // The mutator returns true when it changed something.
    private void Update(string monsterName, Func<MonsterEntry, bool> mutate)
    {
        Transact(() =>
        {
            if (!_lookup.TryGetValue(monsterName, out var entry))
            {
                entry = new MonsterEntry { Name = monsterName };
                _entries.Add(entry);
                _lookup[monsterName] = entry;
                mutate(entry);
                return true;
            }
            return mutate(entry);
        });
    }

    public void AddSeenOnMap(string monsterName, string mapFile)
    {
        if (GameClient.IsTamedName(monsterName)) return;

        var normalizedMap = Path.GetFileNameWithoutExtension(mapFile);
        // Cheap pre-check so the common case (already known) does not touch the disk.
        lock (_lock)
        {
            ReloadIfUpdated();
            if (_lookup.TryGetValue(monsterName, out var existing) && existing.SeenOnMaps.Contains(normalizedMap))
                return;
        }

        Update(monsterName, e =>
        {
            if (e.SeenOnMaps.Contains(normalizedMap)) return false;
            e.SeenOnMaps.Add(normalizedMap);
            return true;
        });
    }

    public void RecordDamage(string monsterName, int damage)
    {
        if (GameClient.IsTamedName(monsterName)) return;
        if (GetDamage(monsterName) >= damage) return;

        lock (_pendingLock)
        {
            if (!_pendingDamage.TryGetValue(monsterName, out var cur) || damage > cur)
                _pendingDamage[monsterName] = damage;
        }
    }

    public int GetDamage(string monsterName)
    {
        if (GameClient.IsTamedName(monsterName)) return 0;

        int stored;
        lock (_lock)
        {
            ReloadIfUpdated();
            stored = _lookup.TryGetValue(monsterName, out var entry) ? entry.Damage : 0;
        }

        lock (_pendingLock)
        {
            // Not written to disk yet but already known, so every agent in this process can react to it.
            if (_pendingDamage.TryGetValue(monsterName, out var pending) && pending > stored)
                return pending;
        }
        return stored;
    }

    /// <summary>Records how much experience this monster actually gave (learned, never hardcoded).</summary>
    public void RecordExp(string monsterName, long exp)
    {
        if (GameClient.IsTamedName(monsterName) || exp <= 0) return;

        lock (_pendingLock)
        {
            _pendingExp.TryGetValue(monsterName, out var cur);
            _pendingExp[monsterName] = (cur.Exp + exp, cur.Samples + 1);
        }
    }

    public double GetAverageExp(string monsterName)
    {
        lock (_lock)
        {
            ReloadIfUpdated();
            return _lookup.TryGetValue(monsterName, out var entry) ? entry.AverageExp : 0;
        }
    }

    public void RecordRepulseAt(string monsterName, int level)
    {
        if (GameClient.IsTamedName(monsterName)) return;

        Update(monsterName, e =>
        {
            if (e.RepulseAt != 0 && level >= e.RepulseAt) return false;
            e.RepulseAt = level;
            return true;
        });
    }

    public int GetRepulseAt(string monsterName)
    {
        if (GameClient.IsTamedName(monsterName)) return 0;

        lock (_lock)
        {
            ReloadIfUpdated();
            return _lookup.TryGetValue(monsterName, out var entry) ? entry.RepulseAt : 0;
        }
    }

    public bool GetCanTame(string monsterName)
    {
        if (GameClient.IsTamedName(monsterName)) return false;

        lock (_lock)
        {
            ReloadIfUpdated();
            return _lookup.TryGetValue(monsterName, out var entry) && entry.CanTame;
        }
    }

    public void SetCanTame(string monsterName, bool canTame = true)
    {
        if (GameClient.IsTamedName(monsterName)) return;

        Update(monsterName, e =>
        {
            if (e.CanTame == canTame) return false;
            e.CanTame = canTame;
            return true;
        });
    }

    public MonsterEntry? GetStrongestTameable(int level)
    {
        lock (_lock)
        {
            ReloadIfUpdated();
            return _entries
                .Where(e => e.CanTame && e.RepulseAt > 0 && e.RepulseAt <= level)
                .OrderByDescending(e => e.Damage)
                .FirstOrDefault();
        }
    }

    public IEnumerable<string> GetMonsterMaps(string monsterName)
    {
        lock (_lock)
        {
            ReloadIfUpdated();
            return _lookup.TryGetValue(monsterName, out var entry)
                ? entry.SeenOnMaps.ToList()
                : Enumerable.Empty<string>();
        }
    }

    public int GetTameAttempts(string monsterName)
    {
        if (GameClient.IsTamedName(monsterName)) return 0;

        lock (_lock)
        {
            ReloadIfUpdated();
            return _lookup.TryGetValue(monsterName, out var entry) ? entry.TameAttempts : 0;
        }
    }

    public void IncrementTameAttempts(string monsterName)
    {
        if (GameClient.IsTamedName(monsterName)) return;

        Update(monsterName, e =>
        {
            e.TameAttempts++;
            return true;
        });
    }
}
