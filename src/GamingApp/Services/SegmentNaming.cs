using System;
using System.IO;

namespace GamingApp.Services;

/// <summary>Chooses segment file names that can actually be created on disk.</summary>
public static class SegmentNaming
{
    /// <summary>
    /// Returns the first index (>= from) whose file for the given format string can be created or opened.
    /// Format example: "seg_{0:D5}.mp4". Falls back to <paramref name="from"/>.
    /// </summary>
    public static int PickWritableStart(string dir, string format, int from = 1, int attempts = 64)
    {
        try { Directory.CreateDirectory(dir); } catch { }
        for (int i = 0; i < attempts; i++)
        {
            int n = from + i;
            string path;
            try { path = Path.Combine(dir, string.Format(format, n)); }
            catch { return from; }
            try
            {
                if (File.Exists(path))
                {
                    using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read)) { }
                    return n;
                }
                using (File.Create(path)) { }
                try { File.Delete(path); } catch { }
                return n;
            }
            catch { }
        }
        return from;
    }
}
