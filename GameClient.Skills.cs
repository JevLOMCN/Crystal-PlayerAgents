using System;
using System.Collections.Generic;
using System.Linq;
using Shared;
using S = ServerPackets;

/// <summary>
/// Skill bookkeeping and runtime learning. Everything the AIs know about skills comes from the
/// server (ClientMagic levels/costs/ranges/delays) or from what the agents observe while playing
/// (damage, MP use, cycle time, deaths, exp), so no database specific numbers are hardcoded.
/// </summary>
public sealed partial class GameClient
{
    private readonly SkillStatsMemoryBank? _skillStats;
    private readonly DeathMemoryBank? _deathMemory;

    public SkillStatsMemoryBank? SkillStats => _skillStats;
    public DeathMemoryBank? DeathMemory => _deathMemory;

    // ---- toggle / mode state reported by the server -------------------------------------------------
    private readonly Dictionary<Spell, bool> _toggleStates = new();

    public bool IsToggled(Spell spell) => _toggleStates.TryGetValue(spell, out var on) && on;

    private void SetToggleState(Spell spell, bool on) => _toggleStates[spell] = on;

    // ---- spell readiness ----------------------------------------------------------------------------
    public static long GlobalSpellDelayMs(Spell spell) => GetSpellTimeDelay(spell);

    public static int GetMagicCost(ClientMagic magic) => magic.BaseCost + magic.LevelCost * magic.Level;

    /// <summary>Learned spell, or null when the character does not know it.</summary>
    public ClientMagic? FindMagic(Spell spell) => _magics.FirstOrDefault(m => m.Spell == spell);

    /// <summary>True when the spell is known, off cooldown (global and per spell) and affordable.</summary>
    public bool IsSpellReady(Spell spell, bool checkMana = true)
    {
        var magic = FindMagic(spell);
        if (magic == null) return false;
        long now = GameClock.TickCount64;
        if (now < _spellTime) return false;
        if (now <= magic.CastTime + magic.Delay) return false;
        if (checkMana && GetMagicCost(magic) > _mp) return false;
        return true;
    }

    /// <summary>Seconds until the spell's own cooldown ends (0 when ready).</summary>
    public long SpellCooldownRemainingMs(Spell spell)
    {
        var magic = FindMagic(spell);
        if (magic == null) return long.MaxValue;
        long now = GameClock.TickCount64;
        return Math.Max(0, Math.Max(_spellTime - now, magic.CastTime + magic.Delay - now));
    }

    // ---- skill effectiveness learning ---------------------------------------------------------------
    private sealed class SkillUse
    {
        public Spell Spell;
        public string Monster = string.Empty;
        public int Mp;
        public long StartMs;
        public long Damage;
        public bool Hit;
    }

    private SkillUse? _currentUse;
    private readonly Dictionary<(Spell Spell, string Monster, int Band), SkillStatDelta> _skillDeltas = new();
    private long _lastSkillFlushMs;
    // Windows for matching one event to another (damage to a skill, exp to a kill). They are measured in game
    // time, but network and processing delays are real time, so at high GameSpeed they must not shrink below
    // about 1.5 real seconds or events arriving a few ms apart stop matching.
    private static long MatchWindowMs(long gameMs) => Math.Max(gameMs, (long)(1500 * GameClock.Speed));
    private static long SkillDamageWindowMs => MatchWindowMs(2500);
    private const long MaxCycleSampleMs = 5000;

    /// <summary>Name of the monster the AI is currently fighting; attached to skill statistics.</summary>
    public string SkillTargetName { get; set; } = string.Empty;

    /// <summary>Called by the AI each time it uses an attack skill (Spell.None for a plain attack).</summary>
    public void NoteSkillUse(Spell spell, int mpCost)
    {
        _activityAttacks++;
        if (_skillStats == null || _playerClass == null) return;

        long now = GameClock.TickCount64;
        CloseSkillUse(now);
        _currentUse = new SkillUse { Spell = spell, Monster = SkillTargetName ?? string.Empty, Mp = mpCost, StartMs = now };
    }

    private void CloseSkillUse(long nextStartMs)
    {
        var use = _currentUse;
        if (use == null) return;
        _currentUse = null;

        var key = (use.Spell, use.Monster, SkillStatsMemoryBank.BandFor(_level));
        if (!_skillDeltas.TryGetValue(key, out var d))
            _skillDeltas[key] = d = new SkillStatDelta();
        d.Uses++;
        if (use.Hit) d.Hits++;
        d.Damage += use.Damage;
        d.MpSpent += use.Mp;

        long gap = nextStartMs - use.StartMs;
        if (gap > 0 && gap <= MaxCycleSampleMs)
        {
            d.CycleMs += gap;
            d.CycleSamples++;
        }
    }

    private void NoteDamageIndicator(S.DamageIndicator di)
    {
        var use = _currentUse;
        if (use == null || di.ObjectID == _objectId) return;
        if (GameClock.TickCount64 - use.StartMs > SkillDamageWindowMs) return;
        if (!_trackedObjects.TryGetValue(di.ObjectID, out var obj) || obj.Type != ObjectType.Monster || obj.Tamed) return;
        if (di.Type == DamageType.Miss || di.Damage >= 0) return;

        long dealt = -(long)di.Damage; // long so int.MinValue cannot overflow
        // Hits at the very top of the int range are a clamped/overflowed value, not real damage; learning from
        // them would make a skill look billions of times stronger than it is.
        if (dealt >= int.MaxValue / 2) return;

        use.Damage += dealt;
        use.Hit = true;
    }

    /// <summary>Pushes the locally collected skill statistics into the shared bank.</summary>
    public void FlushSkillStats(bool force = false)
    {
        if (_skillStats == null || _playerClass == null) return;
        long now = GameClock.TickCount64;
        if (!force && now - _lastSkillFlushMs < 30000) return;
        _lastSkillFlushMs = now;

        if (_currentUse != null && now - _currentUse.StartMs > SkillDamageWindowMs)
            CloseSkillUse(long.MaxValue / 2);
        if (_skillDeltas.Count == 0) return;

        var batch = _skillDeltas.ToList();
        _skillDeltas.Clear();
        try
        {
            _skillStats.Merge(_playerClass.Value, batch);
        }
        catch (Exception ex)
        {
            Log($"Skill stats flush failed: {ex.Message}");
            foreach (var kv in batch) // keep the data for the next attempt
                _skillDeltas[kv.Key] = kv.Value;
        }
    }

    // ---- deaths and exp ----------------------------------------------------------------------------
    private string _lastDamagerName = string.Empty;
    private long _lastDamagerMs;
    private string _lastKilledMonster = string.Empty;
    private long _lastKillMs;

    private void NoteDamageTakenFrom(string name)
    {
        _lastDamagerName = name;
        _lastDamagerMs = GameClock.TickCount64;
    }

    private void NoteMyDeath()
    {
        _activityDeaths++;
        if (_deathMemory == null || _playerClass == null) return;
        string killer = GameClock.TickCount64 - _lastDamagerMs < 15000 ? _lastDamagerName : string.Empty;
        if (killer == "Unknown") killer = string.Empty;
        try
        {
            _deathMemory.RecordDeath(_currentMapFile, killer, _playerClass.Value, _level);
            Log($"Recorded death on {_currentMapFile} to '{killer}' for the other agents");
        }
        catch (Exception ex)
        {
            Log($"Death record failed: {ex.Message}");
        }
    }

    private void NoteMonsterKilled(TrackedObject monster)
    {
        if (string.IsNullOrEmpty(monster.Name) || monster.Tamed) return;
        _lastKilledMonster = monster.Name;
        _lastKillMs = GameClock.TickCount64;
        _activityKills++;
        MatchLateExp(monster.Name, engaged: true);
    }

    // A monster that died near us but was not ours; only used to explain where exp came from in the level log.
    private string _lastNearbyKilled = string.Empty;
    private long _lastNearbyKillMs;

    // Exp that arrived before we knew which monster died (the exp packet can come before the death packet).
    private long _unmatchedExp;
    private long _unmatchedExpTick;

    private void NoteNearbyMonsterKilled(TrackedObject monster)
    {
        if (string.IsNullOrEmpty(monster.Name) || monster.Tamed) return;
        if (Functions.MaxDistance(_currentLocation, monster.Location) > 12) return;
        _lastNearbyKilled = monster.Name;
        _lastNearbyKillMs = GameClock.TickCount64;
        MatchLateExp(monster.Name, engaged: false);
    }

    // The monster died just after its exp arrived: credit that exp to it now.
    private void MatchLateExp(string monsterName, bool engaged)
    {
        // The exp that levelled us arrived before the death packet: credit the pending level-up first.
        if (MatchLateExpToPendingLevel(monsterName))
        {
            if (engaged) _lastKilledMonster = string.Empty;
            return;
        }

        if (_unmatchedExp <= 0 || GameClock.TickCount64 - _unmatchedExpTick > MatchWindowMs(3000)) return;
        long amount = _unmatchedExp;
        _unmatchedExp = 0;

        // Only the monster/map breakdown is added; the total was already counted when the exp arrived.
        _levelMonsterExp.TryGetValue(monsterName, out var cur);
        _levelMonsterExp[monsterName] = (cur.Count + 1, cur.Exp + amount);
        _levelKills++;
        TotalKills++;
        _levelKillExp += amount;
        string map = Path.GetFileNameWithoutExtension(_currentMapFile ?? string.Empty);
        _levelMapExp.TryGetValue(map, out var mapExp);
        _levelMapExp[map] = mapExp + amount;
        if (GameClock.TickCount64 - _lastExpTick <= MatchWindowMs(3000) && string.IsNullOrEmpty(_lastExpMonster))
            _lastExpMonster = monsterName;

        if (engaged)
        {
            _lastKilledMonster = string.Empty;
            try { _monsterMemory.RecordExp(monsterName, amount); } catch { }
        }
    }

    private void NoteExpGained(long amount)
    {
        long now = GameClock.TickCount64;
        string name = string.Empty;
        bool engaged = false;

        if (!string.IsNullOrEmpty(_lastKilledMonster) && now - _lastKillMs <= MatchWindowMs(3000))
        {
            name = _lastKilledMonster;
            engaged = true;
            _lastKilledMonster = string.Empty; // one exp packet per kill
        }
        else if (!string.IsNullOrEmpty(_lastNearbyKilled) && now - _lastNearbyKillMs <= MatchWindowMs(3000))
        {
            name = _lastNearbyKilled;
            _lastNearbyKilled = string.Empty;
        }

        if (string.IsNullOrEmpty(name))
        {
            // No death seen yet: remember it in case the death packet arrives right after.
            _unmatchedExp = amount;
            _unmatchedExpTick = now;
        }

        NoteLevelLogExp(name, amount);

        if (!engaged) return;
        try
        {
            _monsterMemory.RecordExp(name, amount);
        }
        catch (Exception ex)
        {
            Log($"Exp record failed: {ex.Message}");
        }
    }

    // ---- activity log: where does each agent's time go? ----------------------------------------------
    private readonly Dictionary<string, double> _activitySeconds = new();
    private string _activityCategory = "starting";
    private DateTime _activitySince = GameClock.UtcNow;
    private long _activityWindowStartReal = System.Diagnostics.Stopwatch.GetTimestamp();
    private DateTime _activityWindowStartGame = GameClock.UtcNow;
    private int _activityKills, _activityDeaths, _activityAttacks;
    private const double ActivityWindowRealSeconds = 300;

    // "attacking Scarecrow" and "attacking Hen" are the same activity, so only the first word is kept.
    private static string ActivityCategory(string action)
    {
        if (string.IsNullOrWhiteSpace(action)) return "none";
        int space = action.IndexOf(' ');
        return (space < 0 ? action : action.Substring(0, space)).ToLowerInvariant();
    }

    private void NoteActionChange(string newAction)
    {
        var now = GameClock.UtcNow;
        string next = ActivityCategory(newAction);
        if (next == _activityCategory) return;

        lock (_activitySeconds)
        {
            _activitySeconds.TryGetValue(_activityCategory, out var s);
            _activitySeconds[_activityCategory] = s + (now - _activitySince).TotalSeconds;
            _activityCategory = next;
            _activitySince = now;
        }
    }

    /// <summary>Writes the activity line once enough real time has passed (called from the maintenance loop).</summary>
    private void FlushActivityLog()
    {
        double realElapsed = (System.Diagnostics.Stopwatch.GetTimestamp() - _activityWindowStartReal)
            / (double)System.Diagnostics.Stopwatch.Frequency;
        if (realElapsed < ActivityWindowRealSeconds || _playerClass == null) return;

        string timeSpent;
        double windowGame;
        lock (_activitySeconds)
        {
            var now = GameClock.UtcNow;
            _activitySeconds.TryGetValue(_activityCategory, out var s);
            _activitySeconds[_activityCategory] = s + (now - _activitySince).TotalSeconds;
            _activitySince = now;

            windowGame = (now - _activityWindowStartGame).TotalSeconds;
            double total = Math.Max(1, _activitySeconds.Values.Sum());
            timeSpent = string.Join("; ", _activitySeconds
                .OrderByDescending(kv => kv.Value).Take(8)
                .Select(kv => $"{kv.Key}={kv.Value / total * 100:0}%"));
            _activitySeconds.Clear();
        }

        string line = string.Join(",",
            DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"),
            LevelLog.Escape(PlayerName),
            _playerClass.Value,
            _level,
            LevelLog.Escape(Path.GetFileNameWithoutExtension(_currentMapFile ?? string.Empty)),
            windowGame.ToString("0"),
            _activityKills,
            _activityDeaths,
            _activityAttacks,
            LevelLog.Escape(timeSpent));
        ActivityLog.Write(line);

        _activityWindowStartReal = System.Diagnostics.Stopwatch.GetTimestamp();
        _activityWindowStartGame = GameClock.UtcNow;
        _activityKills = _activityDeaths = _activityAttacks = 0;
    }

    // ---- level-up log -------------------------------------------------------------------------------
    private readonly Dictionary<string, (int Count, long Exp)> _levelMonsterExp = new();
    private readonly Dictionary<string, long> _levelMapExp = new();
    private int _levelKills;

    /// <summary>Kills since login (unlike the per-level count, never reset).</summary>
    public int TotalKills { get; private set; }
    private long _levelKillExp;
    private string _lastExpMonster = string.Empty;
    private long _lastExpAmount;
    private long _lastExpTick;
    private DateTime _levelStartGame;
    private long _levelStartRealTimestamp;
    private bool _levelPartial = true;
    private bool _levelTracking;

    /// <summary>Starts timing the current level (called once when the character enters the game).</summary>
    private void InitLevelTracking()
    {
        if (_levelTracking) return;
        _levelTracking = true;
        _levelStartGame = GameClock.UtcNow;
        _levelStartRealTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        _levelPartial = true; // we did not see how this level began, so its first duration is only "since login"
    }

    // Exp the server says the current level needs, and every exp packet received this level (kills or not).
    private long _maxExperience;
    private long _levelExpAll;

    private void NoteLevelLogExp(string monster, long amount)
    {
        _levelExpAll += amount;
        _lastExpMonster = monster;
        _lastExpAmount = amount;
        _lastExpTick = GameClock.TickCount64;

        if (string.IsNullOrEmpty(monster)) return;

        _levelMonsterExp.TryGetValue(monster, out var cur);
        _levelMonsterExp[monster] = (cur.Count + 1, cur.Exp + amount);
        _levelKills++;
        TotalKills++;
        _levelKillExp += amount;

        string map = Path.GetFileNameWithoutExtension(_currentMapFile ?? string.Empty);
        _levelMapExp.TryGetValue(map, out var mapExp);
        _levelMapExp[map] = mapExp + amount;
    }

    // A level-up waiting a moment before it is written, so a death packet that arrives just after the exp
    // packet can still be matched to it.
    private sealed class LevelSnapshot
    {
        public DateTime TimeUtc = DateTime.UtcNow;
        public string Character = string.Empty, Class = string.Empty, Map = string.Empty;
        public int FromLevel, ToLevel, X, Y;
        public string LevelingMonster = string.Empty;
        public bool RecentExp;
        public long LevelingExp, UnmatchedExp;
        public double GameSeconds, RealSeconds;
        public int Kills;
        public long KillExp, ExpAll, ExpNeeded;
        public bool Grouped, Partial;
        public Dictionary<string, (int Count, long Exp)> Monsters = new();
        public Dictionary<string, long> Maps = new();
    }

    private LevelSnapshot? _pendingLevel;

    /// <summary>Records the level-up that just happened (written to the CSV shortly after) and starts timing the next level.</summary>
    private void NoteLevelUp(int fromLevel, int toLevel)
    {
        if (toLevel <= fromLevel) return;
        InitLevelTracking();

        // A previous level-up that is still waiting (several levels in a row): write it now.
        FinishPendingLevel();

        try
        {
            bool recentExp = GameClock.TickCount64 - _lastExpTick <= MatchWindowMs(3000);
            var snap = new LevelSnapshot
            {
                Character = PlayerName,
                Class = _playerClass?.ToString() ?? string.Empty,
                Map = Path.GetFileNameWithoutExtension(_currentMapFile ?? string.Empty),
                FromLevel = fromLevel,
                ToLevel = toLevel,
                X = _currentLocation.X,
                Y = _currentLocation.Y,
                RecentExp = recentExp,
                LevelingMonster = recentExp ? _lastExpMonster : string.Empty,
                LevelingExp = recentExp ? _lastExpAmount : 0,
                // exp that arrived but whose monster has not been seen to die yet
                UnmatchedExp = recentExp && string.IsNullOrEmpty(_lastExpMonster) ? _unmatchedExp : 0,
                GameSeconds = (GameClock.UtcNow - _levelStartGame).TotalSeconds,
                RealSeconds = (System.Diagnostics.Stopwatch.GetTimestamp() - _levelStartRealTimestamp)
                    / (double)System.Diagnostics.Stopwatch.Frequency,
                Kills = _levelKills,
                KillExp = _levelKillExp,
                ExpAll = _levelExpAll,
                ExpNeeded = _maxExperience,
                Grouped = IsGrouped,
                Partial = _levelPartial,
                Monsters = new Dictionary<string, (int Count, long Exp)>(_levelMonsterExp),
                Maps = new Dictionary<string, long>(_levelMapExp)
            };
            if (snap.UnmatchedExp > 0)
                _unmatchedExp = 0; // now belongs to this level-up, not the next level

            _pendingLevel = snap;
            // Give a late death packet a moment (real time) to arrive, then write the line.
            _ = Task.Run(async () =>
            {
                await Task.Delay(500);
                if (ReferenceEquals(_pendingLevel, snap))
                    FinishPendingLevel();
            });
        }
        catch (Exception ex)
        {
            Log($"Level log failed: {ex.Message}");
        }

        _levelMonsterExp.Clear();
        _levelMapExp.Clear();
        _levelKills = 0;
        _levelKillExp = 0;
        _levelExpAll = 0;
        _levelStartGame = GameClock.UtcNow;
        _levelStartRealTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        _levelPartial = false;
    }

    // A monster died right after the exp that levelled us: credit that level-up with it.
    private bool MatchLateExpToPendingLevel(string monsterName)
    {
        var snap = _pendingLevel;
        if (snap == null || snap.UnmatchedExp <= 0) return false;

        long amount = snap.UnmatchedExp;
        snap.UnmatchedExp = 0;
        snap.LevelingMonster = monsterName;
        snap.Monsters.TryGetValue(monsterName, out var cur);
        snap.Monsters[monsterName] = (cur.Count + 1, cur.Exp + amount);
        snap.Kills++;
        snap.KillExp += amount;
        snap.Maps.TryGetValue(snap.Map, out var mapExp);
        snap.Maps[snap.Map] = mapExp + amount;
        return true;
    }

    private void FinishPendingLevel()
    {
        var snap = Interlocked.Exchange(ref _pendingLevel, null);
        if (snap == null) return;

        try
        {
            string levelling = !string.IsNullOrEmpty(snap.LevelingMonster) ? snap.LevelingMonster
                : snap.RecentExp ? "(exp from something other than a kill)" : "(unknown)";

            string topMonsters = string.Join("; ", snap.Monsters
                .OrderByDescending(kv => kv.Value.Exp).Take(5)
                .Select(kv => $"{kv.Key} x{kv.Value.Count} = {kv.Value.Exp}"));
            string topMaps = string.Join("; ", snap.Maps
                .OrderByDescending(kv => kv.Value).Take(3)
                .Select(kv => $"{kv.Key} = {kv.Value}"));

            string line = string.Join(",",
                snap.TimeUtc.ToString("yyyy-MM-dd HH:mm:ss"),
                LevelLog.Escape(snap.Character),
                snap.Class,
                snap.FromLevel,
                snap.ToLevel,
                LevelLog.Escape(snap.Map),
                snap.X,
                snap.Y,
                LevelLog.Escape(levelling),
                snap.LevelingExp,
                snap.GameSeconds.ToString("0"),
                snap.RealSeconds.ToString("0"),
                snap.Kills,
                snap.KillExp,
                snap.ExpAll,
                snap.ExpNeeded,
                snap.Grouped ? "true" : "false",
                LevelLog.Escape(topMonsters),
                LevelLog.Escape(topMaps),
                snap.Partial ? "yes" : "no",
                GameClock.Speed.ToString("0.##"));

            LevelLog.Write(line);
        }
        catch (Exception ex)
        {
            Log($"Level log failed: {ex.Message}");
        }
    }
    /// <summary>How dangerous this monster has proven for agents like us (deaths, decayed).</summary>
    public double MonsterDeathScore(string monsterName)
        => _deathMemory != null && _playerClass != null
            ? _deathMemory.MonsterDeathScore(monsterName, _playerClass.Value, _level) : 0;

    public double MapDeathScore(string mapFile)
        => _deathMemory != null && _playerClass != null
            ? _deathMemory.MapDeathScore(mapFile, _playerClass.Value, _level) : 0;
}
