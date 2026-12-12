using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Shared;

public sealed class BuyItem
{
    public int Index { get; set; }
}

public sealed class BuyItemConverter : JsonConverter<BuyItem>
{
    public override BuyItem Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        int index = reader.GetInt32();
        return new BuyItem { Index = index };
    }

    public override void Write(Utf8JsonWriter writer, BuyItem value, JsonSerializerOptions options)
    {
        writer.WriteNumberValue(value.Index);
    }
}

/// <summary>Everything the bots know about one NPC: its place, what it trades, and what its dialog buttons do.</summary>
public sealed class NpcEntry
{
    public string Name { get; set; } = string.Empty;
    public string MapFile { get; set; } = string.Empty;
    public int X { get; set; }
    public int Y { get; set; }
    public bool CanBuy { get; set; }
    public bool CanSell { get; set; }
    public bool CanRepair { get; set; }
    public bool CanSpecialRepair { get; set; }
    public bool CanStore { get; set; }
    [JsonPropertyName("BuyItemIndexes")]
    public List<BuyItem>? BuyItems { get; set; }
    public List<ItemType>? SellItemTypes { get; set; }
    public List<ItemType>? CannotSellItemTypes { get; set; }
    public List<ItemType>? RepairItemTypes { get; set; }
    public List<ItemType>? CannotRepairItemTypes { get; set; }
    public List<ItemType>? SpecialRepairItemTypes { get; set; }
    public List<ItemType>? CannotSpecialRepairItemTypes { get; set; }
    public bool CheckedMerchantKeys { get; set; }

    /// <summary>True once every dialog button of this NPC has been pressed and recorded in <see cref="Buttons"/>.</summary>
    public bool ButtonsExplored { get; set; }

    /// <summary>What each dialog button did when a bot pressed it (teleports, other pages, refusals...).</summary>
    public List<NpcButtonEntry>? Buttons { get; set; }
}

/// <summary>
/// The NPC memory, stored as one JSON file per NPC in the <c>npcs</c> folder next to the old single file
/// (<c>memory\npcs\n0_Teleport_Harrison_300_300.json</c>), so each NPC can be opened, sorted and compared on its
/// own. An existing <c>npc_memory.json</c> is split into those files the first time it is found.
/// </summary>
public sealed class NpcMemoryBank
{
    /// <summary>Shared by all agents in the process; set once at startup.</summary>
    public static NpcMemoryBank? Instance { get; set; }

    private readonly string _dir;
    private readonly object _lock = new();
    private readonly Mutex _fileMutex = new(false, "Global\\NpcMemoryBankMutex");
    private readonly List<NpcEntry> _entries = new();
    private readonly Dictionary<(string, string, int, int), NpcEntry> _lookup = new();
    // file path -> (last write time, json we last read or wrote), to tell our own writes from other processes' changes
    private readonly Dictionary<string, (DateTime Time, string Json)> _files = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<NpcEntry, string> _paths = new(ReferenceEqualityComparer.Instance);
    private long _nextScan;

    private static readonly JsonSerializerOptions Options = CreateOptions();

    private static JsonSerializerOptions CreateOptions()
    {
        var o = new JsonSerializerOptions
        {
            WriteIndented = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            // keep ">" and "@" readable in button paths instead of >
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        o.Converters.Add(new BuyItemConverter());
        return o;
    }

    /// <param name="legacyFile">The old single-file location (memory\npc_memory.json); the folder is created beside it.</param>
    public NpcMemoryBank(string legacyFile)
    {
        _dir = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(legacyFile)) ?? ".", "npcs");
        Directory.CreateDirectory(_dir);
        MigrateLegacyFile(legacyFile);
        lock (_lock) LoadAll();
    }

    private void Acquire()
    {
        try
        {
            if (!_fileMutex.WaitOne(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Failed to acquire the NPC memory mutex");
        }
        catch (AbandonedMutexException)
        {
            // the previous owner exited without releasing it; we hold it now
        }
    }

    private static string Sanitize(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        var chars = s.Select(c => bad.Contains(c) || char.IsWhiteSpace(c) ? '_' : c).ToArray();
        return new string(chars);
    }

    private string PathFor(NpcEntry e) =>
        Path.Combine(_dir, $"{Sanitize(e.MapFile)}_{Sanitize(e.Name)}_{e.X}_{e.Y}.json");

    private void MigrateLegacyFile(string legacyFile)
    {
        try
        {
            if (!File.Exists(legacyFile) || Directory.EnumerateFiles(_dir, "*.json").Any()) return;
            List<NpcEntry>? old;
            using (var fs = new FileStream(legacyFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                old = JsonSerializer.Deserialize<List<NpcEntry>>(fs, Options);
            if (old == null) return;

            foreach (var e in old)
                WriteFile(PathFor(e), JsonSerializer.Serialize(e, Options));
            File.Move(legacyFile, legacyFile + ".migrated", true);
        }
        catch
        {
            // a damaged old file must not stop the agents; they start with whatever could be split out
        }
    }

    private void LoadAll()
    {
        _entries.Clear();
        _lookup.Clear();
        _files.Clear();
        _paths.Clear();
        foreach (var path in Directory.EnumerateFiles(_dir, "*.json"))
            LoadFile(path);
    }

    private void LoadFile(string path)
    {
        try
        {
            string json;
            DateTime time = File.GetLastWriteTimeUtc(path);
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var reader = new StreamReader(fs))
                json = reader.ReadToEnd();
            var entry = JsonSerializer.Deserialize<NpcEntry>(json, Options);
            if (entry == null) return;

            RemoveByPath(path);
            _entries.Add(entry);
            _lookup[(entry.Name, entry.MapFile, entry.X, entry.Y)] = entry;
            _paths[entry] = path;
            _files[path] = (time, json);
        }
        catch (JsonException)
        {
            // skip a corrupt file instead of crashing every agent
        }
        catch (IOException)
        {
            // being written by another process right now; it is picked up on the next scan
        }
    }

    private void RemoveByPath(string path)
    {
        var old = _entries.FirstOrDefault(e => _paths.TryGetValue(e, out var p) && string.Equals(p, path, StringComparison.OrdinalIgnoreCase));
        if (old == null) return;
        _entries.Remove(old);
        _lookup.Remove((old.Name, old.MapFile, old.X, old.Y));
        _paths.Remove(old);
        _files.Remove(path);
    }

    /// <summary>Picks up NPC files that other agent processes (or you, by hand) added, changed or deleted.</summary>
    private void ReloadIfUpdated()
    {
        long now = Environment.TickCount64;
        if (now < _nextScan) return;
        _nextScan = now + 1000;

        var onDisk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var path in Directory.EnumerateFiles(_dir, "*.json"))
        {
            onDisk.Add(path);
            var time = File.GetLastWriteTimeUtc(path);
            if (!_files.TryGetValue(path, out var known) || known.Time != time)
                LoadFile(path);
        }
        foreach (var gone in _files.Keys.Where(p => !onDisk.Contains(p)).ToList())
            RemoveByPath(gone);
    }

    public void CheckForUpdates()
    {
        lock (_lock) ReloadIfUpdated();
    }

    public IReadOnlyList<NpcEntry> GetAll()
    {
        lock (_lock)
        {
            ReloadIfUpdated();
            return _entries.ToList();
        }
    }

    /// <summary>The stored NPC at this exact position, if we have one.</summary>
    public NpcEntry? Find(string name, string mapFile, int x, int y)
    {
        lock (_lock)
        {
            ReloadIfUpdated();
            return _lookup.TryGetValue((name, Path.GetFileNameWithoutExtension(mapFile), x, y), out var e) ? e : null;
        }
    }

    public NpcEntry AddNpc(string name, string mapFile, Point location)
    {
        NpcEntry? entry;
        bool added = false;
        lock (_lock)
        {
            ReloadIfUpdated();
            var normalized = Path.GetFileNameWithoutExtension(mapFile);
            var key = (name, normalized, location.X, location.Y);
            if (!_lookup.TryGetValue(key, out entry))
            {
                entry = new NpcEntry { Name = name, MapFile = normalized, X = location.X, Y = location.Y };
                _entries.Add(entry);
                _lookup[key] = entry;
                _paths[entry] = PathFor(entry);
                added = true;
            }
        }

        if (added)
            Save(entry);
        return entry;
    }

    public bool RemoveNpc(NpcEntry entry)
    {
        string? path;
        lock (_lock)
        {
            if (!_lookup.Remove((entry.Name, entry.MapFile, entry.X, entry.Y))) return false;
            _entries.Remove(entry);
            _paths.Remove(entry, out path);
            if (path != null) _files.Remove(path);
        }

        if (path != null)
        {
            try
            {
                Acquire();
                try { File.Delete(path); }
                finally { _fileMutex.ReleaseMutex(); }
            }
            catch
            {
            }
        }
        return true;
    }

    /// <summary>Writes this NPC's file if its content changed since we last read or wrote it.</summary>
    public void Save(NpcEntry entry)
    {
        string json;
        string path;
        lock (_lock)
        {
            try
            {
                json = JsonSerializer.Serialize(entry, Options);
            }
            catch (InvalidOperationException)
            {
                return;   // a list was being changed by another bot at that moment; it is saved on the next call
            }
            path = _paths.TryGetValue(entry, out var p) ? p : PathFor(entry);
            _paths[entry] = path;
            if (_files.TryGetValue(path, out var known) && known.Json == json) return;
        }

        try
        {
            Acquire();
            try
            {
                var time = WriteFile(path, json);
                lock (_lock) _files[path] = (time, json);
            }
            finally
            {
                _fileMutex.ReleaseMutex();
            }
        }
        catch (TimeoutException)
        {
        }
    }

    /// <summary>Saves every NPC whose content changed. Entries are edited in place, then this is called.</summary>
    public void SaveChanges()
    {
        List<NpcEntry> all;
        lock (_lock)
        {
            ReloadIfUpdated();
            all = _entries.ToList();
        }
        foreach (var e in all)
            Save(e);
    }

    private static DateTime WriteFile(string path, string json)
    {
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, json);
        if (File.Exists(path))
            File.Replace(tmp, path, null);
        else
            File.Move(tmp, path);
        return File.GetLastWriteTimeUtc(path);
    }
}
