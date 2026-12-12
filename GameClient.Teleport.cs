using System;
using System.Linq;
using System.Threading.Tasks;
using C = ClientPackets;

public sealed partial class GameClient
{
    private DateTime _lastTeleportRefusal = DateTime.MinValue;

    /// <summary>Set by the AI: when it returns true, walks to NPCs are abandoned (e.g. a player gave an instruction).</summary>
    public Func<bool>? AbortNpcWalk { get; set; }

    /// <summary>Random Teleport scroll (Scroll, shape 2).</summary>
    public UserItem? FindRandomTeleport()
    {
        if (_inventory == null) return null;
        foreach (var item in _inventory)
        {
            if (item?.Info == null) continue;
            if (item.Info.Type == ItemType.Scroll && item.Info.Shape == 2) return item;
        }
        return null;
    }

    public int RandomTeleportCount =>
        _inventory == null ? 0 : _inventory.Where(i => i?.Info != null && i.Info.Type == ItemType.Scroll && i.Info.Shape == 2)
            .Sum(i => (int)i!.Count);

    /// <summary>null = unknown for the current map.</summary>
    public bool? RandomTeleportAllowedHere =>
        string.IsNullOrEmpty(_currentMapFile) ? null : MapTeleportMemoryBank.Instance?.GetRandomAllowed(_currentMapFile);

    public bool? TownTeleportAllowedHere =>
        string.IsNullOrEmpty(_currentMapFile) ? null : MapTeleportMemoryBank.Instance?.GetTownAllowed(_currentMapFile);

    /// <summary>Learns map restrictions from the server's refusal messages.</summary>
    private void HandleTeleportChat(string message)
    {
        if (string.IsNullOrEmpty(message) || string.IsNullOrEmpty(_currentMapFile)) return;
        var bank = MapTeleportMemoryBank.Instance;
        if (bank == null) return;

        if (message.Contains("Random Teleport", StringComparison.OrdinalIgnoreCase) &&
            message.Contains("cannot", StringComparison.OrdinalIgnoreCase))
        {
            bank.SetRandomAllowed(_currentMapFile, false);
            _lastTeleportRefusal = GameClock.UtcNow;
            Log($"Random teleports are not allowed on {CurrentMapName}");
        }
        else if (message.Contains("Town Teleport", StringComparison.OrdinalIgnoreCase) &&
                 message.Contains("cannot", StringComparison.OrdinalIgnoreCase))
        {
            bank.SetTownAllowed(_currentMapFile, false);
            _lastTeleportRefusal = GameClock.UtcNow;
            Log($"Town teleports are not allowed on {CurrentMapName}");
        }
    }

    /// <summary>
    /// Reads a Random Teleport scroll and waits for the server to move us. Returns true if we
    /// ended up somewhere else on the same map; records the map as allowed/blocked.
    /// </summary>
    public async Task<bool> UseRandomTeleportAsync(UserItem scroll)
    {
        if (_stream == null || string.IsNullOrEmpty(_currentMapFile)) return false;
        var start = _currentLocation;
        string mapFile = _currentMapFile;
        DateTime sent = GameClock.UtcNow;

        await SendAsync(new C.UseItem { UniqueID = scroll.UniqueID, Grid = MirGridType.Inventory });

        var deadline = sent + TimeSpan.FromSeconds(4);
        while (GameClock.UtcNow < deadline)
        {
            await GameClock.Delay(TimeSpan.FromMilliseconds(150));
            if (_lastTeleportRefusal >= sent) return false;
            if (_currentLocation != start || _currentMapFile != mapFile)
            {
                if (_currentMapFile == mapFile)
                    MapTeleportMemoryBank.Instance?.SetRandomAllowed(mapFile, true);
                return true;
            }
        }
        return false;
    }
}
