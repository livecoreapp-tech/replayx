using System;
using System.Collections.Generic;

namespace GamingApp.Models;

public class GameInfo
{
    public int Id { get; set; }
    public string Name { get; set; }
    public string Category { get; set; } = "Game";
    public bool Enabled { get; set; } = true;
    public bool AutoRecordEnabled { get; set; } = true;
    public bool AutoClipsEnabled { get; set; } = true;
    public int Priority { get; set; }
    public bool Detected { get; set; }
    public int ProcessId { get; set; }
    public string WindowTitle { get; set; } = "";
    public string Executables { get; set; } = "";
}

public class GameExecutable
{
    public int Id { get; set; }
    public int GameId { get; set; }
    public string ExeName { get; set; } = "";
}

public class EventConfig
{
    public int Id { get; set; }
    public int GameId { get; set; }
    public string GameName { get; set; } = "";
    public string EventKey { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public double PreSeconds { get; set; } = 30;
    public double PostSeconds { get; set; } = 15;
    public double CooldownSeconds { get; set; } = 10;
    public double MinIntervalSeconds { get; set; } = 5;
    public string StoragePath { get; set; } = "";
    public string Hotkey { get; set; } = "";
}

public class EventRule
{
    public int Id { get; set; }
    public int GameId { get; set; }
    public string EventKey { get; set; } = "";
    public string Source { get; set; } = "log";
    public string Path { get; set; } = "";
    public string Pattern { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public string Options { get; set; } = "";
}

public class ClipInfo
{
    public int Id { get; set; }
    public string GameName { get; set; } = "";
    public string EventKey { get; set; } = "";
    public string EventName { get; set; } = "";
    public string Title { get; set; } = "";
    public string FilePath { get; set; } = "";
    public string ThumbnailPath { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public double DurationSeconds { get; set; }
    public long FileSizeBytes { get; set; }
    public bool Favorite { get; set; }
    public string Source { get; set; } = "manual";
    public int Width { get; set; }
    public int Height { get; set; }

    public string DateText => CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd");
    public string TimeText => CreatedUtc.ToLocalTime().ToString("HH:mm:ss");
    public string SizeText => FormatSize(FileSizeBytes);
    public string DurationText => $"{(int)DurationSeconds / 60:00}:{(int)DurationSeconds % 60:00}";

    public static string FormatSize(long bytes)
    {
        if (bytes <= 0) return "0 B";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        int u = 0;
        while (v >= 1024 && u < units.Length - 1) { v /= 1024; u++; }
        return $"{v:0.##} {units[u]}";
    }
}

public class HotkeyConfig
{
    public int Id { get; set; }
    public string Action { get; set; } = "";
    public string Name { get; set; } = "";
    public string Combo { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool Conflict { get; set; }
}

public enum ChannelKind { Input = 0, Output = 1 }

public enum SourceMode
{
    None = 0,
    Microphone = 1,
    DeviceLoopback = 2,
    Process = 3,
    MonoMix = 4,
    Sound = 5
}

public class AudioChannelState
{
    public ChannelKind Kind { get; set; }
    public int Index { get; set; }
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public string DeviceId { get; set; } = "";
    public SourceMode Mode { get; set; } = SourceMode.None;
    public string ProcessName { get; set; } = "";
    public double Volume { get; set; } = 0.8;
    public bool Mute { get; set; }
    public bool Solo { get; set; }
    public bool Mono { get; set; }
    public string MonitorKey { get; set; } = "";
    public double MonitorVolume { get; set; }
    public bool Removable { get; set; } = true;
}

public class AudioState
{
    public const int MaxChannels = 12;
    public List<AudioChannelState> Inputs { get; set; } = new();
    public List<AudioChannelState> Outputs { get; set; } = new();
    public bool[,] Routes { get; set; } = new bool[MaxChannels, MaxChannels];
}

public class RecordingSettings
{
    public int BufferMinutes { get; set; } = 3;
    public int Fps { get; set; } = 60;
    public int VideoBitrateKbps { get; set; } = 12000;
    public string CaptureMode { get; set; } = "window";
    public bool CaptureMouse { get; set; }
    public bool AutoRecordOnStart { get; set; } = true;
    public string Encoder { get; set; } = "auto";
    public int SegmentSeconds { get; set; } = 10;
}

public class AppSettings
{
    public string ServerUrl { get; set; } = Services.SecureConfig.ServerUrl;
    public string ServerToken { get; set; } = "";
    public string ClipsRoot { get; set; } = "";
    public bool AutoCheckUpdates { get; set; } = true;
    public bool AutoInstallUpdates { get; set; } = true;
    public bool FpsOverlayEnabled { get; set; } = true;
    public string FpsOverlayStyle { get; set; } = "REPLAYX";
    public string FpsOverlayPosition { get; set; } = "Rechtsboven";
    public bool FpsOverlayShowCpu { get; set; } = true;
    public bool FpsOverlayShowGpu { get; set; } = true;
    public bool FpsOverlayShowRam { get; set; } = true;
    public string FpsOverlayBackground { get; set; } = "Dark";
    public bool AutoClipsEnabled { get; set; } = true;
    public bool AutoRecordOnStart { get; set; } = true;
    public bool SyncToServer { get; set; }
    public string Language { get; set; } = "nl";
    public int BufferMinutes { get; set; } = 3;
    public int ManualClipSeconds { get; set; } = 30;
    public int Fps { get; set; } = 60;
    public int VideoBitrateKbps { get; set; } = 12000;
    public string CaptureMode { get; set; } = "window";
    public bool CaptureMouse { get; set; }
    public string Encoder { get; set; } = "auto";
    public string Resolution { get; set; } = "1920x1080";
    public string CurrentVersion { get; set; } = "1.0.0";
    public int ClipRetentionAmount { get; set; }
    public string ClipRetentionUnit { get; set; } = "dagen";
    public bool ShareEnabled { get; set; }
    public string ShareDeviceId { get; set; } = "";
    public bool ShareConfigured { get; set; }
}

public class VersionInfo
{
    public string App { get; set; } = "replayx";
    public string Version { get; set; } = "0.0.0";
    public string Changelog { get; set; } = "";
    public string Url { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public long Size { get; set; }
    public bool Mandatory { get; set; }
    public DateTime? PublishedUtc { get; set; }
}

public class GameEventSignal
{
    public string GameName { get; set; } = "";
    public string EventKey { get; set; } = "";
    public string EventName { get; set; } = "";
    public DateTime TimestampUtc { get; set; } = DateTime.UtcNow;
    public string Source { get; set; } = "";
    public string Detail { get; set; } = "";
}
