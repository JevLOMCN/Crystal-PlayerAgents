using Shared;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;

/// <summary>
/// Warrior bot. Nothing database specific is hardcoded: a skill is used when the server told us we know it
/// and it is ready/affordable (ClientMagic level, cost, range, delay). Which attack is best is learned
/// through BaseAI.UseBestAttackAsync from the shared SkillStatsMemoryBank.
///
/// Packet types (verified against Server\MirObjects\HumanObject.cs):
///  - Attack packet carrying a spell: Slaying (L2898), Thrusting/FlamingSword (L2919), HalfMoon/CrossHalfMoon (L2929),
///    TwinDrakeBlade (L2940). HalfMoon/CrossHalfMoon/Thrusting are not gated by a toggle server side for the attack itself.
///  - SpellToggle packet: Thrusting, TwinDrakeBlade (arms, costs MP, L8526), FlamingSword (arms, L8538), CounterAttack (L8550).
///  - Magic packet: ShoulderDash (L3577), LionRoar (L3616), Entrapment (L3626), BladeAvalanche (L3629), SlashingBurst (L3632),
///    Rage (L3635), ProtectionField (L3650), Fury (L3548), ImmortalSkin (L3551).
/// </summary>
public sealed class WarriorAI : BaseAI
{
    public WarriorAI(GameClient client) : base(client) { }

    protected override double HpPotionWeightFraction => 0.40;
    protected override double MpPotionWeightFraction => 0.20;
    protected override Stat[] OffensiveStats { get; } = new[]
        { Stat.MinDC, Stat.MaxDC, Stat.AttackSpeed, Stat.Accuracy, Stat.Agility };
    protected override Stat[] DefensiveStats { get; } = new[]
        { Stat.MinAC, Stat.MaxAC, Stat.Accuracy, Stat.Agility };

    // Armed state of the one-shot attack modifiers. The server consumes them on the next Attack packet
    // (and does not tell us for TwinDrakeBlade), so we track it ourselves.
    private bool _twinArmed;
    private bool _flamingArmed;
    private DateTime _nextFlamingTry = DateTime.MinValue;
    private DateTime _nextTwinTry = DateTime.MinValue;
    private DateTime _nextCounterTry = DateTime.MinValue;
    private DateTime _nextEntrapTry = DateTime.MinValue;
    private DateTime _nextDashTry = DateTime.MinValue;

    protected override IEnumerable<Spell> GetAttackSpells()
    {
        if (Client.Slaying)
            yield return Spell.Slaying;
        if (Client.Thrusting)
            yield return Spell.Thrusting;

        // Skills that cost MP per attack; only the minimum cost matters to the potion planner.
        Spell[] costly =
        {
            Spell.HalfMoon, Spell.CrossHalfMoon, Spell.TwinDrakeBlade, Spell.FlamingSword,
            Spell.BladeAvalanche, Spell.SlashingBurst
        };
        foreach (var spell in costly)
            if (Client.FindMagic(spell) != null)
                yield return spell;
    }

    // ---------------------------------------------------------------------------------------------
    // helpers
    // ---------------------------------------------------------------------------------------------

    private static bool Aligned(Point a, Point b)
    {
        int dx = Math.Abs(a.X - b.X);
        int dy = Math.Abs(a.Y - b.Y);
        return dx == 0 || dy == 0 || dx == dy;
    }

    private bool InMagicRange(Spell spell, int distance)
    {
        var magic = Client.FindMagic(spell);
        if (magic == null) return false;
        return magic.Range == 0 || distance <= magic.Range;
    }

    private bool IsMonsterAt(Point p, uint exceptId = 0)
        => Client.TrackedObjects.Values.Any(o => o.Type == ObjectType.Monster && !o.Dead && !o.Tamed &&
                                                 o.Id != exceptId && o.Location == p);

    private bool IsHostileAt(Point p)
        => Client.TrackedObjects.Values.Any(o => o.Type == ObjectType.Monster && !o.Dead && !o.Tamed &&
                                                 !string.IsNullOrEmpty(o.Name) && o.Location == p);

    /// <summary>Hostile monsters standing in the cells HalfMoon hits (excluding the cell in front, hit by the normal swing).</summary>
    private int CountHalfMoonVictims(Point current, MirDirection facing)
    {
        // Server: starts at PreviousDir(facing), walks 4 directions, skips the front cell.
        int count = 0;
        var d = Functions.PreviousDir(facing);
        for (int i = 0; i < 4; i++)
        {
            if (d != facing && IsHostileAt(Functions.PointMove(current, d, 1)))
                count++;
            d = Functions.NextDir(d);
        }
        return count;
    }

    /// <summary>Hostile monsters in all eight neighbouring cells except the front one.</summary>
    private int CountCrossHalfMoonVictims(Point current, MirDirection facing)
    {
        int count = 0;
        var d = facing;
        for (int i = 0; i < 8; i++)
        {
            if (d != facing && IsHostileAt(Functions.PointMove(current, d, 1)))
                count++;
            d = Functions.NextDir(d);
        }
        return count;
    }

    // ---------------------------------------------------------------------------------------------
    // main fight routine: exactly one attack/cast per call
    // ---------------------------------------------------------------------------------------------

    protected override async Task AttackMonsterAsync(TrackedObject monster, Point current)
    {
        int dist = Functions.MaxDistance(current, monster.Location);
        var facing = Functions.DirectionFromPoint(current, monster.Location);
        var now = GameClock.UtcNow;

        // ---- situation assessment (all relative, nothing database specific) ----
        int maxHp = Math.Max(1, Client.GetMaxHP());
        int avgAC = (Client.GetStatTotal(Stat.MinAC) + Client.GetStatTotal(Stat.MaxAC)) / 2;
        int monsterDmg = Client.MonsterMemory.GetDamage(monster.Name);
        bool dangerous = monsterDmg > 0 && monsterDmg - avgAC > maxHp / 6;
        int adjacent = CountMonstersNear(current, 1);
        int nearby = CountMonstersNear(current, 3);
        bool lowHp = HpPercent < 50;
        bool pressure = dangerous || nearby >= 2 || HpPercent < 60;

        // ---- toggles that do not use the global spell delay ----
        if (Client.HasMagic(Spell.Thrusting) && !Client.Thrusting)
            await Client.ToggleSpellAsync(Spell.Thrusting, true);

        // CounterAttack: armed through SpellToggle, defensive.
        if ((lowHp || adjacent >= 3 || (dangerous && HpPercent < 75)) &&
            now >= _nextCounterTry && !Client.HasBuff(BuffType.CounterAttack) &&
            Client.IsSpellReady(Spell.CounterAttack))
        {
            _nextCounterTry = now.AddSeconds(8);
            await Client.ToggleSpellAsync(Spell.CounterAttack, true);
        }

        // FlamingSword: server replies S.SpellToggle(true) on arming and S.SpellToggle(false) on expiry, but it
        // does not tell us when an attack consumes it, so _flamingArmed is cleared when we use it.
        if (_flamingArmed && !Client.IsToggled(Spell.FlamingSword))
            _flamingArmed = false; // expired server side
        if (!_flamingArmed && now >= _nextFlamingTry && Client.FindMagic(Spell.FlamingSword) != null &&
            Client.IsSpellReady(Spell.FlamingSword) && MpPercent >= 30 && dist <= 2)
        {
            // The server refuses to re-arm for a while after arming (separate from ClientMagic.Delay), so throttle.
            _nextFlamingTry = now.AddSeconds(11);
            await Client.ToggleSpellAsync(Spell.FlamingSword, true);
            _flamingArmed = true;
        }

        // TwinDrakeBlade: armed through SpellToggle, stays armed until the next attack that uses it.
        if (!_twinArmed && now >= _nextTwinTry && Client.FindMagic(Spell.TwinDrakeBlade) != null &&
            Client.IsSpellReady(Spell.TwinDrakeBlade) && MpPercent >= 30 && dist <= 2)
        {
            _nextTwinTry = now.AddSeconds(4);
            await Client.ToggleSpellAsync(Spell.TwinDrakeBlade, true);
            _twinArmed = true;
        }

        // ---- defensive / utility casts (Magic packets, use the global spell delay) ----
        if (lowHp || (dangerous && HpPercent < 75))
        {
            if (await TryCastSelfAsync(Spell.ImmortalSkin, () => !Client.HasBuff(BuffType.ImmortalSkin), 0, 8))
                return;
        }

        if (adjacent >= 3 || (dangerous && adjacent >= 1 && HpPercent < 60))
        {
            if (await TryCastSelfAsync(Spell.LionRoar, () => CountMonstersNear(Client.CurrentLocation, 1) >= 2, 0, 4))
                return;
        }

        // Entrapment pulls a distant (dangerous or ranged) monster next to us.
        if (dist >= 2 && now >= _nextEntrapTry && (dangerous || nearby <= 1) &&
            InMagicRange(Spell.Entrapment, dist) && Client.IsSpellReady(Spell.Entrapment))
        {
            _nextEntrapTry = now.AddSeconds(6);
            await CastAttackSpellAsync(Spell.Entrapment, monster, current, monster.Location);
            return;
        }

        // Buffs: always when mana is plentiful, otherwise when the fight is dangerous.
        int buffMinMp = pressure ? 15 : 70;
        if (await TryCastSelfAsync(Spell.ProtectionField, () => !Client.HasBuff(BuffType.ProtectionField), pressure ? 15 : 80))
            return;
        if (await TryCastSelfAsync(Spell.Rage, () => !Client.HasBuff(BuffType.Rage), buffMinMp))
            return;
        if (await TryCastSelfAsync(Spell.Fury, () => !Client.HasBuff(BuffType.Fury), buffMinMp))
            return;

        // Gap closer: ShoulderDash along a clear straight line (it moves us up to a few cells and pushes the target).
        if (dist >= 2 && dist <= 3 && now >= _nextDashTry && Aligned(current, monster.Location) &&
            InMagicRange(Spell.ShoulderDash, dist) && Client.IsSpellReady(Spell.ShoulderDash) &&
            Client.CanWalk(facing))
        {
            bool clear = true;
            for (int i = 1; i < dist; i++)
                if (IsMonsterAt(Functions.PointMove(current, facing, i), monster.Id))
                    clear = false;
            if (clear)
            {
                _nextDashTry = now.AddSeconds(3);
                await CastAttackSpellAsync(Spell.ShoulderDash, monster, current, monster.Location);
                return;
            }
        }

        // ---- attack candidates: learned, not hardcoded ----
        var options = new List<SkillOption?> { PlainAttackOption(current, monster) };

        if (Client.Slaying)
            options.Add(AttackPacketOption(Spell.Slaying, current, monster));

        if (Client.Thrusting)
        {
            bool thrust = false;
            if (dist == 2)
            {
                thrust = true;
            }
            else if (dist == 1)
            {
                var behind = Functions.PointMove(monster.Location, facing, 1);
                thrust = Client.TrackedObjects.Values.Any(o => o.Location == behind && o.Id != monster.Id);
            }
            if (thrust)
                options.Add(AttackPacketOption(Spell.Thrusting, current, monster));
        }

        if (dist == 1)
        {
            if (Client.FindMagic(Spell.HalfMoon) != null && CountHalfMoonVictims(current, facing) >= 1)
                options.Add(AttackPacketOption(Spell.HalfMoon, current, monster));
            if (Client.FindMagic(Spell.CrossHalfMoon) != null && CountCrossHalfMoonVictims(current, facing) >= 1)
                options.Add(AttackPacketOption(Spell.CrossHalfMoon, current, monster));
        }

        SkillOption? flaming = null;
        if (_flamingArmed && dist == 1)
        {
            var opt = AttackPacketOption(Spell.FlamingSword, current, monster);
            if (opt != null)
            {
                var inner = opt.Execute;
                opt.Execute = async () => { _flamingArmed = false; await inner(); };
                flaming = opt;
            }
        }
        options.Add(flaming);

        SkillOption? twin = null;
        if (_twinArmed && dist == 1)
        {
            var opt = AttackPacketOption(Spell.TwinDrakeBlade, current, monster);
            if (opt != null)
            {
                var inner = opt.Execute;
                opt.Execute = async () => { _twinArmed = false; await inner(); };
                twin = opt;
            }
            else
            {
                _twinArmed = false; // cannot afford it now, arm again later
            }
        }
        options.Add(twin);

        // Magic packet attacks. The server applies them in the facing direction, so the target must line up.
        if (dist <= 2 && Aligned(current, monster.Location))
        {
            if (InMagicRange(Spell.BladeAvalanche, dist))
                options.Add(CastOption(Spell.BladeAvalanche, monster, current));
            if (InMagicRange(Spell.SlashingBurst, dist))
                options.Add(CastOption(Spell.SlashingBurst, monster, current));
        }

        await UseBestAttackAsync(monster, options);
    }
}
