using System;
using System.IO;
using System.Linq;

/// <summary>Learned per-map teleport rules: null = not yet known.</summary>
public sealed class MapTeleportEntry
{
    public string Map { get; set; } = string.Empty;
    public bool? RandomAllowed { get; set; }
    public bool? TownAllowed { get; set; }
}

/// <summary>
/// Remembers where Random Teleport / Town Teleport scrolls work. The client is never told the
/// map flags, so bots learn them by using a scroll and watching for the server's refusal.
/// </summary>
public sealed class MapTeleportMemoryBank : MemoryBankBase<MapTeleportEntry>
{
    /// <summary>Shared by all agents in the process; set once at startup.</summary>
    public static MapTeleportMemoryBank? Instance { get; set; }

    public MapTeleportMemoryBank(string path) : base(path, "Global\\MapTeleportMemoryBankMutex")
    {
    }

    private static string Name(string mapFile) => Path.GetFileNameWithoutExtension(mapFile);

    private MapTeleportEntry? Find(string map) =>
        _entries.FirstOrDefault(e => string.Equals(e.Map, map, StringComparison.OrdinalIgnoreCase));

    public bool? GetRandomAllowed(string mapFile)
    {
        var map = Name(mapFile);
        lock (_lock)
        {
            ReloadIfUpdated();
            return Find(map)?.RandomAllowed;
        }
    }

    public bool? GetTownAllowed(string mapFile)
    {
        var map = Name(mapFile);
        lock (_lock)
        {
            ReloadIfUpdated();
            return Find(map)?.TownAllowed;
        }
    }

    public void SetRandomAllowed(string mapFile, bool allowed) => Set(mapFile, allowed, random: true);

    public void SetTownAllowed(string mapFile, bool allowed) => Set(mapFile, allowed, random: false);

    private void Set(string mapFile, bool allowed, bool random)
    {
        var map = Name(mapFile);
        if (string.IsNullOrEmpty(map)) return;
        lock (_lock)
        {
            var existing = Find(map);
            if (existing != null && (random ? existing.RandomAllowed : existing.TownAllowed) == allowed)
                return;
        }

        Transact(() =>
        {
            var e = Find(map);
            if (e == null)
            {
                e = new MapTeleportEntry { Map = map };
                _entries.Add(e);
            }
            if (random)
            {
                if (e.RandomAllowed == allowed) return false;
                e.RandomAllowed = allowed;
            }
            else
            {
                if (e.TownAllowed == allowed) return false;
                e.TownAllowed = allowed;
            }
            return true;
        });
    }
}
