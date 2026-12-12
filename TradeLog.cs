using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

/// <summary>
/// Append-only CSV of every bot-to-bot trade attempt (logs\trade_log.csv next to the agent exe): who traded with
/// whom, what each side gave, and why a trade failed. One row per attempt, written by the bot that started it.
/// </summary>
public static class TradeLog
{
    private static readonly object Lock = new();
    private static readonly string Directory = Path.Combine(AppContext.BaseDirectory, "logs");
    private static readonly string FilePath = Path.Combine(Directory, "trade_log.csv");

    public const string Header =
        "TimeUtc,Result,Type,Initiator,InitiatorClass,InitiatorLevel,Responder,ResponderClass,ResponderLevel," +
        "Map,InitiatorGave,ResponderGave,Reason,FailReason";

    private static bool _headerChecked;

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
            File.Move(FilePath, Path.Combine(Directory, $"trade_log_old_{DateTime.Now:yyyyMMdd_HHmmss}.csv"));
        }
        catch
        {
            // ignore: worst case the lines are appended to the old file
        }
    }

    /// <summary>Records the outcome of one trade attempt. Call once per session (from the initiating bot).</summary>
    public static void Record(TradeSession s, bool success)
    {
        try
        {
            var a = s.Initiator.TradeClient;
            var b = s.Responder.TradeClient;
            // Swap: both sides give. Gift: only the initiator gives. Request: only the other bot gives.
            string type = s.InitiatorItems.Count > 0 && s.ResponderItems.Count > 0 ? "Swap"
                : s.InitiatorItems.Count > 0 ? "Gift" : "Request";
            string line = string.Join(",",
                DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss"),
                success ? "Completed" : "Failed",
                type,
                LevelLog.Escape(a.PlayerName),
                a.PlayerClass?.ToString() ?? string.Empty,
                a.Level,
                LevelLog.Escape(b.PlayerName),
                b.PlayerClass?.ToString() ?? string.Empty,
                b.Level,
                LevelLog.Escape(Path.GetFileNameWithoutExtension(a.CurrentMapFile ?? string.Empty)),
                // several items share one cell; " + " is not treated as a column separator by any spreadsheet locale
                LevelLog.Escape(string.Join(" + ", s.InitiatorItems)),
                LevelLog.Escape(string.Join(" + ", s.ResponderItems)),
                LevelLog.Escape(s.Reason),
                LevelLog.Escape(success ? string.Empty : s.FailReason ?? "unknown"));
            Write(line);
        }
        catch
        {
            // logging must never take an agent down
        }
    }

    private static void Write(string line)
    {
        lock (Lock)
        {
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
                    return;
                }
            }
        }
    }
}
