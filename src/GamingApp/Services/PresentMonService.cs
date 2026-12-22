#nullable enable
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace GamingApp.Services;

/// <summary>Reads real per-present frame events from Intel PresentMon.</summary>
public sealed class PresentMonService : IDisposable
{
    private sealed record Frame(double TraceMs, long WallMs);

    private readonly object _gate = new();
    private readonly Dictionary<string, List<Frame>> _frames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, double> _fps = new(StringComparer.OrdinalIgnoreCase);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private Process? _process;
    private System.Threading.Timer? _refreshTimer;
    private System.Threading.Timer? _restartTimer;
    private volatile bool _wanted;
    private volatile bool _stopping;
    private int _appColumn = 0;
    private int _timeColumn = -1;

    public string Status { get; private set; } = "FPS-bron gestopt";
    public string? ExecutablePath { get; private set; }
    public bool IsRunning { get { lock (_gate) return _process is { HasExited: false }; } }
    public event Action? Changed;

    public void Start()
    {
        _wanted = true;
        _stopping = false;
        ExecutablePath = FindExecutable();
        if (ExecutablePath == null)
        {
            SetStatus("PresentMon ontbreekt; installeer Intel PresentMon om FPS te meten.");
            return;
        }
        _refreshTimer ??= new System.Threading.Timer(_ => Recompute(), null, 16, 16);
        Launch();
    }

    public void Stop()
    {
        _wanted = false;
        _stopping = true;
        _restartTimer?.Change(Timeout.Infinite, Timeout.Infinite);
        Process? p;
        lock (_gate)
        {
            p = _process;
            _process = null;
            _frames.Clear();
            _fps.Clear();
        }
        try { if (p is { HasExited: false }) p.Kill(entireProcessTree: true); } catch { }
        try { p?.Dispose(); } catch { }
        SetStatus("FPS-overlay wacht op een game");
    }

    private void Launch()
    {
        if (!_wanted || _stopping) return;
        try
        {
            lock (_gate)
            {
                _frames.Clear();
                _fps.Clear();
            }
            var psi = new ProcessStartInfo
            {
                FileName = ExecutablePath!,
                Arguments = "--output_stdout --no_console_stats --exclude dwm.exe --stop_existing_session",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                WorkingDirectory = Path.Combine(Path.GetTempPath(), "REPLAYX")
            };
            Directory.CreateDirectory(psi.WorkingDirectory);
            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) OnLine(e.Data); };
            p.ErrorDataReceived += (_, e) =>
            {
                if (!string.IsNullOrWhiteSpace(e.Data) && !_stopping)
                    SetStatus("PresentMon: " + e.Data.Trim());
            };
            p.Exited += (_, _) => OnExited();
            if (!p.Start()) throw new InvalidOperationException("PresentMon kon niet starten.");
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();
            lock (_gate) _process = p;
            SetStatus("FPS-meting actief");
        }
        catch (Exception ex)
        {
            SetStatus("FPS-meting niet beschikbaar: " + ex.Message);
        }
    }

    private void OnExited()
    {
        if (!_wanted || _stopping) return;
        SetStatus("PresentMon is gestopt; opnieuw proberen...");
        _restartTimer ??= new System.Threading.Timer(_ => Launch(), null, Timeout.Infinite, Timeout.Infinite);
        _restartTimer.Change(2000, Timeout.Infinite);
    }

    private void OnLine(string line)
    {
        if (line.StartsWith("Application,", StringComparison.OrdinalIgnoreCase))
        {
            var header = SplitCsv(line);
            _appColumn = Array.FindIndex(header, x => x.Equals("Application", StringComparison.OrdinalIgnoreCase));
            if (_appColumn < 0) _appColumn = 0;
            _timeColumn = Array.FindIndex(header, x => x.Equals("TimeInMs", StringComparison.OrdinalIgnoreCase));
            return;
        }

        var fields = SplitCsv(line);
        if (_appColumn >= fields.Length) return;
        var app = fields[_appColumn].Trim();
        if (string.IsNullOrWhiteSpace(app) || app.Equals("Application", StringComparison.OrdinalIgnoreCase)) return;

        double traceMs;
        if (_timeColumn >= 0 && _timeColumn < fields.Length &&
            double.TryParse(fields[_timeColumn], NumberStyles.Float, CultureInfo.InvariantCulture, out var t))
            traceMs = t;
        else
            traceMs = _clock.Elapsed.TotalMilliseconds;

        lock (_gate)
        {
            if (!_frames.TryGetValue(app, out var list)) _frames[app] = list = new List<Frame>(512);
            list.Add(new Frame(traceMs, _clock.ElapsedMilliseconds));
        }
    }

    private void Recompute()
    {
        long now = _clock.ElapsedMilliseconds;
        lock (_gate)
        {
            foreach (var (app, list) in _frames)
            {
                int remove = 0;
                while (remove < list.Count && now - list[remove].WallMs > 1500) remove++;
                if (remove > 0) list.RemoveRange(0, remove);
                if (list.Count == 0 || now - list[^1].WallMs > 1500)
                {
                    _fps.Remove(app);
                    continue;
                }

                double last = list[^1].TraceMs;
                double first = last;
                int count = 0;
                for (int i = list.Count - 1; i >= 0 && last - list[i].TraceMs <= 1000; i--)
                {
                    first = list[i].TraceMs;
                    count++;
                }
                double span = last - first;
                _fps[app] = count >= 2 && span > 0 ? (count - 1) * 1000.0 / span : count;
            }
        }
        Changed?.Invoke();
    }

    public double? GetFps(string? executable)
    {
        if (string.IsNullOrWhiteSpace(executable)) return null;
        string name = Path.GetFileName(executable);
        lock (_gate) return _fps.TryGetValue(name, out var value) ? value : null;
    }

    private void SetStatus(string status)
    {
        Status = status;
        Changed?.Invoke();
    }

    private static string[] SplitCsv(string line)
    {
        var fields = new List<string>();
        var value = new StringBuilder();
        bool quoted = false;
        for (int i = 0; i < line.Length; i++)
        {
            char c = line[i];
            if (c == '"')
            {
                if (quoted && i + 1 < line.Length && line[i + 1] == '"') { value.Append('"'); i++; }
                else quoted = !quoted;
            }
            else if (c == ',' && !quoted) { fields.Add(value.ToString()); value.Clear(); }
            else value.Append(c);
        }
        fields.Add(value.ToString());
        return fields.ToArray();
    }

    private static string? FindExecutable()
    {
        var candidates = new List<string>();
        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            candidates.Add(Path.Combine(dir.Trim(), "presentmon.exe"));

        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        candidates.Add(Path.Combine(local, "Microsoft", "WinGet", "Links", "presentmon.exe"));
        try
        {
            string packages = Path.Combine(local, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(packages))
                foreach (var dir in Directory.GetDirectories(packages, "Intel.PresentMon.Console_*"))
                    candidates.AddRange(Directory.GetFiles(dir, "presentmon.exe", SearchOption.AllDirectories));
        }
        catch { }
        candidates.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PresentMon", "presentmon.exe"));
        return candidates.FirstOrDefault(File.Exists);
    }

    public void Dispose()
    {
        Stop();
        _refreshTimer?.Dispose();
        _restartTimer?.Dispose();
    }
}
