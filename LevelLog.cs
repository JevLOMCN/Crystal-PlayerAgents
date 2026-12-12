using System;
using System.IO;
using System.Text;
using System.Threading;

/// <summary>
/// Append-only CSV of every level-up (logs\level_log.csv next to the agent exe), used to see what the
/// agents are levelling on and how fast. One line per level-up, nothing else is written.
/// </summary>
public static class LevelLog
{
    private static readonly object Lock = new();
    private static readonly string Directory = Path.Combine(AppContext.BaseDirectory, "logs");
    private static readonly string FilePath = Path.Combine(Directory, "level_log.csv");

    public const string Header =
        "TimeUtc,Character,Class,FromLevel,ToLevel,Map,X,Y,LevelingMonster,LevelingExp," +
        "GameSeconds,RealSeconds,Kills,ExpFromKills,ExpGainedAll,ExpNeeded,IsGrouped,TopMonsters,TopMaps,Partial,GameSpeed";

    private static bool _headerChecked;

    // If an older version of the log (different columns) exists, move it aside instead of mixing formats.
    private static void EnsureCurrentFormat()
    {
        if (_headerChecked) return;
        _headerChecked = true;
        try
        {
            if (!File.Exists(FilePath)) return;
            string? first;
            using (var reader = new StreamReader(new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite)))
                first = reader.ReadLine();
            if (first == null || first == Header) return;
            File.Move(FilePath, Path.Combine(Directory, $"level_log_old_{DateTime.Now:yyyyMMdd_HHmmss}.csv"));
        }
        catch
        {
            // ignore: worst case the lines are appended to the old file
        }
    }

    public static string Escape(string value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0) return value;
        return "\"" + value.Replace("\"", "\"\"") + "\"";
    }

    public static void Write(string line)
    {
        lock (Lock)
        {
            // Several agent processes can share the file, so open it shared and retry briefly if it is busy.
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    System.IO.Directory.CreateDirectory(Directory);
                    EnsureCurrentFormat();
                    using var fs = new FileStream(FilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                    var text = new StringBuilder();
                    if (fs.Length == 0)
                        text.Append(Header).Append('\n');
                    text.Append(line).Append('\n');
                    var bytes = new UTF8Encoding(false).GetBytes(text.ToString());
                    fs.Write(bytes, 0, bytes.Length);
                    return;
                }
                catch (IOException)
                {
                    Thread.Sleep(50);
                }
                catch
                {
                    return; // logging must never take an agent down
                }
            }
        }
    }
}
