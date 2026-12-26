using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Solidworks_MCP_NET.Services;

/// <summary>
/// How much of Windows' resources the SolidWorks process holds. Found by testing on SolidWorks 2026: every document shown
/// in a window (new or opened, part or assembly) takes about 12 threads, 110 handles and 30-250 MB that SolidWorks keeps
/// after the document is closed. Hidden documents take none. A session that had opened a few hundred documents had
/// 1564 threads, 16384 handles and 9.4 GB of private memory, showed a low-resources warning and then crashed.
/// </summary>
public static class SolidWorksResources
{
    // warn well before the level SolidWorks crashed at
    private const int ThreadLimit = 1000, HandleLimit = 12000;
    private const long PrivateLimitMb = 8 * 1024;

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr process, uint flags);   // 0 GDI objects, 1 USER objects

    /// <summary>Usage of the first running SolidWorks process and a warning when it is high, or nulls if none runs.</summary>
    public static (object? Usage, string? Warning) Check()
    {
        var procs = Process.GetProcessesByName("SLDWORKS");
        try
        {
            if (procs.Length == 0) return (null, null);
            var p = procs[0];
            p.Refresh();
            long privateMb = p.PrivateMemorySize64 / (1024 * 1024);
            int threads = p.Threads.Count, handles = p.HandleCount;
            uint gdi = 0, user = 0;
            try { gdi = GetGuiResources(p.Handle, 0); user = GetGuiResources(p.Handle, 1); } catch { /* no access */ }
            var usage = new { private_memory_mb = privateMb, threads, handles, gdi_objects = gdi, user_objects = user };
            string? warning = threads > ThreadLimit || handles > HandleLimit || privateMb > PrivateLimitMb
                ? $"SolidWorks is using {privateMb / 1024.0:0.0} GB of memory, {threads} threads and {handles} handles. It keeps resources from " +
                  "every document window it has shown, even after closing it, and at this level it slows down and can crash. Save your work " +
                  "and restart SolidWorks."
                : null;
            return (usage, warning);
        }
        finally { foreach (var p in procs) p.Dispose(); }
    }
}
