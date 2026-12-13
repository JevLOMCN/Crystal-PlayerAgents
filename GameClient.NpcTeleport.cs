using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Learning what NPC buttons do (above all teleports) and using what has been learned. A bot presses each button of
/// an NPC, watches whether it was moved, whether gold left the purse and what the NPC said, and writes the result to
/// the shared <see cref="NpcButtonMemoryBank"/>. Teleports found this way become routes for the travel planner.
/// </summary>
public sealed partial class GameClient
{
    private const int MaxNpcExploreDepth = 3;
    private const int MaxButtonsPerPage = 25;
    private const int NpcClickTimeoutMs = 3000;
    private const int TeleportJumpCells = 8;   // moving this far at once, on the same map, counts as a teleport

    // Keys the server's merchant scripts use (buy/sell/repair/storage...); the shopping code already handles those.
    private static readonly HashSet<string> MerchantKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "@BUY", "@SELL", "@BUYSELL", "@BUYNEW", "@BUYSELLNEW", "@PEARLBUY", "@BUYBACK", "@BUYUSED",
        "@REPAIR", "@SREPAIR", "@STORAGE", "@CONSIGN", "@MARKET", "@COLLECT", "@GUILDCREATE"
    };

    // Keys that only close the dialog or go back to the first page: pressing them teaches nothing.
    private static readonly HashSet<string> NavigationKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "@EXIT", "@CLOSE", "@MAIN", "@BACK"
    };

    private List<string>? _npcChatCapture;
    private readonly ConcurrentDictionary<string, DateTime> _blockedNpcTeleports = new();

    /// <summary>Called for every chat line: collects what an NPC tells us in chat while a button is being pressed.</summary>
    private void CaptureNpcChat(string message)
    {
        var capture = _npcChatCapture;
        if (capture == null || string.IsNullOrEmpty(message)) return;
        lock (capture) capture.Add(message);
    }

    public bool IsNpcTeleportBlocked(string edgeKey) =>
        _blockedNpcTeleports.TryGetValue(edgeKey, out var until) && until > DateTime.UtcNow;

    public void BlockNpcTeleport(string edgeKey, TimeSpan duration) =>
        _blockedNpcTeleports[edgeKey] = DateTime.UtcNow + duration;

    /// <summary>Everything we saw after pressing one button.</summary>
    private sealed class NpcClick
    {
        public NpcDialogPage? Page;
        public bool Teleported;
        public string? DestMap;
        public Point DestLocation;
        public int GoldSpent;
        public List<string> Messages = new();

        /// <summary>The NPC's words: the page text plus any chat lines sent in reply.</summary>
        public string Text
        {
            get
            {
                var parts = new List<string>();
                if (Page != null) parts.Add(NpcText.Plain(Page.Lines));
                parts.AddRange(Messages);
                return string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p))).Trim();
            }
        }
    }

    private static bool IsMerchantKey(string key) => MerchantKeys.Contains(key);

    private async Task<NpcClick> ClickNpcKeyAsync(NPCInteraction interaction, string key)
    {
        var click = new NpcClick();
        string? startMap = _currentMapFile;
        var startLocation = _currentLocation;
        uint startGold = _gold;

        var messages = new List<string>();
        _npcChatCapture = messages;
        try
        {
            using var cts = new CancellationTokenSource(NpcClickTimeoutMs);
            try
            {
                click.Page = await interaction.SelectAsync(key, cts.Token);
            }
            catch (OperationCanceledException)
            {
                // a teleport usually closes the dialog without any page text
            }

            await Task.Delay(600);   // give a teleport time to arrive
            click.Teleported = !string.Equals(_currentMapFile, startMap, StringComparison.OrdinalIgnoreCase) ||
                               Functions.MaxDistance(_currentLocation, startLocation) > TeleportJumpCells;
            if (click.Teleported)
            {
                await Task.Delay(700);   // let the new map and our position settle
                click.DestMap = Path.GetFileNameWithoutExtension(_currentMapFile ?? string.Empty);
                click.DestLocation = _currentLocation;
            }
            click.GoldSpent = startGold > _gold ? (int)Math.Min(int.MaxValue, startGold - _gold) : 0;
        }
        finally
        {
            _npcChatCapture = null;
            lock (messages) click.Messages.AddRange(messages);
        }
        return click;
    }

    /// <summary>Opens the NPC's first page.</summary>
    private async Task<NpcDialogPage?> OpenNpcMainPageAsync(NPCInteraction interaction)
    {
        using var cts = new CancellationTokenSource(NpcClickTimeoutMs);
        try
        {
            return await interaction.BeginAsync(cts.Token);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>
    /// The server only accepts a button that is on the page currently shown, so to reach a deeper page we open the
    /// first page and press the buttons of the path in order. Returns the page we end up on.
    /// </summary>
    private async Task<NpcDialogPage?> ReplayNpcPathAsync(NPCInteraction interaction, IReadOnlyList<string> path)
    {
        var page = await OpenNpcMainPageAsync(interaction);
        for (int i = 1; i < path.Count && page != null; i++)
        {
            using var cts = new CancellationTokenSource(NpcClickTimeoutMs);
            try
            {
                page = await interaction.SelectAsync(path[i], cts.Token);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
        }
        return page;
    }

    private enum NpcExploreResult { Done, Teleported, Aborted }

    /// <summary>Nearest NPC whose buttons have not all been tried yet.</summary>
    public bool TryFindNearestButtonUnexploredNpc(int maxDistance, out uint id, out Point location, out NpcEntry? entry)
    {
        id = 0;
        location = default;
        entry = null;
        var bank = NpcButtonMemoryBank.Instance;
        if (bank == null || string.IsNullOrEmpty(_currentMapFile)) return false;

        int bestDist = int.MaxValue;
        foreach (var e in _npcMemory.GetAll())
        {
            if (IsNpcIgnored(e)) continue;
            if (bank.IsExplored(e) && !bank.HasRetryable(e, _level, _gold)) continue;

            int dist = GetNpcTravelDistance(e, Math.Min(maxDistance, bestDist));
            if (dist > maxDistance || dist >= bestDist) continue;
            bestDist = dist;
            entry = e;
            location = new Point(e.X, e.Y);
        }

        if (entry == null) return false;
        foreach (var kv in _npcEntries)
        {
            if (kv.Value == entry) { id = kv.Key; break; }
        }
        return true;
    }

    /// <summary>
    /// Presses every button of this NPC that has not been tried (following pages that open further pages) and
    /// records the results. Stops as soon as a button teleports us, since the rest are then out of reach; the
    /// next visit carries on with the untried buttons. Returns true when every button has been tried.
    /// </summary>
    public async Task<bool> ExploreNpcButtonsAsync(uint npcId, NpcEntry entry)
    {
        var bank = NpcButtonMemoryBank.Instance;
        if (bank == null) return false;

        BeginTransaction(npcId, entry);
        try
        {
            var interaction = _npcInteraction;
            if (interaction == null) return false;
            var main = await OpenNpcMainPageAsync(interaction);
            if (main == null) return false;

            var result = await ExploreNpcPageAsync(entry, interaction, main, new List<string> { "@Main" }, 0, bank);
            if (result == NpcExploreResult.Done)
            {
                bank.MarkExplored(entry);
                Log($"Finished trying the buttons of {entry.Name}");
            }
            return result == NpcExploreResult.Done;
        }
        finally
        {
            EndTransaction();
        }
    }

    private async Task<NpcExploreResult> ExploreNpcPageAsync(NpcEntry entry, NPCInteraction interaction, NpcDialogPage page,
        List<string> path, int depth, NpcButtonMemoryBank bank)
    {
        var buttons = page.Buttons
            .GroupBy(b => b.Key, StringComparer.OrdinalIgnoreCase).Select(g => g.First())
            .Take(MaxButtonsPerPage).ToList();
        string pageText = NpcText.Plain(page.Lines);

        foreach (var button in buttons)
        {
            if (Dead || Disconnected) return NpcExploreResult.Aborted;
            if (IsMerchantKey(button.Key) || NavigationKeys.Contains(button.Key)) continue;

            var childPath = path.Append(button.Key).ToList();
            string pathText = string.Join(">", childPath);
            var known = bank.Find(entry, pathText);
            NpcClick? click = null;

            if (known == null || NpcButtonMemoryBank.CanRetry(known, _level, _gold))
            {
                int attempts = known?.Attempts ?? 0;
                // only a button on the page being shown can be pressed, so get back to this page first
                if (await ReplayNpcPathAsync(interaction, path) == null) return NpcExploreResult.Aborted;

                uint goldBefore = _gold;
                ushort levelBefore = _level;
                click = await ClickNpcKeyAsync(interaction, button.Key);
                known = RecordNpcClick(bank, entry, pathText, button, pageText, click, attempts + 1, levelBefore, goldBefore);
                if (click.Teleported)
                {
                    Log($"{entry.Name}: '{button.Text}' teleported me to {click.DestMap} ({click.DestLocation.X},{click.DestLocation.Y})" +
                        (known.GoldCost.HasValue ? $", costs {known.GoldCost} gold" : string.Empty) +
                        (known.MinLevel.HasValue ? $", needs level {known.MinLevel}" : string.Empty));
                    return NpcExploreResult.Teleported;
                }
            }

            if (known.Outcome == "Page" && depth + 1 < MaxNpcExploreDepth)
            {
                var sub = click?.Page;
                if (sub == null)
                {
                    // already recorded earlier: get onto that page again to look at its buttons
                    if (await ReplayNpcPathAsync(interaction, path) == null) return NpcExploreResult.Aborted;
                    var again = await ClickNpcKeyAsync(interaction, button.Key);
                    if (again.Teleported) return NpcExploreResult.Teleported;
                    sub = again.Page;
                }
                if (sub != null)
                {
                    var result = await ExploreNpcPageAsync(entry, interaction, sub, childPath, depth + 1, bank);
                    if (result != NpcExploreResult.Done) return result;
                }
            }
        }
        return NpcExploreResult.Done;
    }

    private NpcButtonEntry RecordNpcClick(NpcButtonMemoryBank bank, NpcEntry entry, string pathText,
        NpcButton button, string parentPageText, NpcClick click, int attempts, int triedLevel, long triedGold)
    {
        string said = click.Text;
        string outcome = click.Teleported ? NpcButtonMemoryBank.TeleportOutcome
            : click.Page != null && click.Page.Buttons.Any(b => !NavigationKeys.Contains(b.Key)) ? "Page"
            : click.Page != null || click.Messages.Count > 0 ? "Info"
            : "Nothing";

        // what it costs / who may use it: what we actually paid beats what the text says
        string context = $"{button.Text} {said}";
        int? gold = click.GoldSpent > 0 ? click.GoldSpent : NpcText.ParseGold(context) ?? NpcText.ParseGold(parentPageText);
        int? level = NpcText.ParseLevel(context);

        var result = new NpcButtonEntry
        {
            Path = pathText,
            Label = button.Text,
            Outcome = outcome,
            DestMap = click.DestMap,
            DestX = click.Teleported ? click.DestLocation.X : null,
            DestY = click.Teleported ? click.DestLocation.Y : null,
            GoldCost = outcome == "Nothing" ? null : gold,
            MinLevel = outcome == "Nothing" ? null : level,
            Message = said.Length > 240 ? said[..240] : said,
            Attempts = attempts,
            TriedLevel = triedLevel,
            TriedGold = triedGold
        };
        bank.Record(entry, result);
        return result;
    }

    /// <summary>
    /// Presses the learned buttons of a teleport NPC (we must be standing next to it). Returns true when the NPC
    /// moved us. A refusal is written down (what it said, the level or gold it asked for) so the planner stops
    /// choosing this route for bots that cannot use it.
    /// </summary>
    public async Task<bool> UseNpcTeleportAsync(NpcEntry entry, uint npcId, string pathText)
    {
        var bank = NpcButtonMemoryBank.Instance;
        BeginTransaction(npcId, entry);
        try
        {
            var interaction = _npcInteraction;
            if (interaction == null) return false;

            var keys = pathText.Split('>');
            var page = await OpenNpcMainPageAsync(interaction);
            if (page == null) return false;

            NpcClick? last = null;
            for (int i = 1; i < keys.Length; i++)
            {
                last = await ClickNpcKeyAsync(interaction, keys[i]);
                if (last.Teleported) break;
                if (last.Page == null && i < keys.Length - 1) break;
            }

            if (last != null && last.Teleported)
            {
                bank?.NoteSuccess(entry, pathText, last.GoldSpent);
                Log($"Teleported by {entry.Name} to {last.DestMap}");
                return true;
            }

            string said = last?.Text ?? string.Empty;
            bank?.NoteFailure(entry, pathText, said.Length > 240 ? said[..240] : said,
                NpcText.ParseLevel(said), NpcText.ParseGold(said));
            Log($"{entry.Name} would not teleport me: {(said.Length == 0 ? "no answer" : said)}");
            return false;
        }
        finally
        {
            EndTransaction();
        }
    }
}
