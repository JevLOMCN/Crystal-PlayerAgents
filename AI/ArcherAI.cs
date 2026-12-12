using Shared;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Threading.Tasks;
using System.Linq;
using PlayerAgents.Map;

public sealed class ArcherAI : BaseAI
{
    private DateTime _nextRangeAttackTime = DateTime.MinValue;
    private Point? _cachedShootSpot;
    private DateTime _nextShootSpotCheck = DateTime.MinValue;

    public bool HasElements => Client.HasElements;
    public int ElementCount => Client.ElementCount;

    public ArcherAI(GameClient client) : base(client) { }


    protected override double HpPotionWeightFraction => 0.10;
    protected override double MpPotionWeightFraction => 0.50;
    protected override Stat[] OffensiveStats { get; } = new[]
        { Stat.MinMC, Stat.MaxMC };
    protected override Stat[] DefensiveStats { get; } = new[]
        { Stat.MinMAC, Stat.MaxMAC };

    protected override IEnumerable<Spell> GetAttackSpells()
    {
        yield return Spell.ElementalShot;
        yield return Spell.StraightShot;
        yield return Spell.DoubleShot;
        yield return Spell.DelayedExplosion;
        yield return Spell.VampireShot;
        yield return Spell.PoisonShot;
        yield return Spell.CrippleShot;
        yield return Spell.NapalmShot;
        yield return Spell.OneWithNature;
        yield return Spell.ExplosiveTrap;
    }

    protected override bool CanFightFromRange => HasBowEquipped();

    private bool HasBowEquipped()
    {
        var eq = Client.Equipment;
        if (eq == null || eq.Count <= (int)EquipmentSlot.Weapon) return false;
        var weapon = eq[(int)EquipmentSlot.Weapon];
        return weapon != null && weapon.Info != null &&
               weapon.Info.Type == ItemType.Weapon &&
               weapon.Info.RequiredClass.HasFlag(RequiredClass.Archer);
    }



    // ---- skill support -----------------------------------------------------------------------------

    // The server refuses a new archer summon once two pet monsters exist (HumanObject.CompleteMagic, ArcherSummons).
    private const int MaxArcherSummons = 2;
    private const int LowHpPercent = 50;
    private const int VeryLowHpPercent = 40;

    private static readonly Spell[] SummonSpells = { Spell.SummonVampire, Spell.SummonToad, Spell.SummonSnakes };
    private int _summonIndex;
    private DateTime _nextSummonTry = DateTime.MinValue;
    private DateTime _nextStoneTry = DateTime.MinValue;
    private DateTime _nextGatherTry = DateTime.MinValue;
    private readonly Dictionary<uint, DateTime> _bindingTried = new();

    /// <summary>
    /// Ranged hit chance and damage both fall off with distance, so shooting from max range wastes most arrows
    /// (observed ~10% hit rate for archers vs ~60% for others). Stay in a close band just outside the retreat range.
    /// </summary>
    private int PreferredShootRange() => Math.Min(ShootRange(), 5);

    private int ShootRange()
    {
        var magic = ElementCount > 0
            ? GetBestMagic(Spell.ElementalShot, Spell.StraightShot, Spell.DoubleShot)
            : GetBestMagic(Spell.StraightShot, Spell.DoubleShot);
        return magic != null && magic.Range > 0 ? magic.Range : Globals.MaxAttackRange;
    }

    private int SpellRange(Spell spell)
    {
        var magic = GetMagic(spell);
        return magic != null && magic.Range > 0 ? magic.Range : Globals.MaxAttackRange;
    }

    private int CountOwnPets()
        => Client.TrackedObjects.Values.Count(o => o.Type == ObjectType.Monster && o.Tamed && !o.Dead &&
                                                    o.Name.EndsWith($"({Client.PlayerName})", StringComparison.OrdinalIgnoreCase));

    private void MarkActed()
        => _nextRangeAttackTime = GameClock.UtcNow + TimeSpan.FromMilliseconds(AttackDelay);

    private bool IsDangerous(TrackedObject monster)
        => HpPercent < LowHpPercent || Client.MonsterDeathScore(monster.Name) > 0;

    /// <summary>Plain bow attack (RangeAttack packet), learned like any other skill.</summary>
    private SkillOption PlainRangedOption(Point current, TrackedObject monster)
        => new SkillOption
        {
            Spell = Spell.None,
            Execute = async () =>
            {
                var dir = Functions.DirectionFromPoint(current, monster.Location);
                Client.SkillTargetName = monster.Name;
                Client.NoteSkillUse(Spell.None, 0);
                await Client.RangeAttackAsync(dir, monster.Location, monster.Id);
                RecordAttackTime();
            }
        };

    /// <summary>Targeted shot sent as a Magic packet; null when unknown, not ready, or out of its own range.</summary>
    private SkillOption? ShotOption(Spell spell, TrackedObject monster, Point current, int dist)
    {
        if (GetMagic(spell) == null) return null;
        if (dist > SpellRange(spell)) return null;
        return CastOption(spell, monster, current);
    }

    private async Task<bool> TrySummonAsync(TrackedObject monster, int dist)
    {
        if (GameClock.UtcNow < _nextSummonTry) return false;
        if (CountOwnPets() >= MaxArcherSummons) return false;

        for (int i = 0; i < SummonSpells.Length; i++)
        {
            int idx = (_summonIndex + i) % SummonSpells.Length;
            var spell = SummonSpells[idx];
            if (GetMagic(spell) == null || dist > SpellRange(spell)) continue;

            if (await TryCastSelfAsync(spell, () => true, 40, 8, monster.Location, monster.Id))
            {
                _summonIndex = (idx + 1) % SummonSpells.Length;
                _nextSummonTry = GameClock.UtcNow.AddSeconds(4);
                return true;
            }
        }
        return false;
    }

    /// <summary>Barrier, BackStep, buffs, summons and crowd control. Returns true when one action was sent.</summary>
    private async Task<bool> TrySupportSkillsAsync(MapData map, Point current, TrackedObject monster, int dist, bool inLine)
    {
        bool lowHp = HpPercent < LowHpPercent;
        var dirToMonster = Functions.DirectionFromPoint(current, monster.Location);

        // Defensive shield. Needs an orb: with none the cast only gathers one, so the gather step below handles that.
        if (lowHp && Client.HasElements && dist <= 5 &&
            await TryCastSelfAsync(Spell.ElementalBarrier, () => !Client.HasBuff(BuffType.ElementalBarrier), 0, 10))
            return true;

        // BackStep jumps away from the facing direction, so cast it facing the monster.
        if (dist <= 1 && Client.IsSpellReady(Spell.BackStep))
        {
            var behind = Functions.PointMove(current, Functions.ReverseDirection(dirToMonster), 1);
            if (map.IsWalkable(behind.X, behind.Y) &&
                (lowHp || GetRetreatPoint(map, current, monster, ShootRange(), 3) == current))
            {
                await Client.CastMagicAsync(Spell.BackStep, dirToMonster, current, 0);
                RecordAttackTime();
                return true;
            }
        }

        // Faster orb gathering for Meditation.
        if (Client.HasMagic(Spell.Meditation) &&
            await TryCastSelfAsync(Spell.Concentration, () => !Client.HasBuff(BuffType.Concentration), 30, 10))
            return true;

        bool dangerous = IsDangerous(monster);

        // Root a monster that is already on us or known to be dangerous (each target at most once in a while).
        if ((dist <= 2 || dangerous) && inLine && GetMagic(Spell.BindingShot) != null &&
            dist <= SpellRange(Spell.BindingShot) && Client.IsSpellReady(Spell.BindingShot) &&
            (!_bindingTried.TryGetValue(monster.Id, out var until) || GameClock.UtcNow >= until))
        {
            if (_bindingTried.Count > 64) _bindingTried.Clear();
            _bindingTried[monster.Id] = GameClock.UtcNow.AddSeconds(12);
            await Client.CastMagicAsync(Spell.BindingShot, dirToMonster, monster.Location, monster.Id);
            RecordAttackTime();
            return true;
        }

        // Stone trap on a close or dangerous monster; server allows (level + 1) pet monsters at once.
        var stone = GetMagic(Spell.Stonetrap);
        if (stone != null && (dist <= 2 || dangerous) && inLine && dist <= SpellRange(Spell.Stonetrap) &&
            GameClock.UtcNow >= _nextStoneTry && CountOwnPets() < stone.Level + 1 &&
            Client.IsSpellReady(Spell.Stonetrap))
        {
            _nextStoneTry = GameClock.UtcNow.AddSeconds(20);
            await Client.CastMagicAsync(Spell.Stonetrap, dirToMonster, monster.Location, monster.Id);
            RecordAttackTime();
            return true;
        }

        if (await TrySummonAsync(monster, dist))
            return true;

        return false;
    }

    protected override async Task AttackMonsterAsync(TrackedObject monster, Point current)
    {
        if (monster.Dead)
            return;

        if (!HasBowEquipped())
        {
            await base.AttackMonsterAsync(monster, current);
            return;
        }
        var map = Client.CurrentMap;
        if (map == null)
        {
            await base.AttackMonsterAsync(monster, current);
            return;
        }

        if (GameClock.UtcNow < _nextRangeAttackTime)
            return;

        int dist = Functions.MaxDistance(current, monster.Location);
        int attackRange = PreferredShootRange();
        bool inLine = CanShoot(map, current, monster.Location);

        if (await TrySupportSkillsAsync(map, current, monster, dist, inLine))
        {
            MarkActed();
            return;
        }

        var trapMagic = GetMagic(Spell.ExplosiveTrap);
        if (trapMagic != null && dist <= 4 && Client.IsSpellReady(Spell.ExplosiveTrap))
        {
            int maxTraps = trapMagic.Level + 1;
            int trapCount = Client.TrackedObjects.Values.Count(o => o.Type == ObjectType.Spell && o.Spell == Spell.ExplosiveTrap);
            if (trapCount < maxTraps)
            {
                var dir = Functions.DirectionFromPoint(current, monster.Location);
                var front = Functions.PointMove(current, dir, 1);
                if (map.IsWalkable(front.X, front.Y))
                {
                    await Client.CastMagicAsync(Spell.ExplosiveTrap, dir, front, monster.Id);
                    RecordAttackTime();
                    MarkActed();
                    return;
                }
            }
        }

        // No orb: a cast of ElementalShot only gathers one (HumanObject.ElementalShot), so do it while not adjacent.
        if (!Client.HasElements && dist >= 2 && GameClock.UtcNow >= _nextGatherTry &&
            Client.HasMagic(Spell.Meditation) && MpPercent >= 40 && Client.IsSpellReady(Spell.ElementalShot))
        {
            _nextGatherTry = GameClock.UtcNow.AddSeconds(8);
            var gdir = Functions.DirectionFromPoint(current, monster.Location);
            await Client.CastMagicAsync(Spell.ElementalShot, gdir, monster.Location, monster.Id);
            RecordAttackTime();
            MarkActed();
            return;
        }

        var options = new List<SkillOption?>();

        if (inLine && dist <= attackRange)
        {
            options.Add(PlainRangedOption(current, monster));

            if (Client.HasElements)
                options.Add(ShotOption(Spell.ElementalShot, monster, current, dist));
            options.Add(ShotOption(Spell.StraightShot, monster, current, dist));
            options.Add(ShotOption(Spell.DoubleShot, monster, current, dist));
            options.Add(ShotOption(Spell.DelayedExplosion, monster, current, dist));
            options.Add(ShotOption(Spell.PoisonShot, monster, current, dist));

            var vampire = ShotOption(Spell.VampireShot, monster, current, dist);
            if (vampire != null && HpPercent < VeryLowHpPercent)
            {
                await vampire.Execute();
                MarkActed();
                return;
            }
            options.Add(vampire);

            // Cripple is only enhanced while a vampire/poison buff is up.
            if (Client.HasBuff(BuffType.VampireShot) || Client.HasBuff(BuffType.PoisonShot))
                options.Add(ShotOption(Spell.CrippleShot, monster, current, dist));

            // 5x5 splash around the target.
            if (CountMonstersNear(monster.Location, 2) >= 2)
                options.Add(ShotOption(Spell.NapalmShot, monster, current, dist));
        }

        // 5x5 burst around the archer itself.
        if (GetMagic(Spell.OneWithNature) != null && CountMonstersNear(current, 2) >= 2)
            options.Add(CastOption(Spell.OneWithNature, monster, current, current, true));

        if (await UseBestAttackAsync(monster, options))
            MarkActed();
    }

    protected override async Task<bool> MoveToTargetAsync(MapData map, Point current, TrackedObject target, int radius = 1)
    {
        if (target.Type != ObjectType.Monster)
            return await base.MoveToTargetAsync(map, current, target, radius);
        if (target.Dead)
            return true;
        if (!HasBowEquipped())
            return await base.MoveToTargetAsync(map, current, target, radius);

        int attackRange = PreferredShootRange();
        const int retreatRange = 3;

        int dist = Functions.MaxDistance(current, target.Location);
        bool retreatFromTarget = dist <= retreatRange;
        bool canShoot = dist <= attackRange && CanShoot(map, current, target.Location);
        bool nearOtherMonsters = !IsSafeFromOtherMonsters(current, target, retreatRange);

        if (!canShoot)
        {
            var spot = GetNearestShootSpot(map, target, current, attackRange, retreatRange);
            if (spot == current)
            {
                if (dist > attackRange)
                {
                    var path = await FindBufferedPathAsync(map, current, target.Location, 3);
                    if (path.Count > 0)
                    {
                        bool moved = await MovementHelper.MoveAlongPathAsync(Client, path, path[^1]);
                        if (!moved)
                        {
                            _cachedShootSpot = null;
                            _nextShootSpotCheck = DateTime.MinValue;
                        }
                        return moved;
                    }
                }
                else
                {
                    var safe = GetRetreatPoint(map, current, target, attackRange, retreatRange);
                    if (safe != current)
                    {
                        var path = await FindBufferedPathAsync(map, current, safe, 0);
                        if (path.Count > 0)
                        {
                            bool moved = await MovementHelper.MoveAlongPathAsync(Client, path, safe);
                            if (!moved)
                            {
                                _cachedShootSpot = null;
                                _nextShootSpotCheck = DateTime.MinValue;
                            }
                            return moved;
                        }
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
                        _cachedShootSpot = null;
                        _nextShootSpotCheck = DateTime.MinValue;
                    }
                    return moved;
                }
            }

            return true;
        }

        if (retreatFromTarget || nearOtherMonsters)
        {
            var safe = GetRetreatPoint(map, current, target, attackRange, retreatRange);
            if (safe != current)
            {
                var path = await FindBufferedPathAsync(map, current, safe, 0);
                if (path.Count > 0)
                {
                    bool moved = await MovementHelper.MoveAlongPathAsync(Client, path, safe);
                    if (!moved)
                    {
                        _cachedShootSpot = null;
                        _nextShootSpotCheck = DateTime.MinValue;
                    }
                }
            }
            return false;
        }

        return false;
    }

    protected override async Task AttackTargetAsync(TrackedObject target, Point current)
    {
        await base.AttackTargetAsync(target, Client.CurrentLocation);
    }

    private bool IsSafeFromOtherMonsters(Point location, TrackedObject target, int minDistance)
    {
        if (minDistance <= 0)
            return true;

        foreach (var obj in Client.TrackedObjects.Values)
        {
            if (obj.Type != ObjectType.Monster || obj.Dead || obj.Hidden) continue;
            if (obj.Id == target.Id || obj.Tamed) continue;

            int distance = Functions.MaxDistance(location, obj.Location);
            if (distance <= minDistance)
                return false;
        }

        return true;
    }

    private Point GetSafestPoint(MapData map, Point origin, TrackedObject target, int range, int retreatRange)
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
                int distToTarget = Functions.MaxDistance(p, target.Location);
                if (distToTarget < retreatRange) continue;
                if (distToTarget > range) continue;
                if (!IsSafeFromOtherMonsters(p, target, retreatRange)) continue;
                if (!CanShoot(map, p, target.Location)) continue;

                int min = 6;
                foreach (var obj in Client.TrackedObjects.Values)
                {
                    if (obj.Type != ObjectType.Monster || obj.Dead || obj.Hidden || obj.Tamed || obj.Id == target.Id) continue;
                    int d = Functions.MaxDistance(p, obj.Location);
                    if (d <= 6 && d < min) min = d;
                }
                int score = min - dist; // prefer farther from others, near range boundary
                if (score > bestScore)
                {
                    bestScore = score;
                    best = p;
                }
            }
        }

        return best;
    }

    private Point GetRetreatPoint(MapData map, Point origin, TrackedObject target, int attackRange, int retreatRange)
    {
        var obstacles = BuildObstacles(map);

        var dir = Functions.DirectionFromPoint(target.Location, origin);
        var p = origin;
        for (int i = 1; i <= attackRange; i++)
        {
            p = Functions.PointMove(origin, dir, i);
            if (!map.IsWalkable(p.X, p.Y)) break;
            if (obstacles.Contains(p)) break;
            int distanceToTarget = Functions.MaxDistance(p, target.Location);
            if (distanceToTarget > attackRange) break;
            if (distanceToTarget < retreatRange) continue;
            if (!IsSafeFromOtherMonsters(p, target, retreatRange)) continue;
            if (CanShoot(map, p, target.Location))
                return p;
        }

        return GetSafestPoint(map, origin, target, attackRange, retreatRange);
    }

    private Point GetNearestShootSpot(MapData map, TrackedObject target, Point current, int attackRange, int safeDist)
    {
        if (GameClock.UtcNow < _nextShootSpotCheck && _cachedShootSpot.HasValue)
        {
            var spot = _cachedShootSpot.Value;
            int d = Functions.MaxDistance(spot, target.Location);
            var obs = BuildObstacles(map);
            if (d >= safeDist && d <= attackRange &&
                map.IsWalkable(spot.X, spot.Y) &&
                !obs.Contains(spot) &&
                CanShoot(map, spot, target.Location) &&
                IsSafeFromOtherMonsters(spot, target, safeDist))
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
            if (p != current && dist >= safeDist && dist <= attackRange &&
                CanShoot(map, p, target.Location) &&
                IsSafeFromOtherMonsters(p, target, safeDist))
            {
                _cachedShootSpot = p;
                _nextShootSpotCheck = GameClock.UtcNow + TimeSpan.FromSeconds(2);
                return p;
            }

            foreach (var d in dirs)
            {
                var n = new Point(p.X + d.X, p.Y + d.Y);
                if (!map.IsWalkable(n.X, n.Y)) continue;
                if (obstacles.Contains(n)) continue;
                // allow exploring a wider area so we can path around walls
                if (Functions.MaxDistance(n, current) > attackRange * 3) continue;
                if (visited.Add(n))
                    queue.Enqueue(n);
            }
        }

        _cachedShootSpot = current;
        _nextShootSpotCheck = GameClock.UtcNow + TimeSpan.FromSeconds(2);
        return current;
    }

    private static bool CanShoot(MapData map, Point from, Point to)
    {
        Point location = from;

        while (location != to)
        {
            MirDirection dir = Functions.DirectionFromPoint(location, to);
            location = Functions.PointMove(location, dir, 1);

            if (location.X < 0 || location.Y < 0 ||
                location.X >= map.Width || location.Y >= map.Height)
                return false;

            if (!map.IsWalkable(location.X, location.Y))
                return false;
        }

        return true;
    }

}
