using System;
using System.IO;

namespace GamingApp.Services;

public static class AppPaths
{
    private static readonly string AppDataRoot = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    public static readonly string Root = Path.Combine(AppDataRoot, "REPLAYX");
    private static readonly string LegacyRoot = Path.Combine(AppDataRoot, "GamingApp");

    public static readonly string DbFile = Path.Combine(Root, "appdata.db");
    public static readonly string BufferDir = Path.Combine(Root, "buffer");
    public static readonly string VideoBufferDir = Path.Combine(BufferDir, "video");
    public static readonly string AudioBufferDir = Path.Combine(BufferDir, "audio");
    public static readonly string WorkDir = Path.Combine(BufferDir, "work");
    public static readonly string LogDir = Path.Combine(Root, "logs");
    public static readonly string ThumbDir = Path.Combine(Root, "thumbs");
    public static readonly string UpdateDir = Path.Combine(Root, "update");
    public static readonly string ConfigFile = Path.Combine(Root, "config.json");

    public static void Ensure()
    {
        Directory.CreateDirectory(Root);
        // Preserve the existing local database when the product folder is renamed.
        try
        {
            var oldDb = Path.Combine(LegacyRoot, "appdata.db");
            if (!File.Exists(DbFile) && File.Exists(oldDb)) File.Copy(oldDb, DbFile);
        }
        catch { /* a failed migration must not damage the old database */ }
        Directory.CreateDirectory(VideoBufferDir);
        Directory.CreateDirectory(AudioBufferDir);
        Directory.CreateDirectory(WorkDir);
        Directory.CreateDirectory(LogDir);
        Directory.CreateDirectory(ThumbDir);
        Directory.CreateDirectory(UpdateDir);
    }

    public static string DefaultClipsRoot()
    {
        string preferred = @"D:\Gaming Clips";
        try
        {
            if (Directory.Exists(Path.GetPathRoot(preferred))) return preferred;
        }
        catch { }
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "GamingClips");
    }
}
