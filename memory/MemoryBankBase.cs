using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

public abstract class MemoryBankBase<TEntry>
{
    private readonly string _path;
    private DateTime _lastWriteTime;
    protected readonly List<TEntry> _entries = new();
    protected readonly object _lock = new();
    private readonly Mutex _fileMutex;

    protected MemoryBankBase(string path, string mutexName)
    {
        _path = path;
        _fileMutex = new Mutex(false, mutexName);
        Load();
    }

    protected virtual JsonSerializerOptions CreateJsonOptions() => new() { WriteIndented = true };

    private void AcquireFileMutex()
    {
        try
        {
            if (!_fileMutex.WaitOne(TimeSpan.FromSeconds(5)))
                throw new TimeoutException("Failed to acquire file mutex");
        }
        catch (AbandonedMutexException)
        {
            // Previous owner exited without releasing the mutex. We now hold it.
        }
    }

    protected virtual void OnLoaded()
    {
    }

    private void Load()
    {
        AcquireFileMutex();
        try
        {
            LoadCore();
        }
        finally
        {
            _fileMutex.ReleaseMutex();
        }
    }

    // Reads the file into _entries. Caller must hold the file mutex.
    private void LoadCore()
    {
        List<TEntry>? items = null;
        if (File.Exists(_path))
        {
            try
            {
                using var fs = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                items = JsonSerializer.Deserialize<List<TEntry>>(fs, CreateJsonOptions());
            }
            catch (JsonException)
            {
                items = null; // corrupt file: start fresh rather than crash every agent
            }
            _lastWriteTime = File.GetLastWriteTimeUtc(_path);
        }

        lock (_lock)
        {
            _entries.Clear();
            if (items != null)
                _entries.AddRange(items);
            OnLoaded();
        }
    }

    /// <summary>
    /// Atomic cross-process read-modify-write. Holds the file mutex while it reloads the
    /// latest file, applies <paramref name="mutate"/> (return true if something changed) and
    /// writes it back, so concurrent agents can no longer overwrite each other's updates.
    /// </summary>
    protected bool Transact(Func<bool> mutate)
    {
        try
        {
            AcquireFileMutex();
        }
        catch (TimeoutException)
        {
            return false;
        }

        try
        {
            LoadCore();
            bool changed;
            lock (_lock)
            {
                changed = mutate();
            }
            if (changed)
                WriteCore();
            return changed;
        }
        finally
        {
            _fileMutex.ReleaseMutex();
        }
    }

    // Serializes _entries to disk. Caller must hold the file mutex.
    private void WriteCore()
    {
        string json;
        lock (_lock)
        {
            json = JsonSerializer.Serialize(_entries, CreateJsonOptions());
        }

        string tmp = _path + ".tmp";
        File.WriteAllText(tmp, json);
        if (File.Exists(_path))
            File.Replace(tmp, _path, null);
        else
            File.Move(tmp, _path);
        _lastWriteTime = File.GetLastWriteTimeUtc(_path);
    }

    protected void Save()
    {
        string json;
        lock (_lock)
        {
            json = JsonSerializer.Serialize(_entries, CreateJsonOptions());
        }

        AcquireFileMutex();
        try
        {
            string tmp = _path + ".tmp";
            File.WriteAllText(tmp, json);
            if (File.Exists(_path))
                File.Replace(tmp, _path, null);
            else
                File.Move(tmp, _path);
            _lastWriteTime = File.GetLastWriteTimeUtc(_path);
        }
        finally
        {
            _fileMutex.ReleaseMutex();
        }
    }

    private long _nextReloadCheckTick;

    protected void ReloadIfUpdated()
    {
        // Getters call this constantly (every AI tick for every agent); checking the file once a second is plenty.
        long now = Environment.TickCount64;
        if (now < _nextReloadCheckTick) return;
        _nextReloadCheckTick = now + 1000;

        if (!File.Exists(_path)) return;
        var time = File.GetLastWriteTimeUtc(_path);
        if (time != _lastWriteTime)
        {
            Load();
        }
    }

    public void CheckForUpdates() => ReloadIfUpdated();

    public void SaveChanges()
    {
        lock (_lock)
        {
            ReloadIfUpdated();
            Save();
        }
    }

    public IReadOnlyList<TEntry> GetAll()
    {
        lock (_lock)
        {
            ReloadIfUpdated();
            return _entries.ToList();
        }
    }
}
