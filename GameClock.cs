using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// The agents' view of game time. When the server runs with a GameSpeed above 1 every timer in the
/// world is that many times faster, so the agents measure delays, cooldowns and exp/hour in game time
/// too. Set <see cref="Speed"/> (config.json "GameSpeed") to the same value as the server's
/// Settings.ini [Game] GameSpeed. At 1 this behaves exactly like the normal clock.
/// </summary>
public static class GameClock
{
    private static readonly Stopwatch Watch = Stopwatch.StartNew();
    private static readonly DateTime StartUtc = DateTime.UtcNow;
    private static readonly long StartTick = Environment.TickCount64;
    private static double _speed = 1.0;

    public static double Speed
    {
        get => _speed;
        // Only meant to be set once at startup, before any agent starts.
        set => _speed = Math.Clamp(value, 0.1, 100.0);
    }

    /// <summary>Game-time replacement for Environment.TickCount64.</summary>
    public static long TickCount64 => StartTick + (long)(Watch.ElapsedMilliseconds * _speed);

    /// <summary>Game-time replacement for DateTime.UtcNow (runs Speed times faster than the wall clock).</summary>
    public static DateTime UtcNow => StartUtc.AddTicks((long)(Watch.Elapsed.Ticks * _speed));

    private static int Scale(int milliseconds)
        => milliseconds <= 0 || _speed == 1.0 ? milliseconds : Math.Max(1, (int)(milliseconds / _speed));

    private static TimeSpan Scale(TimeSpan delay)
        => delay <= TimeSpan.Zero || _speed == 1.0 ? delay : TimeSpan.FromTicks(Math.Max(TimeSpan.TicksPerMillisecond, (long)(delay.Ticks / _speed)));

    /// <summary>Game-time replacement for Task.Delay: waits delay/Speed in real time.</summary>
    public static Task Delay(int milliseconds) => Task.Delay(Scale(milliseconds));

    public static Task Delay(int milliseconds, CancellationToken token) => Task.Delay(Scale(milliseconds), token);

    public static Task Delay(TimeSpan delay) => Task.Delay(Scale(delay));

    public static Task Delay(TimeSpan delay, CancellationToken token) => Task.Delay(Scale(delay), token);
}
