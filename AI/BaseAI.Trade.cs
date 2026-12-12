using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using PlayerAgents.Map;
using Shared;

/// <summary>
/// Bot-to-bot trading. A bot with items it will never use looks for a nearby bot that would wear them (or learn
/// them, for skill books) and offers them; if the other bot has something the first one would use, they swap.
/// What counts as "useful" is exactly the bots' own equipment and skill-book rules, so nothing here depends on a
/// particular database.
/// </summary>
public partial class BaseAI
{
    private static readonly TimeSpan TradeSearchInterval = TimeSpan.FromMinutes(3);
    private const int TradeSearchRange = 16;      // cells; also the server's trade range
    private const int MaxItemsPerTrade = 10;      // the server's trade window has 10 slots

    private DateTime _nextTradeSearch = DateTime.MinValue;

    internal string TradeName => Client.PlayerName;
    internal GameClient TradeClient => Client;

    private void InitTrading()
    {
        TradeBroker.Register(this);
        Client.TradeRequestReceived += OnTradeRequestReceived;
        _nextTradeSearch = GameClock.UtcNow + TimeSpan.FromSeconds(30 + Random.Next(120));
    }

    /// <summary>Called on the network thread. Only accept a request from the bot we agreed to trade with.</summary>
    private void OnTradeRequestReceived(string name)
    {
        var s = TradeBroker.GetSessionFor(this);
        bool accept = s != null && s.Initiator != this && s.ResponderFacing &&
                      string.Equals(s.Initiator.TradeName, name, StringComparison.OrdinalIgnoreCase);
        _ = Client.ReplyToTradeAsync(accept);
    }

    // ---- what I want / what I can give away ----

    /// <summary>A skill book I can still learn, or a piece of equipment better than what I wear.</summary>
    internal bool WantsItem(UserItem item)
    {
        try
        {
            if (item.Info == null) return false;
            if (item.Info.Type == ItemType.Book) return Client.IsUnlearnedBookForMe(item);
            return Client.IsEquipmentUpgrade(item);
        }
        catch
        {
            return false;   // another agent's inventory can change while we look at it
        }
    }

    /// <summary>Tradable things I am not keeping: not an upgrade for me, not a book I still want.</summary>
    internal List<UserItem> TradeSurplus()
    {
        var result = new List<UserItem>();
        try
        {
            var inventory = Client.Inventory;
            if (inventory == null) return result;
            var items = inventory.Where(i => i != null).ToList();
            var keep = GetItemKeepCounts(items);
            foreach (var item in items)
            {
                if (item.Info == null || !GameClient.IsTradableKind(item.Info.Type)) continue;
                if (item.Info.Bind.HasFlag(BindMode.DontTrade)) continue;
                if (keep.TryGetValue(item, out var kept) && kept >= item.Count) continue;
                result.Add(item);
            }
        }
        catch
        {
            result.Clear();
        }
        return result;
    }

    /// <summary>True when this bot is free to walk over and trade: alive, healthy, not fighting or shopping.</summary>
    internal bool IsTradeIdle
    {
        get
        {
            if (Client.Dead || Client.Disconnected || Client.ConnectionLost || Client.InTrade) return false;
            if (Client.IsProcessingNpc || Client.IgnoreNpcInteractions || Client.Travelling) return false;
            if (_buyingItems || _sellingItems || _repairingItems || _refreshInventory) return false;
            if (NudgePriority) return false;
            if (HpPercent < 50) return false;

            var me = Client.CurrentLocation;
            foreach (var o in Client.TrackedObjects.Values)
            {
                if (o.Type == ObjectType.Monster && !o.Dead && !o.Hidden && !o.Tamed &&
                    Functions.MaxDistance(me, o.Location) <= 6)
                    return false;
            }
            return true;
        }
    }

    private bool SafeToKeepTrading => !Client.Dead && !Client.Disconnected && HpPercent >= 40;

    private sealed record TradeMatch(BaseAI Partner, List<UserItem> Give, List<UserItem> Get)
    {
        /// <summary>Why this trade is worth making, as written to the trade log.</summary>
        public string Reason => Give.Count > 0 && Get.Count > 0 ? "Mutually needed"
            : Give.Count > 0 ? "Other person needed" : "I needed";

        /// <summary>Swaps help both bots, receiving something I need helps me, a gift only helps them.</summary>
        public int Score => Give.Count > 0 && Get.Count > 0 ? 3 : Get.Count > 0 ? 2 : 1;
    }

    /// <summary>
    /// Items worth sending in one trade, up to the size of the trade window. We do not hand over several things that
    /// all fill the same slot: one per kind, two for rings and bracelets (two worn slots), and every different
    /// skill book (each one is a separate skill).
    /// </summary>
    private static List<UserItem> OnePerKind(IEnumerable<UserItem> items) =>
        items.GroupBy(i => i.Info!.Type)
            .SelectMany(g => g.Key switch
            {
                ItemType.Book => g.GroupBy(b => b.Info!.Index).Select(x => x.First()),
                ItemType.Ring or ItemType.Bracelet => g.Take(2),
                _ => g.Take(1)
            })
            .Take(MaxItemsPerTrade)
            .ToList();

    private TradeMatch? FindTradePartner()
    {
        var mine = TradeSurplus();

        string mapFile = Client.CurrentMapFile;
        var here = Client.CurrentLocation;

        // look at every bot in range and keep the trade that helps the most (ties broken at random)
        TradeMatch? best = null;
        foreach (var other in TradeBroker.Snapshot().OrderBy(_ => Random.Next()))
        {
            if (other == this) continue;
            var oc = other.Client;
            if (!string.Equals(oc.CurrentMapFile, mapFile, StringComparison.OrdinalIgnoreCase)) continue;
            if (Functions.MaxDistance(oc.CurrentLocation, here) > TradeSearchRange) continue;
            if (TradeBroker.IsBlocked(this, other)) continue;
            if (!other.IsTradeIdle) continue;

            var give = OnePerKind(mine.Where(other.WantsItem));
            var get = OnePerKind(other.TradeSurplus().Where(WantsItem));
            if (give.Count == 0 && get.Count == 0) continue;

            var match = new TradeMatch(other, give, get);
            if (best == null || match.Score > best.Score)
                best = match;
            if (best.Score == 3) break;   // a swap that helps both is as good as it gets
        }
        return best;
    }

    // ---- running a trade ----

    private static string DescribeItem(UserItem item)
    {
        string name = item.Info?.FriendlyName ?? "item";
        return item.Count > 1 ? $"{name} x{item.Count}" : name;
    }

    /// <summary>Remembers why a trade failed (first reason wins) so it can go in the trade log.</summary>
    private static bool Fail(TradeSession s, string reason)
    {
        s.FailReason ??= reason;
        return false;
    }

    private async Task HandleTradingAsync()
    {
        if (!TradeBroker.Enabled || Client.Dead) return;

        var session = TradeBroker.GetSessionFor(this);
        if (session == null)
        {
            if (GameClock.UtcNow < _nextTradeSearch) return;
            _nextTradeSearch = GameClock.UtcNow + TradeSearchInterval + TimeSpan.FromSeconds(Random.Next(60));
            if (!IsTradeIdle) return;

            var match = FindTradePartner();
            if (match == null) return;
            session = TradeBroker.TryCreate(this, match.Partner,
                match.Give.Select(i => i.UniqueID), match.Get.Select(i => i.UniqueID));
            if (session == null) return;
            session.Reason = match.Reason;
            session.InitiatorItems = match.Give.Select(DescribeItem).ToList();
            session.ResponderItems = match.Get.Select(DescribeItem).ToList();
            Client.Log($"Offering {string.Join(", ", match.Give.Select(i => i.Info?.FriendlyName))} to {match.Partner.TradeName}" +
                       (match.Get.Count > 0 ? $" for {string.Join(", ", match.Get.Select(i => i.Info?.FriendlyName))}" : ""));
        }

        await RunTradeAsync(session);
    }

    private async Task RunTradeAsync(TradeSession s)
    {
        bool initiator = s.Initiator == this;
        var other = initiator ? s.Responder : s.Initiator;
        bool ok = false;
        try
        {
            Client.UpdateAction($"trading with {other.TradeName}");
            ok = initiator ? await TradeAsInitiatorAsync(s, other) : await TradeAsResponderAsync(s, other);
            if (ok)
                ok = await ExchangeItemsAsync(s, initiator);
        }
        catch (Exception ex)
        {
            Client.LogError($"Trade error: {ex}");
            Fail(s, $"error: {ex.GetType().Name}: {ex.Message}");
            ok = false;
        }
        finally
        {
            if (initiator)
                TradeLog.Record(s, ok);   // one row per attempt, written by the bot that started it
            if (!ok)
            {
                s.Failed = true;
                try { if (Client.InTrade) await Client.CancelTradeAsync(); } catch { }
                Client.Log($"Trade with {other.TradeName} did not go through");
            }
            TradeBroker.Finish(s, this, ok);
            Client.UpdateAction("roaming...");
        }

        if (ok)
        {
            _nextEquipCheck = GameClock.UtcNow;   // wear whatever we just received
            _nextTradeSearch = GameClock.UtcNow + TimeSpan.FromMinutes(1);
        }
    }

    /// <summary>Real-time wait (network latency is not scaled by GameSpeed).</summary>
    private async Task<bool> WaitUntilAsync(Func<bool> condition, TradeSession s, TimeSpan timeout)
    {
        long deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            if (s.Failed || !SafeToKeepTrading) return false;
            await Task.Delay(200);
        }
        return condition();
    }

    private async Task<bool> FaceAsync(Point target)
    {
        // a turn is ignored while a movement is still being confirmed
        await WaitUntilAsync(() => !Client.MovementSavePending, new TradeSession(), TimeSpan.FromSeconds(3));
        var dir = Functions.DirectionFromPoint(Client.CurrentLocation, target);
        await Client.TurnAsync(dir);
        await Task.Delay(300);
        await Client.TurnAsync(dir);
        await Task.Delay(300);
        return Functions.MaxDistance(Client.CurrentLocation, target) <= 1;
    }

    private async Task<bool> TradeAsInitiatorAsync(TradeSession s, BaseAI other)
    {
        var oc = other.Client;
        var deadline = GameClock.UtcNow + TimeSpan.FromSeconds(90);

        // 1. walk up next to the other bot
        while (!s.Failed && GameClock.UtcNow < deadline)
        {
            if (!SafeToKeepTrading) return Fail(s, "died or health too low while walking to the partner");
            if (!string.Equals(oc.CurrentMapFile, Client.CurrentMapFile, StringComparison.OrdinalIgnoreCase))
                return Fail(s, "one of the bots left the map");
            var map = Client.CurrentMap;
            if (map == null) return Fail(s, "no map data");

            var here = Client.CurrentLocation;
            var there = oc.CurrentLocation;
            if (Functions.MaxDistance(here, there) <= 1) break;

            var path = await FindPathAsync(map, here, there, oc.ObjectId, 1);
            if (path.Count > 1)
                await MoveAlongPathAsync(path, there);
            await GameClock.Delay(WalkDelay);
        }
        var target = oc.CurrentLocation;
        if (s.Failed || Functions.MaxDistance(Client.CurrentLocation, target) > 1)
            return Fail(s, "could not get next to the partner in time");

        // 2. both must face each other: turn towards them, tell them we are here, wait for them to turn
        if (!await FaceAsync(target)) return Fail(s, "partner moved away before we could face them");
        s.InitiatorAdjacent = true;
        if (!await WaitUntilAsync(() => s.ResponderFacing, s, TimeSpan.FromSeconds(30)))
            return Fail(s, "partner never turned to face me");

        // 3. ask to trade; the server rejects requests that come too quickly after the last one, so retry
        for (int attempt = 0; attempt < 4 && !s.Failed; attempt++)
        {
            await Client.SendTradeRequestAsync();
            if (await Client.WaitForTradeOpenAsync(TimeSpan.FromSeconds(6))) return true;
            await GameClock.Delay(TimeSpan.FromSeconds(3));
        }
        return Fail(s, "the server did not open the trade (not facing each other, trading off, or request refused)");
    }

    private async Task<bool> TradeAsResponderAsync(TradeSession s, BaseAI other)
    {
        // stand still until the other bot arrives, then turn to face it and wait for its request
        Client.StopMovement();
        if (!await WaitUntilAsync(() => s.InitiatorAdjacent, s, TimeSpan.FromSeconds(120)))
            return Fail(s, "the other bot never arrived");

        var there = other.Client.CurrentLocation;
        if (!await FaceAsync(there)) return Fail(s, "the other bot was not next to me");
        s.ResponderFacing = true;

        return await Client.WaitForTradeOpenAsync(TimeSpan.FromSeconds(40)) ||
               Fail(s, "no trade request arrived");
    }

    private async Task<bool> ExchangeItemsAsync(TradeSession s, bool initiator)
    {
        var myOffer = initiator ? s.InitiatorOffer : s.ResponderOffer;
        var theirOffer = initiator ? s.ResponderOffer : s.InitiatorOffer;

        // put our items into the trade window
        foreach (var id in myOffer)
        {
            var item = Client.Inventory?.FirstOrDefault(i => i != null && i.UniqueID == id);
            if (item == null || !await Client.DepositTradeItemAsync(item))
                return Fail(s, $"{(initiator ? s.Initiator : s.Responder).TradeName} could not put " +
                               $"{item?.Info?.FriendlyName ?? "an item"} in the trade window");
        }
        if (initiator) s.InitiatorDeposited = true; else s.ResponderDeposited = true;

        // wait until the other bot has done the same and its items show up on our side
        if (!await WaitUntilAsync(() => initiator ? s.ResponderDeposited : s.InitiatorDeposited, s, TimeSpan.FromSeconds(30)))
            return Fail(s, "the other bot did not put its items in");

        var expected = theirOffer.OrderBy(x => x).ToList();
        bool Matches() => Client.TradePartnerItems.Where(i => i != null).Select(i => i!.UniqueID)
            .OrderBy(x => x).SequenceEqual(expected);
        if (!await WaitUntilAsync(Matches, s, TimeSpan.FromSeconds(10)))
            return Fail(s, "the items in the trade window were not the ones agreed");

        // lock in; the server completes the swap once both sides have confirmed
        await Client.ConfirmTradeAsync();
        bool done = await Client.WaitForTradeEndAsync(TimeSpan.FromSeconds(30));
        if (done)
            Client.Log($"Traded with {s.Initiator.TradeName}/{s.Responder.TradeName}: gave {myOffer.Count} item(s), received {theirOffer.Count}");
        return done || Fail(s, "the server cancelled the trade (out of range, bag full, or a side backed out)");
    }
}
