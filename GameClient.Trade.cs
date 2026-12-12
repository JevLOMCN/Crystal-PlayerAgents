using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using C = ClientPackets;
using S = ServerPackets;

/// <summary>Player-to-player trading: the protocol side (packets, trade grid, waiting for the server).</summary>
public sealed partial class GameClient
{
    // The server's trade window has 10 slots (CharacterInfo.Trade).
    private const int TradeSlots = 10;

    private readonly UserItem?[] _tradeGrid = new UserItem?[TradeSlots];
    private TaskCompletionSource<bool>? _tradeAcceptTcs;
    private TaskCompletionSource<bool>? _tradeDepositTcs;
    private TaskCompletionSource<bool>? _tradeEndTcs;

    /// <summary>True from the moment the server opens the trade window until it completes or is cancelled.</summary>
    public bool InTrade { get; private set; }
    public string? TradePartnerName { get; private set; }
    /// <summary>What the other player currently has in their half of the trade window.</summary>
    public IReadOnlyList<UserItem?> TradePartnerItems { get; private set; } = Array.Empty<UserItem?>();

    /// <summary>Raised on the network thread when another player asks to trade with us.</summary>
    public event Action<string>? TradeRequestReceived;

    private MirDirection? OwnDirection =>
        _trackedObjects.TryGetValue(_objectId, out var self) ? self.Direction : null;

    public MirDirection? CurrentDirection => OwnDirection;

    /// <summary>The server only lets players trade when both have trading switched on (the @AllowTrade command).</summary>
    public async Task SetAllowTradeAsync(bool allow)
    {
        if (_stream == null) return;
        await SendAsync(new C.ChangeTrade { AllowTrade = allow });
    }

    public async Task SendTradeRequestAsync()
    {
        if (_stream == null) return;
        await SendAsync(new C.TradeRequest());
    }

    public async Task ReplyToTradeAsync(bool accept)
    {
        if (_stream == null) return;
        await SendAsync(new C.TradeReply { AcceptInvite = accept });
    }

    public async Task ConfirmTradeAsync()
    {
        if (_stream == null) return;
        await SendAsync(new C.TradeConfirm { Locked = true });
    }

    public async Task CancelTradeAsync()
    {
        if (_stream == null) return;
        await SendAsync(new C.TradeCancel());
    }

    /// <summary>Moves an inventory item into the first free slot of the trade window.</summary>
    public async Task<bool> DepositTradeItemAsync(UserItem item)
    {
        if (_stream == null || _inventory == null || !InTrade) return false;
        int from = Array.FindIndex(_inventory, x => x != null && x.UniqueID == item.UniqueID);
        int to = Array.FindIndex(_tradeGrid, x => x == null);
        if (from < 0 || to < 0) return false;
        if (item.Info?.Bind.HasFlag(BindMode.DontTrade) == true) return false;

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _tradeDepositTcs = tcs;
        await SendAsync(new C.DepositTradeItem { From = from, To = to });

        using var cts = new CancellationTokenSource(4000);
        using var reg = cts.Token.Register(() => tcs.TrySetResult(false));
        return await tcs.Task;
    }

    /// <summary>Completes when the server opens the trade window (false on timeout or cancel).</summary>
    public async Task<bool> WaitForTradeOpenAsync(TimeSpan timeout)
    {
        if (InTrade) return true;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _tradeAcceptTcs = tcs;
        if (InTrade) return true;
        using var cts = new CancellationTokenSource(timeout);
        using var reg = cts.Token.Register(() => tcs.TrySetResult(false));
        return await tcs.Task;
    }

    /// <summary>Completes with true when the trade went through, false when it was cancelled or timed out.</summary>
    public async Task<bool> WaitForTradeEndAsync(TimeSpan timeout)
    {
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _tradeEndTcs = tcs;
        // the server may already have finished the trade by the time we start waiting
        if (!InTrade) return _lastTradeCompleted;
        using var cts = new CancellationTokenSource(timeout);
        using var reg = cts.Token.Register(() => tcs.TrySetResult(false));
        return await tcs.Task;
    }

    // ---- server packets (called from HandlePacket on the network thread) ----

    private void OnTradeRequestPacket(S.TradeRequest p)
    {
        Log($"{p.Name} wants to trade");
        TradeRequestReceived?.Invoke(p.Name);
    }

    private volatile bool _lastTradeCompleted;

    private void OnTradeAcceptPacket(S.TradeAccept p)
    {
        _lastTradeCompleted = false;
        InTrade = true;
        TradePartnerName = p.Name;
        TradePartnerItems = Array.Empty<UserItem?>();
        Array.Clear(_tradeGrid, 0, _tradeGrid.Length);
        Log($"Trade opened with {p.Name}");
        _tradeAcceptTcs?.TrySetResult(true);
        _tradeAcceptTcs = null;
    }

    private void OnTradeItemPacket(S.TradeItem p)
    {
        if (p.TradeItems == null) return;
        foreach (var item in p.TradeItems)
            if (item != null) Bind(item);
        TradePartnerItems = p.TradeItems.ToArray();
    }

    private void OnDepositTradeItemPacket(S.DepositTradeItem p)
    {
        if (p.Success && _inventory != null &&
            p.From >= 0 && p.From < _inventory.Length && p.To >= 0 && p.To < _tradeGrid.Length)
        {
            _tradeGrid[p.To] = _inventory[p.From];
            _inventory[p.From] = null;
        }
        _tradeDepositTcs?.TrySetResult(p.Success);
        _tradeDepositTcs = null;
    }

    private void OnRetrieveTradeItemPacket(S.RetrieveTradeItem p)
    {
        if (p.Success && _inventory != null &&
            p.From >= 0 && p.From < _tradeGrid.Length && p.To >= 0 && p.To < _inventory.Length)
        {
            _inventory[p.To] = _tradeGrid[p.From];
            _tradeGrid[p.From] = null;
        }
    }

    private void OnTradeEndedPacket(bool completed)
    {
        string? partner = TradePartnerName;
        _lastTradeCompleted = completed;
        InTrade = false;
        TradePartnerItems = Array.Empty<UserItem?>();
        if (completed)
        {
            // what we put in the window now belongs to the other player; what we get arrives as GainedItem
            Array.Clear(_tradeGrid, 0, _tradeGrid.Length);
            Log($"Trade with {partner} completed");
        }
        else
        {
            Log($"Trade with {partner} was cancelled");
            // the server hands our items back (RetrieveTradeItem) or mails them; drop any stale leftovers soon
            FireAndForget(Task.Run(async () =>
            {
                await Task.Delay(1500);
                if (!InTrade) Array.Clear(_tradeGrid, 0, _tradeGrid.Length);
            }));
        }
        TradePartnerName = null;
        _tradeAcceptTcs?.TrySetResult(false);
        _tradeAcceptTcs = null;
        _tradeEndTcs?.TrySetResult(completed);
        _tradeEndTcs = null;
    }

    // ---- what is worth trading ----

    /// <summary>True when this exact item would replace something I wear (or fill an empty slot).</summary>
    public bool IsEquipmentUpgrade(UserItem item)
    {
        if (item.Info == null || _equipment == null) return false;
        if (item.Info.Bind.HasFlag(BindMode.DontTrade)) return false;

        for (int i = 0; i < _equipment.Length; i++)
        {
            var slot = (EquipmentSlot)i;
            if (slot == EquipmentSlot.Torch) continue;
            if (!IsItemForSlot(item.Info, slot)) continue;
            if (!CanEquipItem(item, slot)) continue;
            var current = _equipment[i];
            if (current == null || GetItemScore(item, slot) > GetItemScore(current, slot))
                return true;
        }

        var mount = _equipment.Length > (int)EquipmentSlot.Mount ? _equipment[(int)EquipmentSlot.Mount] : null;
        if (mount != null)
        {
            for (int s = 0; s < mount.Slots.Length; s++)
            {
                var mountSlot = (MountSlot)s;
                if (!IsItemForMountSlot(item.Info, mountSlot)) continue;
                if (!CanEquipMountItem(item, mountSlot)) continue;
                var current = mount.Slots[s];
                if (current == null || GetItemScore(item, EquipmentSlot.Mount) > GetItemScore(current, EquipmentSlot.Mount))
                    return true;
            }
        }
        return false;
    }

    /// <summary>Item kinds that are worth swapping between players: things worn, and skill books.</summary>
    public static bool IsTradableKind(ItemType type) => type switch
    {
        ItemType.Weapon or ItemType.Armour or ItemType.Helmet or ItemType.Necklace or ItemType.Bracelet or
        ItemType.Ring or ItemType.Belt or ItemType.Boots or ItemType.Mount or ItemType.Book => true,
        _ => false
    };
}
