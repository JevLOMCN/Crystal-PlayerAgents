using Shared;
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;

public sealed class AssassinAI : BaseAI
{
    // Monsters we already tried to Trap, so a failed/unaffordable Trap is not retried forever.
    private readonly HashSet<uint> _trappedIds = new();

    public AssassinAI(GameClient client) : base(client) { }

    protected override double HpPotionWeightFraction => 0.30;
    protected override double MpPotionWeightFraction => 0.30;
    protected override Stat[] OffensiveStats { get; } = new[]
        { Stat.MinDC, Stat.MaxDC, Stat.AttackSpeed, Stat.Accuracy, Stat.Agility };
    protected override Stat[] DefensiveStats { get; } = new[]
        { Stat.MinAC, Stat.MaxAC, Stat.Accuracy, Stat.Agility };

    protected override IEnumerable<Spell> GetAttackSpells()
    {
        Spell[] spells =
        {
            Spell.DoubleSlash, Spell.HeavenlySword, Spell.FlashDash,
            Spell.CrescentSlash, Spell.FireBurst, Spell.PoisonSword
        };
        foreach (var spell in spells)
            if (Client.HasMagic(spell))
                yield return spell;
    }

    /// <summary>PoisonSword (server GetPoison(1)) consumes an equipped Amulet item with Shape 1 or 2.</summary>
    private bool HasPoisonAmulet()
    {
        var eq = Client.Equipment;
        if (eq == null) return false;
        foreach (var item in eq)
        {
            if (item?.Info == null || item.Info.Type != ItemType.Amulet) continue;
            if (item.Count < 1) continue;
            if (item.Info.Shape == 1 || item.Info.Shape == 2) return true;
        }
        return false;
    }

    private static bool InStraightLine(Point from, Point to)
    {
        int dx = to.X - from.X;
        int dy = to.Y - from.Y;
        return dx == 0 || dy == 0 || Math.Abs(dx) == Math.Abs(dy);
    }

    private bool IsDangerous(TrackedObject monster, Point current)
        => Client.MonsterDeathScore(monster.Name) > 0 ||
           HpPercent < 50 ||
           CountMonstersNear(current, 3) >= 3;

    protected override async Task AttackMonsterAsync(TrackedObject monster, Point current)
    {
        int dist = Functions.MaxDistance(current, monster.Location);
        bool dangerous = IsDangerous(monster, current);

        // ---- buffs and utility (one cast per call, then return) -------------------------------
        if (Client.HasMagic(Spell.Haste) && !Client.HasBuff(BuffType.Haste))
        {
            if (await TryCastSelfAsync(Spell.Haste, () => !Client.HasBuff(BuffType.Haste), 0, 4))
                return;
        }

        if (Client.HasMagic(Spell.LightBody) &&
            await TryCastSelfAsync(Spell.LightBody, () => !Client.HasBuff(BuffType.LightBody), 30, 8))
            return;

        // SwiftFeet is a movement buff: use it when we are hurt and may need to run.
        if (HpPercent < 40 && Client.HasMagic(Spell.SwiftFeet) &&
            await TryCastSelfAsync(Spell.SwiftFeet, () => !Client.HasBuff(BuffType.SwiftFeet), 0, 10))
            return;

        // Stealth opening: the next attack from stealth deals bonus damage (server Attack handler).
        if (dangerous && dist >= 1 && !Client.HasBuff(BuffType.MoonLight) && !Client.HasBuff(BuffType.DarkBody))
        {
            if (Client.HasMagic(Spell.MoonLight) &&
                await TryCastSelfAsync(Spell.MoonLight, () => !Client.HasBuff(BuffType.MoonLight), 40, 10))
                return;

            if (!Client.HasMagic(Spell.MoonLight) && Client.HasMagic(Spell.DarkBody) &&
                await TryCastSelfAsync(Spell.DarkBody, () => !Client.HasBuff(BuffType.DarkBody), 40, 10,
                    monster.Location, monster.Id))
                return;
        }

        // Trap: immobilise a dangerous monster once (server Trap needs a monster target within range).
        if (dangerous && dist >= 1 && !_trappedIds.Contains(monster.Id) && Client.HasMagic(Spell.Trap))
        {
            var trapMagic = GetMagic(Spell.Trap);
            int trapRange = trapMagic == null ? 0 : trapMagic.Range;
            if (trapRange > 0 && dist <= trapRange)
            {
                var trap = CastOption(Spell.Trap, monster, current);
                if (trap != null)
                {
                    _trappedIds.Add(monster.Id);
                    if (_trappedIds.Count > 500) _trappedIds.Clear();
                    await trap.Execute();
                    return;
                }
            }
        }

        // ---- DoubleSlash toggle (keep: AI type 3 monsters are fought without it) ---------------
        bool useDoubleSlash = false;
        if (Client.HasMagic(Spell.DoubleSlash))
        {
            if (monster.AI == 3)
            {
                if (Client.IsToggled(Spell.DoubleSlash) || Client.DoubleSlash)
                    await Client.ToggleSpellAsync(Spell.DoubleSlash, false);
            }
            else
            {
                if (!Client.IsToggled(Spell.DoubleSlash) && !Client.DoubleSlash)
                    await Client.ToggleSpellAsync(Spell.DoubleSlash, true);
                useDoubleSlash = Client.IsToggled(Spell.DoubleSlash) || Client.DoubleSlash;
            }
        }

        // ---- attack candidates ---------------------------------------------------------------
        bool straight = InStraightLine(current, monster.Location);
        int adjacent = CountMonstersNear(current, 1);
        var options = new List<SkillOption?>();

        // FlashDash (Magic packet, server FlashDash): dashes along our facing direction then strikes
        // the next cell, so the target must be in a straight line with a clear cell between us.
        SkillOption? flash = null;
        if (straight && dist >= 1 && dist <= 2 && Client.HasMagic(Spell.FlashDash))
        {
            bool clear = true;
            if (dist == 2)
            {
                var mid = new Point((current.X + monster.Location.X) / 2, (current.Y + monster.Location.Y) / 2);
                var map = Client.CurrentMap;
                clear = map != null && map.IsWalkable(mid.X, mid.Y) && CountMonstersNear(mid, 0) == 0;
            }
            if (clear)
                flash = CastOption(Spell.FlashDash, monster, current);
        }

        // Out of melee reach: close the gap with FlashDash if possible, otherwise fall through.
        if (dist >= 2 && flash != null)
        {
            await flash.Execute();
            return;
        }

        options.Add(PlainAttackOption(current, monster));

        if (useDoubleSlash)
            options.Add(AttackPacketOption(Spell.DoubleSlash, current, monster));

        if (dist <= 1)
            options.Add(flash);

        if (Client.HasMagic(Spell.HeavenlySword) && straight)
        {
            var hs = GetMagic(Spell.HeavenlySword);
            int hsRange = hs == null || hs.Range < 1 ? 1 : hs.Range;
            if (dist <= hsRange)
                options.Add(CastOption(Spell.HeavenlySword, monster, current));
        }

        if (dist <= 1)
        {
            if (adjacent >= 2 && Client.HasMagic(Spell.CrescentSlash))
                options.Add(CastOption(Spell.CrescentSlash, monster, current, null, true));

            if ((adjacent >= 2 || dangerous) && Client.HasMagic(Spell.FireBurst))
                options.Add(CastOption(Spell.FireBurst, monster, current, null, true));

            // PoisonSword consumes a poison amulet equipped in the server (GetPoison); skip otherwise.
            if (Client.HasMagic(Spell.PoisonSword) && HasPoisonAmulet())
                options.Add(CastOption(Spell.PoisonSword, monster, current, null, true));
        }

        if (!await UseBestAttackAsync(monster, options))
            await AttackWithSpellAsync(current, monster, Spell.None);
    }
}
