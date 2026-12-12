using System;
using System.IO;
using System.Text;
using System.Threading;

/// <summary>
/// Every few minutes each agent writes one line to logs\activity_log.csv saying where its time went
/// (fighting, walking, shopping, dead...). Used to find out why some agents level much slower than others.
/// </summary>
public static class ActivityLog
{
    private static readonly object Lock = new();
    private static readonly string Dir = Path.Combine(AppContext.BaseDirectory, "logs");
    private static readonly string FilePath = Path.Combine(Dir, "activity_log.csv");

    public const string Header = "TimeUtc,Character,Class,Level,Map,WindowGameSeconds,Kills,Deaths,Attacks,TimeSpent";

    public static void Write(string line)
    {
        lock (Lock)
        {
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    Directory.CreateDirectory(Dir);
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
