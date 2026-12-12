using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>One planned trade between two bots. Both bots' AI loops read and update the same object.</summary>
public sealed class TradeSession
{
    public BaseAI Initiator = null!;
    public BaseAI Responder = null!;
    /// <summary>Unique IDs of the items each side will put into the trade window.</summary>
    public List<ulong> InitiatorOffer = new();
    public List<ulong> ResponderOffer = new();

    public volatile bool InitiatorAdjacent;
    public volatile bool ResponderFacing;
    public volatile bool InitiatorDeposited;
    public volatile bool ResponderDeposited;
    public volatile bool Failed;

    /// <summary>Readable names of what each side offers, and (if it failed) why. Used by the trade log.</summary>
    public List<string> InitiatorItems = new();
    public List<string> ResponderItems = new();
    public string? FailReason;
    /// <summary>Why the trade was worth making: "Mutually needed", "Other person needed" or "I needed".</summary>
    public string Reason = string.Empty;

    public readonly DateTime Created = DateTime.UtcNow;
}

/// <summary>
/// Lets the bots in this process find each other for trades and agree on who gives what. The actual trade is
/// carried out through the normal player trade protocol (face each other, request, accept, offer, confirm), so the
/// server enforces every rule exactly as it does for human players.
/// </summary>
public static class TradeBroker
{
    /// <summary>Master switch (config.json "Trading").</summary>
    public static bool Enabled = true;

    private static readonly TimeSpan SessionLifetime = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan PairBlockTime = TimeSpan.FromMinutes(10);

    private static readonly object Gate = new();
    private static readonly List<BaseAI> Agents = new();
    private static readonly Dictionary<BaseAI, TradeSession> Active = new();
    private static readonly Dictionary<string, DateTime> BlockedPairs = new();

    public static void Register(BaseAI agent)
    {
        lock (Gate) Agents.Add(agent);
    }

    public static void Unregister(BaseAI agent)
    {
        lock (Gate)
        {
            Agents.Remove(agent);
            if (Active.TryGetValue(agent, out var s))
            {
                s.Failed = true;
                Active.Remove(agent);
            }
        }
    }

    public static List<BaseAI> Snapshot()
    {
        lock (Gate) return Agents.ToList();
    }

    /// <summary>The trade this bot has been asked to take part in, if any (stale or failed ones are dropped).</summary>
    public static TradeSession? GetSessionFor(BaseAI agent)
    {
        lock (Gate)
        {
            if (!Active.TryGetValue(agent, out var s)) return null;
            if (s.Failed || DateTime.UtcNow - s.Created > SessionLifetime)
            {
                s.Failed = true;
                Active.Remove(agent);
                return null;
            }
            return s;
        }
    }

    /// <summary>Reserves both bots for a trade; null if either one is already busy with another.</summary>
    public static TradeSession? TryCreate(BaseAI initiator, BaseAI responder, IEnumerable<ulong> give, IEnumerable<ulong> get)
    {
        lock (Gate)
        {
            if (Active.ContainsKey(initiator) || Active.ContainsKey(responder)) return null;
            var s = new TradeSession
            {
                Initiator = initiator,
                Responder = responder,
                InitiatorOffer = give.ToList(),
                ResponderOffer = get.ToList()
            };
            Active[initiator] = s;
            Active[responder] = s;
            return s;
        }
    }

    /// <summary>Called by each bot when it has finished (or abandoned) its side of a trade.</summary>
    public static void Finish(TradeSession s, BaseAI agent, bool success)
    {
        lock (Gate)
        {
            if (Active.TryGetValue(agent, out var cur) && cur == s)
                Active.Remove(agent);
            if (!success)
            {
                s.Failed = true;
                BlockedPairs[PairKey(s.Initiator, s.Responder)] = DateTime.UtcNow + PairBlockTime;
            }
        }
    }

    public static bool IsBlocked(BaseAI a, BaseAI b)
    {
        lock (Gate)
        {
            string key = PairKey(a, b);
            if (!BlockedPairs.TryGetValue(key, out var until)) return false;
            if (DateTime.UtcNow < until) return true;
            BlockedPairs.Remove(key);
            return false;
        }
    }

    private static string PairKey(BaseAI a, BaseAI b)
    {
        string x = a.TradeName, y = b.TradeName;
        return string.CompareOrdinal(x, y) <= 0 ? $"{x}|{y}" : $"{y}|{x}";
    }
}
