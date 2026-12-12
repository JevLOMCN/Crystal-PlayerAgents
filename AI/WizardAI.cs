using Shared;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.IO;
using PlayerAgents.Map;

public sealed class WizardAI : BaseAI
{
    private DateTime _nextSpellTime = DateTime.MinValue;
    private Point? _cachedCastSpot;
    private DateTime _nextCastSpotCheck = DateTime.MinValue;
    private bool _taming;
    private string? _tameMonster;
    private int _tamedCount;
    private int _tameLimit;
    private readonly HashSet<uint> _pendingTames = new();
    private bool _petsResting;

    protected override bool ShouldIgnoreDistantTarget(TrackedObject target, int distance)
    {
        if (target.AI == 3)
            return distance > 20;

        var plan = GetRangedPlan();
        bool longRange = plan != null && plan.Value.Range > 0 && !plan.Value.RequiresLine;
        return distance > 20 && !longRange;
    }

    public WizardAI(GameClient client) : base(client)
    {
        client.MonsterColourChanged += OnMonsterColourChanged;
        client.MonsterNameChanged += OnMonsterNameChanged;
    }

    protected override double HpPotionWeightFraction => 0.10;
    protected override double MpPotionWeightFraction => 0.50;
    protected override Stat[] OffensiveStats { get; } = new[]
        { Stat.MinMC, Stat.MaxMC };
    protected override Stat[] DefensiveStats { get; } = new[]
        { Stat.MinMAC, Stat.MaxMAC };

    /// <summary>With a ranged attack spell and some mana, a wizard kites instead of trading blows, so melee-sized hits matter much less.</summary>
    protected override bool CanFightFromRange
        => MpPercent >= 15 &&
           SingleTargetSpells.Concat(GroundAoeSpells).Concat(LineSpells).Any(s => Client.HasMagic(s));

    protected override IEnumerable<Spell> GetAttackSpells()
    {
        foreach (var s in SingleTargetSpells) yield return s;
        foreach (var s in GroundAoeSpells) yield return s;
        foreach (var s in SelfAoeSpells) yield return s;
        foreach (var s in LineSpells) yield return s;
    }

    private bool StartTamingRun()
    {
        var entry = Client.MonsterMemory.GetStrongestTameable(Client.Level);
        if (entry == null) return false;
        var electric = Client.Magics.FirstOrDefault(m => m.Spell == Spell.ElectricShock);
        if (electric == null) return false;
        _tameLimit = electric.Level + (Globals.MaxPets - 3);
        if (_tameLimit <= 0) return false;
        _taming = true;
        _tameMonster = entry.Name;
        _tamedCount = 0;
        _pendingTames.Clear();
        return true;
    }

    private string? GetClosestTameMap()
    {
        if (_tameMonster == null) return null;
        string? best = null;
        int bestLen = int.MaxValue;
        foreach (var map in Client.MonsterMemory.GetMonsterMaps(_tameMonster))
        {
            var path = MovementHelper.FindTravelPath(Client, Path.Combine(MapManager.MapDirectory, map + ".map"));
            if (path == null) continue;
            if (path.Count < bestLen)
            {
                best = map;
                bestLen = path.Count;
            }
        }
        return best;
    }

    private async Task<bool> TravelToTameMapAsync()
    {
        var map = GetClosestTameMap();
        if (map == null) return false;
        SetBestMap(map);
        var dest = Path.Combine(MapManager.MapDirectory, map + ".map");
        return await TravelToMapAsync(dest);
    }

    protected override async Task<bool> OnBeginTravelToBestMapAsync()
    {
        if (_taming)
        {
            if (!await TravelToTameMapAsync())
            {
                _taming = false;
                _tameMonster = null;
            }
            return false;
        }

        bool hasTames = Client.TrackedObjects.Values.Any(o => o.Type == ObjectType.Monster && o.Tamed);
        if (!hasTames && Random.Next(20) == 0 && StartTamingRun())
        {
            if (await TravelToTameMapAsync())
                return false;
            _taming = false;
            _tameMonster = null;
        }
        return true;
    }

    protected override void OnTameCommand()
    {
        bool hasTames = Client.TrackedObjects.Values.Any(o => o.Type == ObjectType.Monster && o.Tamed);
        if (hasTames) return;

        if (!StartTamingRun()) return;

        _ = Task.Run(async () =>
        {
            if (!await TravelToTameMapAsync())
            {
                _taming = false;
                _tameMonster = null;
            }
        });
    }

    protected override string GetMonsterTargetAction(TrackedObject monster)
    {
        if (_taming && _tameMonster != null &&
            string.Equals(monster.Name, _tameMonster, StringComparison.OrdinalIgnoreCase))
            return "taming...";
        return base.GetMonsterTargetAction(monster);
    }


    protected override async Task AttackMonsterAsync(TrackedObject monster, Point current)
    {
        if (monster.Dead || monster.Hidden) return;

        if (_taming && _tameMonster != null && _tamedCount < _tameLimit &&
            string.Equals(monster.Name, _tameMonster, StringComparison.OrdinalIgnoreCase))
        {
            var eshock = Client.Magics.FirstOrDefault(m => m.Spell == Spell.ElectricShock);
            if (eshock != null)
            {
                await TryTameAsync(monster);
            }
            return;
        }

        var map = Client.CurrentMap;

        var electric = Client.Magics.FirstOrDefault(m => m.Spell == Spell.ElectricShock);
        if (electric != null && !_taming)
        {
            int repulseAt = Client.MonsterMemory.GetRepulseAt(monster.Name);
            if (repulseAt != 0 && Client.Level >= repulseAt && !Client.MonsterMemory.GetCanTame(monster.Name))
            {
                int attempts = Client.MonsterMemory.GetTameAttempts(monster.Name);

                bool canAttempt = true;
                if (attempts % 20 == 0 && attempts > 0)
                {
                    int chance = attempts / 20;
                    canAttempt = Random.Next(chance) == 0;
                }

                if (canAttempt)
                {
                    var name = monster.Name;
                    await TryTameAsync(monster);
                    Client.MonsterMemory.IncrementTameAttempts(name);
                    return;
                }
            }
        }

        if (monster.AI == 3)
        {
            await base.AttackMonsterAsync(monster, current);
            return;
        }

        if (map == null)
        {
            await base.AttackMonsterAsync(monster, current);
            return;
        }

        int dist = Functions.MaxDistance(current, monster.Location);

        // Defensive buffs first, then panic escapes, then the learned best attack.
        if (await MaintainBuffsAsync(monster, current)) return;
        if (await TryEscapeAsync(map, current)) return;

        var options = new List<SkillOption?>();
        if (GameClock.UtcNow >= _nextSpellTime)
            AddWizardOptions(map, current, monster, dist, options);
        if (dist <= 1)
            options.Add(PlainAttackOption(current, monster));

        if (await UseBestAttackAsync(monster, options))
        {
            _nextSpellTime = GameClock.UtcNow + TimeSpan.FromMilliseconds(AttackDelay);
            return;
        }

        // Nothing castable right now.
        if (dist > 1 && GetRangedPlan() != null)
        {
            // Still have mana for spells, they are just on cooldown: wait instead of swinging a staff at range.
            await GameClock.Delay(100);
            return;
        }
        await PlainAttackOption(current, monster).Execute();
    }

    // ------------------------------------------------------------------------------------------------
    // Spell groups. Only the targeting geometry (which spells need a target, a ground point, a facing or
    // are self centred) is encoded here, taken from the server's spell handlers. Level requirements, MP
    // cost, range and cooldown always come from the server supplied ClientMagic.
    // ------------------------------------------------------------------------------------------------

    /// <summary>Cast on a monster by id (server HumanObject.Magic: Fireball/ThunderBolt/Vampirism/FlameDisruptor...).</summary>
    private static readonly Spell[] SingleTargetSpells =
    {
        Spell.FireBall, Spell.GreatFireBall, Spell.ThunderBolt, Spell.FrostCrunch,
        Spell.FlameDisruptor, Spell.Vampirism, Spell.FireBounce, Spell.MeteorShower
    };

    /// <summary>Cast at a ground location (server uses the sent location when the target is not locked).</summary>
    private static readonly Spell[] GroundAoeSpells =
    {
        Spell.FireBang, Spell.IceStorm, Spell.FireWall, Spell.Blizzard, Spell.MeteorStrike
    };

    /// <summary>Centred on the caster (server ThunderStorm handler, 5x5 around CurrentLocation).</summary>
    private static readonly Spell[] SelfAoeSpells = { Spell.ThunderStorm, Spell.FlameField };

    /// <summary>Fire along the facing direction (server uses the sent Direction, not the target).</summary>
    private static readonly Spell[] LineSpells = { Spell.HellFire, Spell.Lightning, Spell.IceThrust };

    /// <summary>Only used when the magic reports no range at all.</summary>
    private const int FallbackCastRange = 7;

    private DateTime _nextEscapeTry = DateTime.MinValue;

    private static int RangeOf(ClientMagic magic) => magic.Range > 0 ? magic.Range : FallbackCastRange;

    private static bool NeedsLine(Spell spell)
        => CanFlySpells.List.Contains(spell) || spell == Spell.FireBounce || spell == Spell.MeteorShower;

    private static bool IsLiveEnemy(TrackedObject o)
        => o.Type == ObjectType.Monster && !o.Dead && !o.Hidden && !o.Tamed && o.AI != 3 && !string.IsNullOrEmpty(o.Name);

    /// <summary>Best range/line requirement among the single target spells we can afford right now. Null if none.</summary>
    private (int Range, bool RequiresLine)? GetRangedPlan()
    {
        bool found = false;
        int bestRange = 0;
        bool bestLine = true;
        foreach (var spell in SingleTargetSpells)
        {
            var magic = GetMagic(spell);
            if (magic == null || GameClient.GetMagicCost(magic) > Client.MP) continue;
            int range = RangeOf(magic);
            bool line = NeedsLine(spell);
            if (!found || range > bestRange || (range == bestRange && !line && bestLine))
            {
                found = true;
                bestRange = range;
                bestLine = line;
            }
        }
        if (!found) return null;
        return (bestRange, bestLine);
    }

    private void AddWizardOptions(MapData map, Point current, TrackedObject monster, int dist, List<SkillOption?> options)
    {
        bool lineOk = CanCast(map, current, monster.Location);
        var dir = Functions.DirectionFromPoint(current, monster.Location);

        // Single target spells.
        foreach (var spell in SingleTargetSpells)
        {
            var magic = GetMagic(spell);
            if (magic == null || dist > RangeOf(magic)) continue;
            if (NeedsLine(spell) && !lineOk) continue;
            options.Add(CastOption(spell, monster, current));
        }

        // Ground AoE: worth it when it would catch at least two monsters around the target.
        foreach (var spell in GroundAoeSpells)
        {
            var magic = GetMagic(spell);
            if (magic == null || dist > RangeOf(magic)) continue;
            int radius = spell == Spell.Blizzard || spell == Spell.MeteorStrike ? 2 : 1;
            if (CountMonstersNear(monster.Location, radius) < 2) continue;
            options.Add(CastOption(spell, monster, current, monster.Location));
        }

        // Self centred AoE: only when we are actually in the middle of a crowd.
        if (dist <= 2 && CountMonstersNear(current, 2) >= 2)
        {
            foreach (var spell in SelfAoeSpells)
            {
                if (GetMagic(spell) == null) continue;
                options.Add(CastOption(spell, monster, current, current, selfTarget: true));
            }
        }

        // Line spells.
        if (GetMagic(Spell.HellFire) != null && dist <= HellFireLength && lineOk)
        {
            var (hit, others) = ScanLine(map, current, dir, HellFireLength, monster, true);
            if (hit && others >= 1)
                options.Add(CastOption(Spell.HellFire, monster, current, current));
        }
        if (GetMagic(Spell.Lightning) != null && dist <= LightningLength)
        {
            var (hit, others) = ScanLine(map, current, dir, LightningLength, monster, false);
            if (hit && others >= 1)
                options.Add(CastOption(Spell.Lightning, monster, current, current));
        }
        if (GetMagic(Spell.IceThrust) != null && dist <= 4)
        {
            bool covers = false;
            foreach (var p in IceThrustPoints(current, dir))
            {
                if (p == monster.Location) { covers = true; break; }
            }
            if (covers)
                options.Add(CastOption(Spell.IceThrust, monster, current, current));
        }
    }

    // Server geometry: HellFire travels 4 cells (Map.cs HellFire), Lightning 6 cells.
    private const int HellFireLength = 4;
    private const int LightningLength = 6;

    private (bool TargetHit, int Others) ScanLine(MapData map, Point current, MirDirection dir, int length, TrackedObject monster, bool stopAtWall)
    {
        bool hit = false;
        int others = 0;
        var enemies = Client.TrackedObjects.Values.Where(IsLiveEnemy).ToList();
        var p = current;
        for (int i = 1; i <= length; i++)
        {
            p = Functions.PointMove(p, dir, 1);
            if (p.X < 0 || p.Y < 0 || p.X >= map.Width || p.Y >= map.Height) break;
            if (stopAtWall && !map.IsWalkable(p.X, p.Y)) break;

            foreach (var o in enemies)
            {
                if (o.Location != p) continue;
                if (o.Id == monster.Id) hit = true;
                else others++;
                break;
            }
        }
        return (hit, others);
    }

    /// <summary>Cells covered by IceThrust: three columns, three rows deep, starting in front of the caster (Map.cs IceThrust).</summary>
    private static IEnumerable<Point> IceThrustPoints(Point current, MirDirection dir)
    {
        var start = Functions.PointMove(current, dir, 1);
        var starts = new[]
        {
            Functions.PointMove(start, Functions.PreviousDir(dir), 1),
            Functions.PointMove(start, dir, 1),
            Functions.PointMove(start, Functions.NextDir(dir), 1)
        };
        foreach (var s in starts)
        {
            for (int j = 0; j < 3; j++)
                yield return Functions.PointMove(s, dir, j);
        }
    }

    /// <summary>MagicShield when hurt or facing something dangerous, MagicBooster when mana is plentiful.</summary>
    private async Task<bool> MaintainBuffsAsync(TrackedObject monster, Point current)
    {
        int nearby = CountMonstersNear(current, 3);
        if (nearby > 0)
        {
            bool dangerous = Client.MonsterDeathScore(monster.Name) > 0 || nearby >= 2;
            bool hurt = HpPercent < 75;
            if (await TryCastSelfAsync(Spell.MagicShield,
                    () => !Client.HasBuff(BuffType.MagicShield) && (hurt || dangerous), 0, 4))
                return true;
        }

        if (await TryCastSelfAsync(Spell.MagicBooster,
                () => !Client.HasBuff(BuffType.MagicBooster), 70, 10))
            return true;

        // Mirroring (clone) is intentionally not used: the clone is a pet that the agent cannot manage
        // and it costs a global spell delay for little benefit. TurnUndead is skipped as well because the
        // client has no way to tell whether a monster is undead.
        return false;
    }

    /// <summary>Teleports away from adjacent monsters when HP is low. Repulsion is handled by the kiting logic.</summary>
    private async Task<bool> TryEscapeAsync(MapData map, Point current)
    {
        if (HpPercent >= 35) return false;
        if (GameClock.UtcNow < _nextEscapeTry) return false;
        if (CountMonstersNear(current, 1) == 0) return false;

        var spells = new List<Spell> { Spell.Blink, Spell.StormEscape };
        if (HpPercent < 20) spells.Add(Spell.Teleport); // Teleport sends us to the bind area, last resort.

        foreach (var spell in spells)
        {
            var magic = GetMagic(spell);
            if (magic == null || !Client.IsSpellReady(spell)) continue;

            Point target = current;
            if (spell != Spell.Teleport)
            {
                var spot = PickEscapePoint(map, current, RangeOf(magic));
                if (spot == null) continue;
                target = spot.Value;
            }

            _nextEscapeTry = GameClock.UtcNow.AddSeconds(3);
            await Client.CastMagicAsync(spell, Functions.DirectionFromPoint(current, target), target, Client.ObjectId);
            RecordAttackTime();
            return true;
        }
        return false;
    }

    private Point? PickEscapePoint(MapData map, Point current, int range)
    {
        var enemies = Client.TrackedObjects.Values.Where(IsLiveEnemy).Select(o => o.Location).ToList();
        var occupied = new HashSet<Point>(Client.TrackedObjects.Values.Select(o => o.Location));
        Point? best = null;
        int bestScore = int.MinValue;
        for (int dx = -range; dx <= range; dx++)
        {
            for (int dy = -range; dy <= range; dy++)
            {
                var p = new Point(current.X + dx, current.Y + dy);
                int d = Functions.MaxDistance(p, current);
                if (d < 2 || d > range) continue;
                if (p.X < 0 || p.Y < 0 || p.X >= map.Width || p.Y >= map.Height) continue;
                if (!map.IsWalkable(p.X, p.Y) || occupied.Contains(p)) continue;

                int nearestEnemy = int.MaxValue;
                foreach (var e in enemies)
                {
                    int ed = Functions.MaxDistance(p, e);
                    if (ed < nearestEnemy) nearestEnemy = ed;
                }
                if (nearestEnemy == int.MaxValue) nearestEnemy = range;
                int score = nearestEnemy * 4 + d;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = p;
                }
            }
        }
        return best;
    }

    private async Task TryTameAsync(TrackedObject monster)
    {
        _pendingTames.Add(monster.Id);
        Client.SetTameTarget(monster.Id);
        var loc = Client.CurrentLocation;
        var dir = Functions.DirectionFromPoint(loc, monster.Location);
        await Client.CastMagicAsync(Spell.ElectricShock, dir, monster.Location, monster.Id);
        RecordAttackTime();
        await GameClock.Delay(AttackDelay);
    }

    private void OnMonsterColourChanged(uint id, Color colour)
    {
        if (_pendingTames.Contains(id) && Client.TrackedObjects.TryGetValue(id, out var obj) && obj.Tamed)
        {
            _pendingTames.Remove(id);
            _tamedCount++;
            if (_tamedCount >= _tameLimit)
            {
                _taming = false;
                _tameMonster = null;
                _pendingTames.Clear();
            }
        }
    }

    private void OnMonsterNameChanged(uint id, string name)
    {
        if (_pendingTames.Contains(id) && GameClient.IsTamedName(name))
        {
            _pendingTames.Remove(id);
            _tamedCount++;
            if (_tamedCount >= _tameLimit)
            {
                _taming = false;
                _tameMonster = null;
                _pendingTames.Clear();
            }
        }
    }

    protected override async Task<bool> MoveToTargetAsync(MapData map, Point current, TrackedObject target, int radius = 1)
    {
        if (target.Type != ObjectType.Monster)
            return await base.MoveToTargetAsync(map, current, target, radius);
        if (target.Dead || target.Hidden)
            return true;
        if (target.AI == 3)
            return await base.MoveToTargetAsync(map, current, target, radius);

        var plan = GetRangedPlan();
        if (plan == null)
            return await base.MoveToTargetAsync(map, current, target, radius);

        int attackRange = plan.Value.Range;
        const int retreatRange = 3;
        int dist = Functions.MaxDistance(current, target.Location);
        bool requiresLine = plan.Value.RequiresLine;

        if (dist > attackRange)
        {
            var path = await FindBufferedPathAsync(map, current, target.Location, attackRange);
            if (path.Count > 0)
            {
                bool moved = await MovementHelper.MoveAlongPathAsync(Client, path, path[^1]);
                if (!moved)
                {
                    _cachedCastSpot = null;
                    _nextCastSpotCheck = DateTime.MinValue;
                }
                return moved;
            }
            return true;
        }

        bool canCast = !requiresLine || CanCast(map, current, target.Location);

        if (!canCast)
        {
            var spot = requiresLine ? GetNearestCastSpot(map, target, current, attackRange, retreatRange)
                                     : GetSafestPoint(map, current, target, attackRange);
            if (spot == current)
            {
                var safe = GetRetreatPoint(map, current, target, attackRange, retreatRange, requiresLine);
                if (safe != current)
                {
                    var path = await FindBufferedPathAsync(map, current, safe, 0);
                    if (path.Count > 0)
                    {
                        bool moved = await MovementHelper.MoveAlongPathAsync(Client, path, safe);
                        if (!moved)
                        {
                            _cachedCastSpot = null;
                            _nextCastSpotCheck = DateTime.MinValue;
                        }
                        return moved;
                    }
                }
            }
            else
            {
                var path = await FindBufferedPathAsync(map, current, spot, 0);
                if (path.Count > 0)
                {
                    bool moved = await MovementHelper.MoveAlongPathAsync(Client, path, spot);
                    if (!moved)
                    {
                        _cachedCastSpot = null;
                        _nextCastSpotCheck = DateTime.MinValue;
                    }
                    return moved;
                }
            }
            return true;
        }

        if (dist <= retreatRange)
        {
            if (dist <= 1)
            {
                var repulse = Client.Magics.FirstOrDefault(m => m.Spell == Spell.Repulsion);
                if (repulse != null && GameClock.UtcNow >= _nextSpellTime)
                {
                    var targetId = target.Id;
                    var pushDir = Functions.DirectionFromPoint(current, target.Location);
                    var castTime = GameClock.UtcNow;

                    await Client.CastMagicAsync(Spell.Repulsion, MirDirection.Up, current, Client.ObjectId);
                    RecordAttackTime();
                    _nextSpellTime = GameClock.UtcNow + TimeSpan.FromMilliseconds(AttackDelay);
                    _ = Task.Run(async () =>
                    {
                        await GameClock.Delay(1000);
                        if (Client.WasObjectPushedSince(targetId, pushDir, castTime))
                        {
                            Client.MonsterMemory.RecordRepulseAt(target.Name, Client.Level);
                        }
                        Client.ClearPushedObjects();
                    });
                }
            }

            var safe = GetRetreatPoint(map, current, target, attackRange, retreatRange, requiresLine);
            if (safe != current)
            {
                var path = await FindBufferedPathAsync(map, current, safe, 0);
                if (path.Count > 0)
                {
                    bool moved = await MovementHelper.MoveAlongPathAsync(Client, path, safe);
                    if (!moved)
                    {
                        _cachedCastSpot = null;
                        _nextCastSpotCheck = DateTime.MinValue;
                    }
                    return moved;
                }
            }
            return true;
        }

        return false;
    }

    private Point GetSafestPoint(MapData map, Point origin, TrackedObject target, int range)
    {
        var obstacles = BuildObstacles(map);
        Point best = origin;
        int bestScore = int.MinValue;

        for (int dx = -range; dx <= range; dx++)
        {
            for (int dy = -range; dy <= range; dy++)
            {
                var p = new Point(origin.X + dx, origin.Y + dy);
                int dist = Functions.MaxDistance(p, origin);
                if (dist < range - 1 || dist > range) continue;
                if (!map.IsWalkable(p.X, p.Y)) continue;
                if (obstacles.Contains(p)) continue;
                if (!CanCast(map, p, target.Location)) continue;

                int min = 6;
                foreach (var obj in Client.TrackedObjects.Values)
                {
                    if (obj.Type != ObjectType.Monster || obj.Dead || obj.Tamed || obj.Id == target.Id) continue;
                    int d = Functions.MaxDistance(p, obj.Location);
                    if (d <= 6 && d < min) min = d;
                }
                int score = min - dist;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = p;
                }
            }
        }
        return best;
    }

    private Point GetRetreatPoint(MapData map, Point origin, TrackedObject target, int attackRange, int retreatRange, bool requiresLine)
    {
        var obstacles = BuildObstacles(map);
        var dir = Functions.DirectionFromPoint(target.Location, origin);
        var p = origin;
        for (int i = 1; i <= attackRange; i++)
        {
            p = Functions.PointMove(origin, dir, i);
            if (!map.IsWalkable(p.X, p.Y)) break;
            if (obstacles.Contains(p)) break;
            if (Functions.MaxDistance(p, target.Location) < retreatRange) continue;
            if (!requiresLine || CanCast(map, p, target.Location))
                return p;
        }
        return GetSafestPoint(map, origin, target, attackRange);
    }

    private Point GetNearestCastSpot(MapData map, TrackedObject target, Point current, int attackRange, int safeDist)
    {
        if (GameClock.UtcNow < _nextCastSpotCheck && _cachedCastSpot.HasValue)
        {
            var spot = _cachedCastSpot.Value;
            int d = Functions.MaxDistance(spot, target.Location);
            var obs = BuildObstacles(map);
            if (d >= safeDist && d <= attackRange &&
                map.IsWalkable(spot.X, spot.Y) &&
                !obs.Contains(spot) &&
                CanCast(map, spot, target.Location))
                return spot;
        }

        var obstacles = BuildObstacles(map);
        var dirs = new[] { new Point(0,-1), new Point(1,0), new Point(0,1), new Point(-1,0), new Point(1,-1), new Point(1,1), new Point(-1,1), new Point(-1,-1) };
        var queue = new Queue<Point>();
        var visited = new HashSet<Point> { current };
        queue.Enqueue(current);

        while (queue.Count > 0)
        {
            var p = queue.Dequeue();
            int dist = Functions.MaxDistance(p, target.Location);
            if (p != current && dist >= safeDist && dist <= attackRange && CanCast(map, p, target.Location))
            {
                _cachedCastSpot = p;
                _nextCastSpotCheck = GameClock.UtcNow + TimeSpan.FromSeconds(2);
                return p;
            }

            foreach (var d in dirs)
            {
                var n = new Point(p.X + d.X, p.Y + d.Y);
                if (!map.IsWalkable(n.X, n.Y)) continue;
                if (obstacles.Contains(n)) continue;
                if (Functions.MaxDistance(n, current) > attackRange * 3) continue;
                if (visited.Add(n))
                    queue.Enqueue(n);
            }
        }

        _cachedCastSpot = current;
        _nextCastSpotCheck = GameClock.UtcNow + TimeSpan.FromSeconds(2);
        return current;
    }

    private bool HasNearbyPet(Point loc)
    {
        foreach (var o in Client.TrackedObjects.Values)
        {
            if (o.Dead || o.Hidden) continue;
            if (o.Type != ObjectType.Monster || !o.Tamed) continue;
            if (Functions.MaxDistance(o.Location, loc) <= 1)
                return true;
        }
        return false;
    }

    private static int DistanceToZone(Point current, SafezoneEntry zone)
    {
        int dx = Math.Abs(current.X - zone.X) - zone.Size;
        if (dx < 0) dx = 0;
        int dy = Math.Abs(current.Y - zone.Y) - zone.Size;
        if (dy < 0) dy = 0;
        return Math.Max(dx, dy);
    }

    private async Task RestPetsAsync()
    {
        if (!Client.TrackedObjects.Values.Any(o => o.Type == ObjectType.Monster && o.Tamed)) return;
        if (string.IsNullOrEmpty(Client.CurrentMapFile)) return;
        var map = Client.CurrentMap;
        if (map == null) return;
        var mapName = Path.GetFileNameWithoutExtension(Client.CurrentMapFile);

        var current = Client.CurrentLocation;
        var zones = Client.SafezoneMemory.GetAll()
            .Where(z => z.Map.Equals(mapName, StringComparison.OrdinalIgnoreCase))
            .OrderBy(z => DistanceToZone(current, z));

        foreach (var zone in zones)
        {
            var candidates = new List<Point>();
            for (int x = zone.X - zone.Size; x <= zone.X + zone.Size; x++)
            {
                for (int y = zone.Y - zone.Size; y <= zone.Y + zone.Size; y++)
                {
                    var loc = new Point(x, y);
                    if (!map.IsWalkable(loc.X, loc.Y)) continue;
                    if (HasNearbyPet(loc)) continue;
                    candidates.Add(loc);
                }
            }

            foreach (var loc in candidates.OrderBy(p => Functions.MaxDistance(current, p)))
            {
                bool reached = await Client.MoveWithinRangeAsync(loc, 0, 0, NpcInteractionType.General, WalkDelay, null);
                if (!reached) continue;
                await Client.ChangePetModeAsync(PetMode.None);
                _petsResting = true;
                return;
            }
        }
    }

    protected override async Task BeforeNpcInteractionAsync(Point location, uint npcId, NpcEntry? entry, NpcInteractionType interactionType)
    {
        await RestPetsAsync();
    }

    protected override async Task AfterNpcInteractionAsync(Point location, uint npcId, NpcEntry? entry, NpcInteractionType interactionType)
    {
        if (_petsResting)
        {
            await Client.ChangePetModeAsync(PetMode.Both);
            _petsResting = false;
        }
    }

}

