using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

/// <summary>What one NPC dialog button did when a bot pressed it. Stored inside that NPC's own file.</summary>
public sealed class NpcButtonEntry
{
    /// <summary>Buttons pressed in order, starting at the NPC's main page: "@Main>@Teleport>@Confirm".</summary>
    public string Path { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;

    /// <summary>Teleport, Page (opened another page), Info (text only), or Nothing.</summary>
    public string Outcome { get; set; } = string.Empty;

    public string? DestMap { get; set; }
    public int? DestX { get; set; }
    public int? DestY { get; set; }
    public int? GoldCost { get; set; }
    public int? MinLevel { get; set; }
    /// <summary>What the NPC said (first words of the page), including refusals.</summary>
    public string? Message { get; set; }
    /// <summary>How many times using this teleport later failed (refused, NPC gone...).</summary>
    public int Failures { get; set; }
    /// <summary>Level and gold of the bot that last pressed this button, so a refusal can be retried by a better-off bot.</summary>
    public int? TriedLevel { get; set; }
    public long? TriedGold { get; set; }
    /// <summary>How many times the button has been pressed to learn what it does.</summary>
    public int Attempts { get; set; }
    public DateTime TimeUtc { get; set; } = DateTime.UtcNow;
}

/// <summary>
/// The button part of the NPC memory. Bots press every button of an NPC once and record what happened in that NPC's
/// file (<see cref="NpcEntry.Buttons"/>); buttons that moved the player are teleports and become routes for the
/// travel planner, with their gold cost and level requirement when the NPC told us (or the gold actually left
/// the purse).
/// </summary>
public sealed class NpcButtonMemoryBank
{
    public const string TeleportOutcome = "Teleport";

    /// <summary>Shared by all agents in the process; set once at startup.</summary>
    public static NpcButtonMemoryBank? Instance { get; set; }

    private static readonly ConcurrentDictionary<string, DateTime> Claims = new();
    private static readonly TimeSpan ClaimTime = TimeSpan.FromMinutes(5);

    private readonly NpcMemoryBank _npcs;

    public NpcButtonMemoryBank(NpcMemoryBank npcs)
    {
        _npcs = npcs;
    }

    private static string NpcKey(NpcEntry n) => $"{n.Name}|{n.MapFile}|{n.X}|{n.Y}";

    /// <summary>The stored NPC for a (possibly temporary) description of it, so changes land in its file.</summary>
    private NpcEntry? Live(NpcEntry npc) => _npcs.Find(npc.Name, npc.MapFile, npc.X, npc.Y);

    /// <summary>Stops two bots from working through the same NPC at the same time.</summary>
    public static bool TryClaim(NpcEntry npc)
    {
        string key = NpcKey(npc);
        var now = DateTime.UtcNow;
        if (Claims.TryGetValue(key, out var until) && until > now) return false;
        Claims[key] = now + ClaimTime;
        return true;
    }

    public static void ReleaseClaim(NpcEntry npc) => Claims.TryRemove(NpcKey(npc), out _);

    public bool IsExplored(NpcEntry npc) => (Live(npc) ?? npc).ButtonsExplored;

    private static readonly Regex RefusalWords = new(
        @"sorry|not enough|cannot|can't|can not|unable|insufficient|require|need|too low|too weak|only|must",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private const int MaxLearningAttempts = 4;

    /// <summary>
    /// True when a button that did nothing useful for an earlier bot (refused for gold or level, or just no answer)
    /// is worth pressing again by a bot that now meets the requirement, or is clearly better off than the last one.
    /// </summary>
    public static bool CanRetry(NpcButtonEntry b, int level, long gold)
    {
        if (b.Outcome == TeleportOutcome || b.Outcome == "Page") return false;
        if (b.Attempts >= MaxLearningAttempts) return false;
        bool refusal = b.GoldCost.HasValue || b.MinLevel.HasValue ||
                       (b.Message != null && RefusalWords.IsMatch(b.Message));
        if (!refusal) return false;

        if (b.GoldCost.HasValue && gold < b.GoldCost.Value) return false;
        if (b.MinLevel.HasValue && level < b.MinLevel.Value) return false;

        // requirement known and now met: retry unless this very bot-state already failed it
        bool richer = gold > (b.TriedGold ?? 0);
        bool higher = level > (b.TriedLevel ?? 0);
        if (b.GoldCost.HasValue || b.MinLevel.HasValue)
            return (b.TriedGold ?? 0) < (b.GoldCost ?? 0) || (b.TriedLevel ?? 0) < (b.MinLevel ?? 0) || b.Attempts < 2;

        // reason unknown: only try again when the new bot has clearly more to offer
        return (higher && level >= (b.TriedLevel ?? 0) + 5) || (richer && gold >= (b.TriedGold ?? 0) * 2 + 1000);
    }

    /// <summary>True when this NPC has a refused button that a bot of this level and gold should try again.</summary>
    public bool HasRetryable(NpcEntry npc, int level, long gold)
    {
        var live = Live(npc);
        if (live?.Buttons == null) return false;
        lock (live.Buttons) return live.Buttons.Any(b => CanRetry(b, level, gold));
    }

    public NpcButtonEntry? Find(NpcEntry npc, string path)
    {
        var live = Live(npc);
        if (live?.Buttons == null) return null;
        lock (live.Buttons) return live.Buttons.FirstOrDefault(b => b.Path == path);
    }

    public void MarkExplored(NpcEntry npc)
    {
        var live = Live(npc);
        if (live == null || live.ButtonsExplored) return;
        live.ButtonsExplored = true;
        _npcs.Save(live);
    }

    /// <summary>Adds or replaces what we know about one button.</summary>
    public void Record(NpcEntry npc, NpcButtonEntry result)
    {
        var live = Live(npc);
        if (live == null) return;
        result.TimeUtc = DateTime.UtcNow;
        live.Buttons ??= new List<NpcButtonEntry>();
        lock (live.Buttons)
        {
            live.Buttons.RemoveAll(b => b.Path == result.Path);
            live.Buttons.Add(result);
        }
        _npcs.Save(live);
    }

    /// <summary>A teleport we used turned out not to work (refused, too poor, too low level...).</summary>
    public void NoteFailure(NpcEntry npc, string path, string? message, int? minLevel, int? gold)
    {
        var live = Live(npc);
        if (live?.Buttons == null) return;
        lock (live.Buttons)
        {
            var e = live.Buttons.FirstOrDefault(b => b.Path == path);
            if (e == null) return;
            e.Failures++;
            if (!string.IsNullOrEmpty(message)) e.Message = message;
            if (minLevel.HasValue) e.MinLevel = minLevel;
            if (gold.HasValue) e.GoldCost = gold;
        }
        _npcs.Save(live);
    }

    /// <summary>Resets the failure count after a teleport works again, and keeps the real price.</summary>
    public void NoteSuccess(NpcEntry npc, string path, int? goldSpent)
    {
        var live = Live(npc);
        if (live?.Buttons == null) return;
        bool changed = false;
        lock (live.Buttons)
        {
            var e = live.Buttons.FirstOrDefault(b => b.Path == path);
            if (e == null) return;
            if (e.Failures != 0) { e.Failures = 0; changed = true; }
            if (goldSpent.HasValue && goldSpent.Value > 0 && e.GoldCost != goldSpent)
            {
                e.GoldCost = goldSpent;
                changed = true;
            }
        }
        if (changed) _npcs.Save(live);
    }

    private IEnumerable<(NpcEntry Npc, NpcButtonEntry Button)> Teleports()
    {
        foreach (var npc in _npcs.GetAll())
        {
            if (npc.Buttons == null) continue;
            List<NpcButtonEntry> buttons;
            lock (npc.Buttons) buttons = npc.Buttons.ToList();
            foreach (var b in buttons)
                if (b.Outcome == TeleportOutcome && !string.IsNullOrEmpty(b.DestMap))
                    yield return (npc, b);
        }
    }

    /// <summary>Every destination map reachable by an NPC teleport (so the bots know those maps exist).</summary>
    public IReadOnlyList<string> GetTeleportMaps() =>
        Teleports().Select(t => t.Button.DestMap!).Distinct().ToList();

    public static string EdgeKey(NpcEntry npc, NpcButtonEntry b) => $"{npc.MapFile}:{npc.X}:{npc.Y}:{b.Path}";

    /// <summary>
    /// Teleports a player of this level, carrying this much gold, can use right now, as map-to-map routes for the
    /// travel planner. Teleports that need more gold or a higher level than the player has are left out.
    /// </summary>
    public List<MapMovementEntry> GetTeleportRoutes(int level, uint gold, Func<string, bool> isBlocked)
    {
        var routes = new List<MapMovementEntry>();
        foreach (var (npc, b) in Teleports())
        {
            if (b.Failures >= 3) continue;
            if (b.MinLevel.HasValue && level < b.MinLevel.Value) continue;
            if (b.GoldCost.HasValue && gold < (uint)b.GoldCost.Value) continue;
            if (isBlocked(EdgeKey(npc, b))) continue;
            routes.Add(new MapMovementEntry
            {
                SourceMap = npc.MapFile,
                SourceX = npc.X,
                SourceY = npc.Y,
                DestinationMap = b.DestMap!,
                DestinationX = b.DestX ?? 0,
                DestinationY = b.DestY ?? 0,
                NpcName = npc.Name,
                NpcPath = b.Path,
                GoldCost = b.GoldCost,
                MinLevel = b.MinLevel
            });
        }
        return routes;
    }
}

/// <summary>Reads costs and requirements out of NPC text, without assuming any particular wording of one server.</summary>
public static class NpcText
{
    private static readonly Regex GoldRegex = new(
        @"(\d[\d,\.]*)\s*(k)?\s*(?:gold|gp|g)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LevelBefore = new(
        @"(?:level|lvl|lv)\.?\s*(?:of\s*|:\s*)?(\d{1,3})", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex LevelAfter = new(
        @"(\d{1,3})\s*\+?\s*(?:level|lvl|lv)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex Markup = new(@"<([^<>/]+)/@[^>]*>|<[^<>]*>|\{[^{}]*\}", RegexOptions.Compiled);

    /// <summary>Page text with the button markup replaced by the button labels.</summary>
    public static string Plain(IEnumerable<string> lines) =>
        string.Join(" ", lines.Select(l => Markup.Replace(l, m => m.Groups[1].Success ? m.Groups[1].Value : string.Empty)))
            .Trim();

    public static int? ParseGold(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var m = GoldRegex.Match(text);
        if (!m.Success) return null;
        string digits = m.Groups[1].Value.Replace(",", string.Empty);
        if (digits.Contains('.')) digits = digits.Split('.')[0];
        if (!double.TryParse(digits, out var value)) return null;
        if (m.Groups[2].Success) value *= 1000;
        return value is > 0 and < int.MaxValue ? (int)value : null;
    }

    public static int? ParseLevel(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var m = LevelBefore.Match(text);
        if (!m.Success) m = LevelAfter.Match(text);
        return m.Success && int.TryParse(m.Groups[1].Value, out var v) && v > 0 ? v : null;
    }
}
