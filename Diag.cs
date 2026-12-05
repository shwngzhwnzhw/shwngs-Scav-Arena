using System.Diagnostics;
using System.Text;

namespace ScavArena;

/// <summary>
/// "Log Hitches": times the mod's heavier calls and, when a frame was slow, logs what the mod did in it.
/// Costs nothing while off (Start returns 0).
/// </summary>
internal static class Diag
{
    public static bool Enabled;
    private static readonly StringBuilder Frame = new StringBuilder();

    public static long Start() => Enabled ? Stopwatch.GetTimestamp() : 0L;

    public static void Stop(string what, long start)
    {
        if (!Enabled || start == 0L) return;
        double ms = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
        if (Frame.Length > 0) Frame.Append(", ");
        Frame.Append(what).Append(' ').Append(ms.ToString("F1")).Append(" ms");
    }

    /// <summary>Called once per frame from Plugin.Update. Returns the mod's work since the last call and clears it.</summary>
    public static string Take()
    {
        if (Frame.Length == 0) return "nothing";
        string s = Frame.ToString();
        Frame.Length = 0;
        return s;
    }
}
