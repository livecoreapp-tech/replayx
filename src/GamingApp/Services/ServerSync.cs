using System;
using System.Threading.Tasks;
using GamingApp.Models;

namespace GamingApp.Services;

/// <summary>Pushes clip metadata and settings to the update server when sync is enabled.</summary>
public sealed class ServerSync
{
    private const string AppName = "gamingapp";
    private readonly ApiClient _api;
    private readonly Func<AppSettings> _settings;

    public string LastError { get; private set; } = "";
    public DateTime LastSyncUtc { get; private set; }

    public ServerSync(ApiClient api, Func<AppSettings> settings)
    {
        _api = api;
        _settings = settings;
    }

    private bool Enabled => _settings()?.SyncToServer == true;

    public async Task<bool> PushClipAsync(ClipInfo clip)
    {
        if (!Enabled || clip == null) return false;
        try
        {
            await _api.PostJsonAsync<object>($"api/clips/{AppName}", new
            {
                clip = new
                {
                    id = clip.Id,
                    game = clip.GameName,
                    eventKey = clip.EventKey,
                    eventName = clip.EventName,
                    title = clip.Title,
                    file = System.IO.Path.GetFileName(clip.FilePath),
                    createdUtc = clip.CreatedUtc.ToString("o"),
                    duration = Math.Round(clip.DurationSeconds, 1),
                    size = clip.FileSizeBytes,
                    favorite = clip.Favorite,
                    source = clip.Source
                }
            });
            LastSyncUtc = DateTime.UtcNow;
            LastError = "";
            App.Log("SYNC", $"clip doorgestuurd: {clip.Title}");
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            App.Log("SYNC", "clip sync mislukt: " + ex.Message);
            return false;
        }
    }

    public async Task<bool> PushSettingsAsync()
    {
        if (!Enabled) return false;
        var s = _settings();
        try
        {
            await _api.PostJsonAsync<object>($"api/settings/{AppName}", new
            {
                app = AppName,
                clientVersion = s.CurrentVersion,
                bufferMinutes = s.BufferMinutes,
                fps = s.Fps,
                videoBitrateKbps = s.VideoBitrateKbps,
                captureMode = s.CaptureMode,
                encoder = s.Encoder,
                clipsRoot = s.ClipsRoot,
                language = s.Language,
                machine = Environment.MachineName
            });
            LastSyncUtc = DateTime.UtcNow;
            LastError = "";
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            App.Log("SYNC", "settings sync mislukt: " + ex.Message);
            return false;
        }
    }

    public async Task<bool> PushHealthAsync(bool recording, string game, int clipCount)
    {
        if (!Enabled) return false;
        try
        {
            await _api.PostJsonAsync<object>($"api/settings/{AppName}", new
            {
                recording,
                game,
                clips = clipCount,
                seenUtc = DateTime.UtcNow.ToString("o"),
                machine = Environment.MachineName
            });
            LastSyncUtc = DateTime.UtcNow;
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            return false;
        }
    }
}
