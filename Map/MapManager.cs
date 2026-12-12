using System.Collections.Concurrent;
using System.Drawing;
using System.Threading.Tasks;

namespace PlayerAgents.Map;

public static class MapManager
{
    public const string DefaultMapDirectory = "Maps";

    /// <summary>Folder holding the client .map files. Set from config.json (MapDirectory) at startup.</summary>
    public static string MapDirectory { get; set; } = DefaultMapDirectory;
    private static readonly ConcurrentDictionary<string, Task<MapData>> _cache = new();

    public static Task<MapData> GetMapAsync(string path) =>
        _cache.GetOrAdd(path, async p =>
        {
            var data = new MapData(p);
            await data.InitializeAsync();
            return data;
        });
}
