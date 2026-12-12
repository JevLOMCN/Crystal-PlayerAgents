using Shared;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using PlayerAgents.Map;

public sealed class TaoistAI : BaseAI
{
    public TaoistAI(GameClient client) : base(client) { }

    private readonly Dictionary<uint, DateTime> _redPoisoned = new();
    private readonly Dictionary<uint, DateTime> _greenPoisoned = new();
    private readonly Dictionary<(uint Id, Spell Spell), DateTime> _lastGroupBuff = new();
    private readonly Dictionary<(uint Id, Spell Spell), DateTime> _controlTried = new();
    private readonly Dictionary<Spell, DateTime> _selfBuffRetry = new();

    private uint? _skeletonId;
    private bool _skeletonResting;
    private bool _inventoryRefreshInProgress;

    // Server code (not database) facts: pet monster names come from server Settings, and the number of
    // shape 0 amulets each summon consumes is fixed in HumanObject.SummonSkeleton/SummonShinsu/SummonHolyDeva.
    private sealed record SummonDef(Spell Spell, int Amulets, string Name);

    private static readonly SummonDef[] Summons =
    {
        new(Spell.SummonSkeleton, 1, "BoneFamiliar"),
        new(Spell.SummonShinsu, 5, "Shinsu"),
        new(Spell.SummonHolyDeva, 2, "HolyDeva"),
    };

    // Amulet Item shapes (server GetAmulet/GetPoison): 0 plain, 1 green poison, 2 red poison, 3 revival.
    private const int PlainAmulet = 0;
    private const int GreenPoisonAmulet = 1;
    private const int RedPoisonAmulet = 2;
    private const int RevivalAmulet = 3;

    // Only used when the server gives a spell no range.
    private const int FallbackRange = 7;
    // Pets farther away than this are recalled by recasting their summon.
    private const int PetLeash = 10;
    private static readonly TimeSpan GroupBuffRefresh = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan ControlRetry = TimeSpan.FromSeconds(15);

    protected override double HpPotionWeightFraction => 0.20;
    protected override double MpPotionWeightFraction => 0.40;
    protected override Stat[] OffensiveStats { get; } = new[]
        { Stat.MinDC, Stat.MaxDC, Stat.MinSC, Stat.MaxSC };
    protected override Stat[] DefensiveStats { get; } = new[]
        { Stat.MinMAC, Stat.MaxMAC };

    protected override bool CanFightFromRange
        => MpPercent >= 15 && (Client.HasMagic(Spell.SoulFireBall) || Client.HasMagic(Spell.Poisoning));

    protected override IEnumerable<Spell> GetAttackSpells()
    {
        yield return Spell.SoulFireBall;
        yield return Spell.Poisoning;
        yield return Spell.Plague;
        yield return Spell.Curse;
        yield return Spell.Healing;
    }

    protected override int GetItemScore(UserItem item, EquipmentSlot slot)
    {
        if (!IsOffensiveSlot(slot))
            return base.GetItemScore(item, slot);

        if (item.Info == null) return 0;

        int score = 0;
        score += item.Info.Stats[Stat.MinDC] + item.AddedStats[Stat.MinDC];
        score += item.Info.Stats[Stat.MaxDC] + item.AddedStats[Stat.MaxDC];
        score += (item.Info.Stats[Stat.MinSC] + item.AddedStats[Stat.MinSC]) * 10;
        score += (item.Info.Stats[Stat.MaxSC] + item.AddedStats[Stat.MaxSC]) * 10;
        return score;
    }

    // ---------------------------------------------------------------------------------------------
    // Amulets
    // ---------------------------------------------------------------------------------------------

    private bool HasAmulet(int shape = -1)
    {
        var eq = Client.Equipment;
        if (eq == null || eq.Count <= (int)EquipmentSlot.Amulet) return false;
        var item = eq[(int)EquipmentSlot.Amulet];
        if (item?.Info == null || item.Info.Type != ItemType.Amulet) return false;
        if (shape >= 0)
            return item.Info.Shape == shape;
        return true;
    }

    /// <summary>Largest single stack of amulets of this shape that is equipped or in the bag.</summary>
    private int AmuletCount(int shape)
    {
        int best = 0;
        var eq = Client.Equipment;
        if (eq != null && eq.Count > (int)EquipmentSlot.Amulet)
        {
            var item = eq[(int)EquipmentSlot.Amulet];
            if (item?.Info != null && item.Info.Type == ItemType.Amulet && item.Info.Shape == shape)
                best = Math.Max(best, (int)item.Count);
        }
        var inventory = Client.Inventory;
        if (inventory != null)
        {
            foreach (var item in inventory)
            {
                if (item?.Info == null || item.Info.Type != ItemType.Amulet || item.Info.Shape != shape) continue;
                best = Math.Max(best, (int)item.Count);
            }
        }
        return best;
    }

    /// <summary>Makes sure the equipped amulet has the shape and at least <paramref name="minCount"/> items.</summary>
    private async Task<bool> EnsureAmuletAsync(int shape, int minCount = 1)
    {
        var eq = Client.Equipment;
        if (eq != null && eq.Count > (int)EquipmentSlot.Amulet)
        {
            var equipped = eq[(int)EquipmentSlot.Amulet];
            if (equipped?.Info != null && equipped.Info.Type == ItemType.Amulet &&
                (shape < 0 || equipped.Info.Shape == shape) && (int)equipped.Count >= minCount)
                return true;
        }

        var inventory = Client.Inventory;
        if (inventory == null) return false;
        foreach (var item in inventory)
        {
            if (item?.Info == null || item.Info.Type != ItemType.Amulet) continue;
            if (shape >= 0 && item.Info.Shape != shape) continue;
            if ((int)item.Count < minCount) continue;

            await Client.EquipItemAsync(item, EquipmentSlot.Amulet);
            return true;
        }
        return false;
    }

    private static int SpellRange(ClientMagic magic) => magic.Range > 0 ? magic.Range : FallbackRange;

    // ---------------------------------------------------------------------------------------------
    // Pets
    // ---------------------------------------------------------------------------------------------

    private static bool IsPetBaseName(string name)
        => Summons.Any(s => name.StartsWith(s.Name, StringComparison.OrdinalIgnoreCase));

    private List<TrackedObject> OwnedPets()
    {
        var suffix = $"({Client.PlayerName})";
        return Client.TrackedObjects.Values
            .Where(o => o.Type == ObjectType.Monster && o.Tamed && !o.Dead && !o.Hidden &&
                        !string.IsNullOrEmpty(o.Name) &&
                        o.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private static bool PetMatches(TrackedObject pet, SummonDef def)
        => pet.Name.StartsWith(def.Name, StringComparison.OrdinalIgnoreCase);

    /// <summary>Any pet of ours (used to decide whether to park pets before NPC visits).</summary>
    private TrackedObject? GetSkeleton()
    {
        var pet = OwnedPets().FirstOrDefault();
        _skeletonId = pet?.Id;
        return pet;
    }

    private bool HasNearbySkeleton(Point loc)
    {
        foreach (var o in Client.TrackedObjects.Values)
        {
            if (o.Dead || o.Hidden) continue;
            if (o.Id == _skeletonId) continue;
            if (o.Type != ObjectType.Monster || !o.Tamed) continue;
            if (!IsPetBaseName(o.Name)) continue;
            if (Functions.MaxDistance(o.Location, loc) <= 1)
                return true;
        }
        return false;
    }

    private async Task RestSkeletonAsync()
    {
        var skeleton = GetSkeleton();
        if (skeleton == null) return;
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
                    if (HasNearbySkeleton(loc)) continue;
                    candidates.Add(loc);
                }
            }

            foreach (var loc in candidates.OrderBy(p => Functions.MaxDistance(current, p)))
            {
                bool reached = await Client.MoveWithinRangeAsync(loc, 0, 0, NpcInteractionType.General, WalkDelay, null);
                if (!reached) continue;
                await Client.ChangePetModeAsync(PetMode.None);
                _skeletonResting = true;
                return;
            }
        }
    }

    private static int DistanceToZone(Point current, SafezoneEntry zone)
    {
        int dx = Math.Abs(current.X - zone.X) - zone.Size;
        if (dx < 0) dx = 0;
        int dy = Math.Abs(current.Y - zone.Y) - zone.Size;
        if (dy < 0) dy = 0;
        return Math.Max(dx, dy);
    }

    /// <summary>
    /// Keeps the strongest summon we can afford alive (strength = the level the server requires for the
    /// spell). Recasting a summon whose pet already exists just recalls it. Returns true if a cast was sent.
    /// </summary>
    private async Task<bool> EnsureSummonsAsync(Point current)
    {
        var known = new List<(SummonDef Def, ClientMagic Magic)>();
        foreach (var def in Summons)
        {
            var magic = GetMagic(def.Spell);
            if (magic != null) known.Add((def, magic));
        }
        if (known.Count == 0) return false;
        known = known.OrderByDescending(k => (int)k.Magic.Level1).ToList();

        var owned = OwnedPets();

        // Recall pets that wandered off (server recalls the existing pet of that type, no amulet used).
        foreach (var (def, _) in known)
        {
            var pet = owned.FirstOrDefault(p => PetMatches(p, def));
            if (pet == null || Functions.MaxDistance(current, pet.Location) <= PetLeash) continue;
            if (await CastSummonAsync(def, current, false)) return true;
        }

        if (owned.Count >= 2) return false;

        foreach (var (def, _) in known)
        {
            if (owned.Any(p => PetMatches(p, def))) return false; // strongest affordable type already out
            if (AmuletCount(PlainAmulet) < def.Amulets) continue;
            if (await CastSummonAsync(def, current, true)) return true;
            return false;
        }
        return false;
    }

    private async Task<bool> CastSummonAsync(SummonDef def, Point current, bool needsAmulet)
    {
        if (!Client.IsSpellReady(def.Spell)) return false;
        if (needsAmulet && !await EnsureAmuletAsync(PlainAmulet, def.Amulets)) return false;

        await Client.CastMagicAsync(def.Spell, MirDirection.Up, current, 0);
        RecordAttackTime();

        await Client.ChangePetModeAsync(PetMode.Both);
        _skeletonResting = false;
        return true;
    }

    // ---------------------------------------------------------------------------------------------
    // Casting helpers
    // ---------------------------------------------------------------------------------------------

    private async Task<bool> CastAtAllyAsync(Spell spell, TrackedObject ally, Point current, int amuletShape)
    {
        var magic = GetMagic(spell);
        if (magic == null || !Client.IsSpellReady(spell)) return false;
        if (Functions.MaxDistance(current, ally.Location) > SpellRange(magic)) return false;
        if (amuletShape >= 0)
        {
            if (AmuletCount(amuletShape) < 1) return false;
            if (!await EnsureAmuletAsync(amuletShape)) return false;
        }

        var dir = Functions.DirectionFromPoint(current, ally.Location);
        await Client.CastMagicAsync(spell, dir, ally.Location, ally.Id);
        RecordAttackTime();
        return true;
    }

    /// <summary>Self buff with optional amulet requirement; avoids swapping amulets while throttled.</summary>
    private async Task<bool> SelfBuffAsync(Spell spell, int amuletShape, Func<bool> needed, int minMpPercent, int retrySeconds)
    {
        if (!Client.IsSpellReady(spell)) return false;
        if (MpPercent < minMpPercent) return false;
        if (_selfBuffRetry.TryGetValue(spell, out var next) && GameClock.UtcNow < next) return false;
        if (!needed()) return false;
        if (amuletShape >= 0)
        {
            if (AmuletCount(amuletShape) < 1) return false;
            if (!await EnsureAmuletAsync(amuletShape)) return false;
        }

        _selfBuffRetry[spell] = GameClock.UtcNow.AddSeconds(retrySeconds);
        return await TryCastSelfAsync(spell, needed, minMpPercent, retrySeconds);
    }

    private bool IsSelfPoisoned()
        => Client.TrackedObjects.TryGetValue(Client.ObjectId, out var me) && me.Poison != PoisonType.None;

    // ---------------------------------------------------------------------------------------------
    // Group support
    // ---------------------------------------------------------------------------------------------

    private async Task<bool> TryGroupBuffAsync(TrackedObject ally, Spell spell, int amuletShape, TimeSpan refresh, Point current)
    {
        var magic = GetMagic(spell);
        if (magic == null) return false;
        var key = (ally.Id, spell);
        if (_lastGroupBuff.TryGetValue(key, out var last) && GameClock.UtcNow - last < refresh) return false;
        if (!await CastAtAllyAsync(spell, ally, current, amuletShape)) return false;
        _lastGroupBuff[key] = GameClock.UtcNow;
        return true;
    }

    private async Task<bool> SupportGroupAsync(Point current)
    {
        if (!Client.IsGrouped) return false;

        var members = Client.TrackedObjects.Values
            .Where(o => o.Type == ObjectType.Player && o.Id != Client.ObjectId && !o.Hidden && Client.IsGroupMember(o.Id))
            .ToList();
        if (members.Count == 0) return false;

        // Revive a fallen member (needs a revival amulet in the bag; target must be a dead Player).
        if (GetMagic(Spell.Reincarnation) != null && AmuletCount(RevivalAmulet) >= 1)
        {
            foreach (var dead in members.Where(m => m.Dead))
            {
                var key = (dead.Id, Spell.Reincarnation);
                if (_controlTried.TryGetValue(key, out var until) && GameClock.UtcNow < until) continue;
                if (await CastAtAllyAsync(Spell.Reincarnation, dead, current, RevivalAmulet))
                {
                    _controlTried[key] = GameClock.UtcNow + TimeSpan.FromSeconds(30);
                    return true;
                }
            }
        }

        var alive = members.Where(m => !m.Dead).ToList();

        // Area heals when several people (including ourselves) are hurt close together.
        var hurt = alive.Where(m => m.HealthPercent.HasValue && m.HealthPercent.Value <= 70)
            .Select(m => m.Location).ToList();
        if (HpPercent <= 70) hurt.Add(current);
        if (hurt.Count >= 2)
        {
            var centre = hurt
                .Select(c => (Loc: c, Count: hurt.Count(h => Functions.MaxDistance(h, c) <= 1)))
                .OrderByDescending(x => x.Count)
                .First();
            if (centre.Count >= 2)
            {
                foreach (var spell in new[] { Spell.MassHealing, Spell.HealingCircle })
                {
                    var magic = GetMagic(spell);
                    if (magic == null) continue;
                    if (Functions.MaxDistance(current, centre.Loc) > SpellRange(magic)) continue;
                    if (await TryCastSelfAsync(spell, () => true, 0, 3, centre.Loc, 0u))
                        return true;
                }
            }
        }

        // Single target heal on the most hurt member.
        var heal = GetMagic(Spell.Healing);
        if (heal != null)
        {
            var target = alive
                .Where(m => m.HealthPercent.HasValue && m.HealthPercent.Value <= 60 &&
                            Functions.MaxDistance(current, m.Location) <= SpellRange(heal))
                .OrderBy(m => m.HealthPercent!.Value)
                .FirstOrDefault();
            if (target != null && await CastAtAllyAsync(Spell.Healing, target, current, -1))
                return true;
        }

        // Cleanse poisons / slows.
        if (GetMagic(Spell.Purification) != null)
        {
            foreach (var m in alive.Where(a => a.Poison != PoisonType.None).ToList())
            {
                if (await TryGroupBuffAsync(m, Spell.Purification, -1, TimeSpan.FromSeconds(4), current))
                    return true;
            }
        }

        // Buffs, skipped when mana is low.
        if (MpPercent >= 30)
        {
            foreach (var m in alive)
            {
                if (m.HealthPercent.HasValue && m.HealthPercent.Value <= 50 &&
                    await TryGroupBuffAsync(m, Spell.EnergyShield, -1, TimeSpan.FromSeconds(20), current))
                    return true;
                if (await TryGroupBuffAsync(m, Spell.SoulShield, PlainAmulet, GroupBuffRefresh, current)) return true;
                if (await TryGroupBuffAsync(m, Spell.BlessedArmour, PlainAmulet, GroupBuffRefresh, current)) return true;
                if (await TryGroupBuffAsync(m, Spell.UltimateEnhancer, PlainAmulet, GroupBuffRefresh, current)) return true;
            }
        }

        return false;
    }

    // ---------------------------------------------------------------------------------------------
    // Self maintenance (one cast per call)
    // ---------------------------------------------------------------------------------------------

    private async Task<bool> MaintainSelfAsync(Point current)
    {
        if (await EnsureSummonsAsync(current)) return true;

        if (await SelfBuffAsync(Spell.Healing, -1, () => HpPercent <= 80, 0, 3)) return true;

        if (await SelfBuffAsync(Spell.Purification, -1, IsSelfPoisoned, 0, 4)) return true;

        // Push attackers away when we are getting swarmed or are low.
        if (await SelfBuffAsync(Spell.EnergyRepulsor, -1,
                () => CountMonstersNear(current, 1) >= 2 || (HpPercent <= 40 && CountMonstersNear(current, 1) >= 1), 0, 4))
            return true;

        if (await SelfBuffAsync(Spell.EnergyShield, -1,
                () => HpPercent <= 60 && !Client.HasBuff(BuffType.EnergyShield) && CountMonstersNear(current, 6) > 0, 0, 6))
            return true;

        if (await SelfBuffAsync(Spell.SoulShield, PlainAmulet, () => !Client.HasBuff(BuffType.SoulShield), 20, 6)) return true;
        if (await SelfBuffAsync(Spell.BlessedArmour, PlainAmulet, () => !Client.HasBuff(BuffType.BlessedArmour), 20, 6)) return true;
        if (await SelfBuffAsync(Spell.UltimateEnhancer, PlainAmulet, () => !Client.HasBuff(BuffType.UltimateEnhancer), 25, 6)) return true;

        // Buff the strongest pet (pet buff state is not visible, so it is simply refreshed periodically).
        var petEnh = GetMagic(Spell.PetEnhancer);
        if (petEnh != null)
        {
            var pets = OwnedPets()
                .Where(p => Functions.MaxDistance(current, p.Location) <= SpellRange(petEnh))
                .ToList();
            var ranked = Summons
                .Select(s => (Def: s, Magic: GetMagic(s.Spell)))
                .Where(x => x.Magic != null)
                .OrderByDescending(x => (int)x.Magic!.Level1)
                .Select(x => x.Def)
                .ToList();
            var pet = pets.Where(p => ranked.Any(d => PetMatches(p, d)))
                          .OrderBy(p => ranked.FindIndex(d => PetMatches(p, d)))
                          .FirstOrDefault()
                      ?? pets.FirstOrDefault();
            if (pet != null &&
                await TryCastSelfAsync(Spell.PetEnhancer, () => true, 30, 60, pet.Location, pet.Id))
                return true;
        }

        return false;
    }

    // ---------------------------------------------------------------------------------------------
    // Fighting
    // ---------------------------------------------------------------------------------------------

    private bool IsDangerous(TrackedObject monster)
    {
        int maxHP = Client.GetMaxHP();
        int avgAC = (Client.GetStatTotal(Stat.MinAC) + Client.GetStatTotal(Stat.MaxAC)) / 2;
        return Client.MonsterMemory.GetDamage(monster.Name) - avgAC > maxHP / 5;
    }

    /// <summary>Immobilise / confuse a dangerous monster once per retry window.</summary>
    private async Task<bool> TryControlAsync(TrackedObject monster, Point current, MapData? map)
    {
        int dist = Functions.MaxDistance(current, monster.Location);
        foreach (var (spell, shape) in new[] { (Spell.Hallucination, -1), (Spell.TrapHexagon, PlainAmulet) })
        {
            var magic = GetMagic(spell);
            if (magic == null || !Client.IsSpellReady(spell)) continue;
            if (dist > SpellRange(magic)) continue;
            if (CanFlySpells.List.Contains(spell) && (map == null || !CanCast(map, current, monster.Location))) continue;

            var key = (monster.Id, spell);
            if (_controlTried.TryGetValue(key, out var until) && GameClock.UtcNow < until) continue;
            if (shape >= 0 && (AmuletCount(shape) < 1 || !await EnsureAmuletAsync(shape))) continue;

            _controlTried[key] = GameClock.UtcNow + ControlRetry;
            if (_controlTried.Count > 300)
            {
                foreach (var k in _controlTried.Where(kv => kv.Value < GameClock.UtcNow).Select(kv => kv.Key).ToList())
                    _controlTried.Remove(k);
            }

            var dir = Functions.DirectionFromPoint(current, monster.Location);
            await Client.CastMagicAsync(spell, dir, monster.Location, monster.Id);
            RecordAttackTime();
            return true;
        }
        return false;
    }

    /// <summary>Magic packet attack that needs an amulet of the given shape equipped first.</summary>
    private SkillOption? RangedCast(Spell spell, TrackedObject monster, Point current, MapData? map,
        int shape, int need = 1, Action? onCast = null)
    {
        var magic = GetMagic(spell);
        if (magic == null) return null;
        if (Functions.MaxDistance(current, monster.Location) > SpellRange(magic)) return null;
        if (CanFlySpells.List.Contains(spell) && (map == null || !CanCast(map, current, monster.Location))) return null;
        if (shape >= 0 && AmuletCount(shape) < need) return null;

        var opt = CastOption(spell, monster, current);
        if (opt == null) return null;
        if (shape < 0 && onCast == null) return opt;

        var inner = opt.Execute;
        opt.Execute = async () =>
        {
            if (shape >= 0 && !await EnsureAmuletAsync(shape, need)) return;
            await inner();
            onCast?.Invoke();
        };
        return opt;
    }

    private SkillOption? PoisonOption(TrackedObject monster, Point current, MapData? map)
    {
        bool redPoisoned = monster.Poison.HasFlag(PoisonType.Red);
        bool greenPoisoned = monster.Poison.HasFlag(PoisonType.Green);
        if (greenPoisoned) _greenPoisoned.Remove(monster.Id);
        if (redPoisoned) _redPoisoned.Remove(monster.Id);

        var now = GameClock.UtcNow;
        bool greenOk = !greenPoisoned &&
                       (!_greenPoisoned.TryGetValue(monster.Id, out var gUntil) || now >= gUntil) &&
                       AmuletCount(GreenPoisonAmulet) >= 1;
        bool redOk = !redPoisoned &&
                     (!_redPoisoned.TryGetValue(monster.Id, out var rUntil) || now >= rUntil) &&
                     AmuletCount(RedPoisonAmulet) >= 1;

        uint id = monster.Id;
        if (greenOk)
            return RangedCast(Spell.Poisoning, monster, current, map, GreenPoisonAmulet,
                onCast: () => _greenPoisoned[id] = GameClock.UtcNow + TimeSpan.FromSeconds(8));
        if (redOk)
            return RangedCast(Spell.Poisoning, monster, current, map, RedPoisonAmulet,
                onCast: () => _redPoisoned[id] = GameClock.UtcNow + TimeSpan.FromSeconds(8));
        return null;
    }

    protected override async Task AttackMonsterAsync(TrackedObject monster, Point current)
    {
        if (monster.Dead || monster.Hidden) return;

        if (await SupportGroupAsync(current))
            return;

        if (await MaintainSelfAsync(current))
            return;

        if (monster.AI == 3)
        {
            await base.AttackMonsterAsync(monster, current);
            return;
        }

        var map = Client.CurrentMap;
        int dist = Functions.MaxDistance(current, monster.Location);
        bool dangerous = IsDangerous(monster);

        if (dangerous && await TryControlAsync(monster, current, map))
            return;

        var options = new List<SkillOption?>();
        if (dist <= 1)
            options.Add(PlainAttackOption(current, monster));

        options.Add(RangedCast(Spell.SoulFireBall, monster, current, map, PlainAmulet));
        options.Add(PoisonOption(monster, current, map));
        options.Add(RangedCast(Spell.Plague, monster, current, map, PlainAmulet));
        if (dangerous)
            options.Add(RangedCast(Spell.Curse, monster, current, map, PlainAmulet));
        // PoisonCloud needs 5 plain amulets AND 5 poison amulets equipped together, which the single
        // amulet slot cannot satisfy, so it is deliberately not offered.

        await UseBestAttackAsync(monster, options);
    }

    protected override async Task<bool> MoveToTargetAsync(MapData map, Point current, TrackedObject target, int radius = 1)
    {
        if (target.Type != ObjectType.Monster)
            return await base.MoveToTargetAsync(map, current, target, radius);
        if (target.Dead || target.Hidden)
            return false;
        if (target.AI == 3)
            return await base.MoveToTargetAsync(map, current, target, radius);
        await EnsureSummonsAsync(current);
        var soulFire = GetMagic(Spell.SoulFireBall) ?? GetMagic(Spell.Poisoning);
        if (soulFire == null || !HasAmulet())
            return await base.MoveToTargetAsync(map, current, target, radius);

        int attackRange = soulFire.Range > 0 ? soulFire.Range : FallbackRange;
        const int retreatRange = 3;
        int dist = Functions.MaxDistance(current, target.Location);
        bool highDamage = IsDangerous(target);
        bool requiresLine = CanFlySpells.List.Contains(soulFire.Spell);
        bool inRange = dist <= attackRange;

        if (requiresLine && inRange && !CanCast(map, current, target.Location))
        {
            var path = await FindBufferedPathAsync(map, current, target.Location, 3);
            if (path.Count > 0)
                return await MovementHelper.MoveAlongPathAsync(Client, path, path[^1]);
            IgnoreMonster(target.Id, TimeSpan.FromSeconds(20));
            return true;
        }

        if (highDamage)
        {
            if (!inRange)
            {
                var path = await FindBufferedPathAsync(map, current, target.Location, 3);
                if (path.Count > 0)
                    return await MovementHelper.MoveAlongPathAsync(Client, path, path[^1]);
                return false;
            }

            if (dist <= retreatRange)
            {
                var safe = GetRetreatPoint(map, current, target, attackRange, retreatRange, requiresLine);
                if (safe != current)
                {
                    var path = await FindBufferedPathAsync(map, current, safe, 0);
                    if (path.Count > 0)
                        return await MovementHelper.MoveAlongPathAsync(Client, path, safe);
                }
                return false;
            }

            return false;
        }

        if (dist > 1)
        {
            var path = await FindBufferedPathAsync(map, current, target.Location, 1);
            return path.Count > 0 && await MovementHelper.MoveAlongPathAsync(Client, path, path[^1]);
        }

        return false;
    }

    protected override async Task BeforeNpcInteractionAsync(Point location, uint npcId, NpcEntry? entry, NpcInteractionType interactionType)
    {
        if (npcId == 0 && interactionType == NpcInteractionType.General)
            _inventoryRefreshInProgress = true;

        await RestSkeletonAsync();
    }

    protected override async Task AfterNpcInteractionAsync(Point location, uint npcId, NpcEntry? entry, NpcInteractionType interactionType)
    {
        if (_skeletonResting && (!_inventoryRefreshInProgress || npcId == 0))
        {
            await Client.ChangePetModeAsync(PetMode.Both);
            _skeletonResting = false;
        }

        if (npcId == 0 && interactionType == NpcInteractionType.General)
            _inventoryRefreshInProgress = false;
    }

    protected override IReadOnlyList<DesiredItem> DesiredItems
    {
        get
        {
            var list = new List<DesiredItem>(base.DesiredItems);

            bool Knows(Spell s) => Client.Magics.Any(m => m.Spell == s);

            // Every one of these consumes plain (shape 0) amulets; the bigger summons take several per cast.
            bool needsPlain = new[]
            {
                Spell.SoulFireBall, Spell.SummonSkeleton, Spell.SummonShinsu, Spell.SummonHolyDeva,
                Spell.SoulShield, Spell.BlessedArmour, Spell.UltimateEnhancer, Spell.Plague,
                Spell.Curse, Spell.TrapHexagon
            }.Any(Knows);
            bool needsPoison = Knows(Spell.Poisoning);

            if (needsPlain)
                list.Add(new DesiredItem(ItemType.Amulet, shape: PlainAmulet, count: 500));

            if (needsPoison)
            {
                list.Add(new DesiredItem(ItemType.Amulet, shape: GreenPoisonAmulet, count: 500));
                list.Add(new DesiredItem(ItemType.Amulet, shape: RedPoisonAmulet, count: 500));
            }

            return list;
        }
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

}
