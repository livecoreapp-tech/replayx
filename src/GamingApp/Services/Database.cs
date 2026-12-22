using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using GamingApp.Models;
using Microsoft.Data.Sqlite;

namespace GamingApp.Services;

public sealed class Database : IDisposable
{
    private static readonly Lazy<Database> _instance = new(() => new Database());
    public static Database Instance => _instance.Value;

    private readonly SqliteConnection _conn;
    private readonly object _lock = new();

    private Database()
    {
        AppPaths.Ensure();
        try
        {
            var legacy = Path.Combine(AppPaths.Root, "gamingapp.db");
            if (!File.Exists(AppPaths.DbFile) && File.Exists(legacy))
                File.Copy(legacy, AppPaths.DbFile);
        }
        catch { }
        var cs = new SqliteConnectionStringBuilder
        {
            DataSource = AppPaths.DbFile,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();
        _conn = new SqliteConnection(cs);
        _conn.Open();
        Exec("PRAGMA journal_mode=MEMORY;");
        Exec("PRAGMA foreign_keys=ON;");
        CreateSchema();
        Seed();
        EnsureReplayXVideoDefaults();
        EnsureClipShortcutDefault();
        EnsureEventPresets();
        FixMicRoutes();
    }

    /// <summary>Eenmalig: disable direct mic loopback to speakers/headphones. Recording
    /// and the REPLAYX recording bus remain available; self-monitoring is opt-in.</summary>
    private void FixMicRoutes()
    {
        if (GetSetting("mic_routing_fixed_v2") != "1")
        {
            try
            {
                Exec(@"UPDATE audio_routes SET enabled=0
                       WHERE output_idx IN (SELECT idx FROM audio_channels WHERE kind=1 AND device_id <> '')
                         AND input_idx IN (SELECT idx FROM audio_channels WHERE kind=0 AND mode=1);");
                Exec(@"UPDATE audio_channels SET monitor_key='', monitor_vol=0
                       WHERE kind=0 AND mode=1;");
                SetSetting("mic_routing_fixed_v2", "1");
            }
            catch { }
        }
        if (GetSetting("monomix_routing_fixed") != "1")
        {
            try
            {
                // MonoMix = gemiddelde van álle invoeren (incl. microfoon); niet luisteren
                Exec(@"UPDATE audio_routes SET enabled=0
                       WHERE output_idx IN (SELECT idx FROM audio_channels WHERE kind=1 AND device_id <> '')
                         AND input_idx IN (SELECT idx FROM audio_channels WHERE kind=0 AND mode = 4);");
                SetSetting("monomix_routing_fixed", "1");
            }
            catch { }
        }
    }

    public void Dispose()
    {
        lock (_lock) { _conn.Dispose(); }
    }

    private void Exec(string sql, Action<SqliteCommand> bind = null)
    {
        lock (_lock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = sql;
            bind?.Invoke(cmd);
            cmd.ExecuteNonQuery();
        }
    }

    private T Scalar<T>(string sql, Action<SqliteCommand> bind = null)
    {
        lock (_lock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = sql;
            bind?.Invoke(cmd);
            var r = cmd.ExecuteScalar();
            if (r == null || r is DBNull) return default;
            return (T)Convert.ChangeType(r, typeof(T));
        }
    }

    private List<T> Query<T>(string sql, Func<SqliteDataReader, T> map, Action<SqliteCommand> bind = null)
    {
        lock (_lock)
        {
            var list = new List<T>();
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = sql;
            bind?.Invoke(cmd);
            using var rd = cmd.ExecuteReader();
            while (rd.Read()) list.Add(map(rd));
            return list;
        }
    }

    private long Insert(string sql, Action<SqliteCommand> bind)
    {
        lock (_lock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = sql;
            bind?.Invoke(cmd);
            cmd.ExecuteNonQuery();
            using var idCmd = _conn.CreateCommand();
            idCmd.CommandText = "SELECT last_insert_rowid();";
            return (long)idCmd.ExecuteScalar();
        }
    }

    private void EnsureColumn(string table, string column, string decl)
    {
        lock (_lock)
        {
            using var cmd = _conn.CreateCommand();
            cmd.CommandText = $"PRAGMA table_info({table});";
            using var rd = cmd.ExecuteReader();
            bool found = false;
            while (rd.Read())
                if (string.Equals(rd.GetString(1), column, StringComparison.OrdinalIgnoreCase))
                    found = true;
            rd.Close();
            if (found) return;
            using var alter = _conn.CreateCommand();
            alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {decl};";
            alter.ExecuteNonQuery();
        }
    }

    // ------------------------------------------------------------------ schema
    private void CreateSchema()
    {
        Exec(@"CREATE TABLE IF NOT EXISTS games(
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            name TEXT NOT NULL UNIQUE,
            category TEXT NOT NULL DEFAULT 'Game',
            enabled INTEGER NOT NULL DEFAULT 1,
            priority INTEGER NOT NULL DEFAULT 0,
            auto_record_enabled INTEGER NOT NULL DEFAULT 1,
            auto_clips_enabled INTEGER NOT NULL DEFAULT 1);");
        EnsureColumn("games", "auto_record_enabled", "INTEGER NOT NULL DEFAULT 1");
        EnsureColumn("games", "auto_clips_enabled", "INTEGER NOT NULL DEFAULT 1");
        Exec(@"CREATE TABLE IF NOT EXISTS game_executables(
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            game_id INTEGER NOT NULL,
            exe_name TEXT NOT NULL,
            FOREIGN KEY(game_id) REFERENCES games(id) ON DELETE CASCADE,
            UNIQUE(game_id, exe_name));");
        Exec(@"CREATE TABLE IF NOT EXISTS events(
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            game_id INTEGER NOT NULL,
            event_key TEXT NOT NULL,
            name TEXT NOT NULL,
            enabled INTEGER NOT NULL DEFAULT 1,
            pre_seconds REAL NOT NULL DEFAULT 30,
            post_seconds REAL NOT NULL DEFAULT 15,
            cooldown_seconds REAL NOT NULL DEFAULT 10,
            min_interval_seconds REAL NOT NULL DEFAULT 5,
            storage_path TEXT NOT NULL DEFAULT '',
            UNIQUE(game_id, event_key),
            FOREIGN KEY(game_id) REFERENCES games(id) ON DELETE CASCADE);");
        Exec(@"CREATE TABLE IF NOT EXISTS event_rules(
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            game_id INTEGER NOT NULL,
            event_key TEXT NOT NULL,
            source TEXT NOT NULL DEFAULT 'log',
            path TEXT NOT NULL DEFAULT '',
            pattern TEXT NOT NULL DEFAULT '',
            enabled INTEGER NOT NULL DEFAULT 1,
            options TEXT NOT NULL DEFAULT '',
            FOREIGN KEY(game_id) REFERENCES games(id) ON DELETE CASCADE);");
        Exec(@"CREATE TABLE IF NOT EXISTS clips(
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            game_name TEXT NOT NULL,
            event_key TEXT NOT NULL DEFAULT '',
            event_name TEXT NOT NULL DEFAULT '',
            title TEXT NOT NULL DEFAULT '',
            file_path TEXT NOT NULL,
            thumbnail_path TEXT NOT NULL DEFAULT '',
            created_utc TEXT NOT NULL,
            duration_seconds REAL NOT NULL DEFAULT 0,
            file_size_bytes INTEGER NOT NULL DEFAULT 0,
            favorite INTEGER NOT NULL DEFAULT 0,
            source TEXT NOT NULL DEFAULT 'manual',
            width INTEGER NOT NULL DEFAULT 0,
            height INTEGER NOT NULL DEFAULT 0);");
        Exec(@"CREATE TABLE IF NOT EXISTS audio_channels(
            kind INTEGER NOT NULL,
            idx INTEGER NOT NULL,
            chan_key TEXT NOT NULL DEFAULT '',
            name TEXT NOT NULL DEFAULT '',
            device_id TEXT NOT NULL DEFAULT '',
            mode INTEGER NOT NULL DEFAULT 0,
            process_name TEXT NOT NULL DEFAULT '',
            volume REAL NOT NULL DEFAULT 0.8,
            mute INTEGER NOT NULL DEFAULT 0,
            solo INTEGER NOT NULL DEFAULT 0,
            mono INTEGER NOT NULL DEFAULT 0,
            monitor_key TEXT NOT NULL DEFAULT '',
            monitor_vol REAL NOT NULL DEFAULT 0,
            PRIMARY KEY(kind, idx));");
        EnsureColumn("audio_channels", "chan_key", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn("audio_channels", "monitor_key", "TEXT NOT NULL DEFAULT ''");
        EnsureColumn("audio_channels", "monitor_vol", "REAL NOT NULL DEFAULT 0");
        Exec(@"CREATE TABLE IF NOT EXISTS audio_routes(
            input_idx INTEGER NOT NULL,
            output_idx INTEGER NOT NULL,
            enabled INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY(input_idx, output_idx));");
        Exec(@"CREATE TABLE IF NOT EXISTS hotkeys(
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            action TEXT NOT NULL UNIQUE,
            name TEXT NOT NULL DEFAULT '',
            combo TEXT NOT NULL DEFAULT '',
            enabled INTEGER NOT NULL DEFAULT 1);");
        Exec(@"CREATE TABLE IF NOT EXISTS settings(
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL DEFAULT '');");
    }

    // ------------------------------------------------------------------- seed
    private void EnsureReplayXVideoDefaults()
    {
        if (GetSetting("replayx_video_defaults_v1", "0") == "1") return;

        // Upgrade only untouched first-install defaults; preserve user-selected values.
        if (GetSetting("fps", "") is "" or "30") SetSetting("fps", "60");
        if (GetSetting("resolution", "") is "" or "source") SetSetting("resolution", "1920x1080");
        SetSetting("replayx_video_defaults_v1", "1");
    }

    private void EnsureClipShortcutDefault()
    {
        if (GetSetting("replayx_clip_shortcut_v1", "0") == "1") return;
        try
        {
            var clip = GetHotkeys().FirstOrDefault(h => h.Action == "clip");
            if (clip == null)
                SaveHotkey(new HotkeyConfig { Action = "clip", Name = "Clip opslaan", Combo = "Ctrl+Shift+S", Enabled = true });
            else if (clip.Combo == "F8")
            {
                clip.Combo = "Ctrl+Shift+S";
                SaveHotkey(clip);
            }
            SetSetting("replayx_clip_shortcut_v1", "1");
        }
        catch { }
    }

    private void Seed()
    {
        if (Scalar<long>("SELECT COUNT(*) FROM games;") > 0) return;

        var games = new (string Name, string Category, int Priority, string[] Exes)[]
        {
            ("Fortnite", "Battle Royale", 10, new[]{"FortniteClient-Win64-Shipping.exe","FortniteLauncher.exe","FortniteClient-Win64-Shipping_EAC.exe","FortniteClient-Win64-Shipping_BE.exe"}),
            ("Rocket League", "Sport", 10, new[]{"RocketLeague.exe"}),
            ("GTA V", "Action", 10, new[]{"GTA5.exe","GTA5_BE.exe"}),
            ("FiveM", "RP", 30, new[]{"FiveM.exe","FiveM_GTAProcess.exe","FiveM_BE.exe"}),
            ("Euro Truck Simulator 2", "Simulator", 10, new[]{"eurotrucks2.exe"}),
            ("TruckersMP", "MP", 40, new[]{"TruckersMP Launcher.exe","TruckersMP.exe","truckersmp.exe"}),
            ("American Truck Simulator", "Simulator", 10, new[]{"amtrucks.exe"}),
            ("Counter-Strike 2", "FPS", 10, new[]{"cs2.exe"}),
            ("VALORANT", "FPS", 10, new[]{"VALORANT-Win64-Shipping.exe","RiotClientServices.exe"}),
            ("Apex Legends", "FPS", 10, new[]{"r5apex.exe"}),
            ("Call of Duty: Warzone", "FPS", 10, new[]{"cod.exe","ModernWarfare.exe"}),
            ("PUBG: Battlegrounds", "FPS", 10, new[]{"TslGame.exe"}),
            ("Rust", "Survival", 10, new[]{"RustClient.exe"}),
            ("Dota 2", "MOBA", 10, new[]{"dota2.exe"}),
            ("League of Legends", "MOBA", 10, new[]{"LeagueClient.exe"}),
            ("The Finals", "FPS", 10, new[]{"Discovery.exe"}),
            ("Overwatch 2", "FPS", 10, new[]{"Overwatch.exe"}),
            ("Rainbow Six Siege", "FPS", 10, new[]{"RainbowSix.exe"}),
            ("Minecraft", "Sandbox", 10, new[]{"javaw.exe"}),
            ("DayZ", "Survival", 10, new[]{"DayZDiag_x64.exe","DayZ_x64.exe"}),
            ("Arma Reforger", "Simulator", 10, new[]{"ArmaReforger_x64.exe"}),
            ("Assetto Corsa Competizione", "Simulator", 10, new[]{"ACC.exe"}),
            ("F1 24", "Sport", 10, new[]{"F1_24.exe"}),
            ("Elden Ring", "RPG", 10, new[]{"eldenring.exe"}),
            ("Cyberpunk 2077", "RPG", 10, new[]{"Cyberpunk2077.exe"}),
            ("Other", "Other", 1, new string[0])
        };

        foreach (var g in games)
        {
            long gid = Insert("INSERT INTO games(name, category, enabled, priority) VALUES(@n,@c,1,@p);",
                c => { c.Parameters.AddWithValue("@n", g.Name); c.Parameters.AddWithValue("@c", g.Category); c.Parameters.AddWithValue("@p", g.Priority); });
            foreach (var e in g.Exes)
                Exec("INSERT OR IGNORE INTO game_executables(game_id, exe_name) VALUES(@g,@e);",
                    c => { c.Parameters.AddWithValue("@g", gid); c.Parameters.AddWithValue("@e", e); });
            foreach (var ev in DefaultEvents(g.Name))
            {
                Exec(@"INSERT INTO events(game_id, event_key, name, enabled, pre_seconds, post_seconds, cooldown_seconds, min_interval_seconds, storage_path)
                       VALUES(@g,@k,@n,1,@pre,@post,@cd,@mi,'');",
                    c =>
                    {
                        c.Parameters.AddWithValue("@g", gid);
                        c.Parameters.AddWithValue("@k", ev.Key);
                        c.Parameters.AddWithValue("@n", ev.Name);
                        c.Parameters.AddWithValue("@pre", ev.Pre);
                        c.Parameters.AddWithValue("@post", ev.Post);
                        c.Parameters.AddWithValue("@cd", ev.Cd);
                        c.Parameters.AddWithValue("@mi", ev.Min);
                    });
            }
            foreach (var r in FullRules(g.Name))
            {
                Exec(@"INSERT INTO event_rules(game_id, event_key, source, path, pattern, enabled, options)
                       VALUES(@g,@k,@s,@p,@r,1,@o);",
                    c =>
                    {
                        c.Parameters.AddWithValue("@g", gid);
                        c.Parameters.AddWithValue("@k", r.Key);
                        c.Parameters.AddWithValue("@s", r.Source);
                        c.Parameters.AddWithValue("@p", ExpandPath(r.Path));
                        c.Parameters.AddWithValue("@r", r.Pattern);
                        c.Parameters.AddWithValue("@o", r.Options);
                    });
            }
        }

        SeedAudio();
        SeedHotkeys();
        SetSetting("clips_root", AppPaths.DefaultClipsRoot());
        SetSetting("server_url", "http://192.168.1.42:8090");
        SetSetting("version", "1.0.0");
        SetSetting("buffer_minutes", "3");
        SetSetting("fps", "60");
        SetSetting("video_bitrate", "12000");
        SetSetting("resolution", "1920x1080");
        SetSetting("capture_mode", "window");
        SetSetting("auto_check_updates", "1");
        SetSetting("auto_record", "1");
    }

    private static (string Key, string Name, double Pre, double Post, double Cd, double Min)[] DefaultEvents(string game)
    {
        switch (game)
        {
            case "Fortnite":
                return new[]
                {
                    Ev("kill", "Kill", 30, 15, 8, 5),
                    Ev("multi_kill", "Meerdere kills", 40, 20, 15, 15),
                    Ev("death", "Death", 30, 10, 8, 5),
                    Ev("knock", "Knock/Eliminatie", 30, 15, 8, 5),
                    Ev("low_hp", "Low HP", 20, 10, 20, 15),
                    Ev("victory", "Victory Royale", 60, 30, 30, 30),
                    Ev("combat", "Combat moment", 25, 15, 30, 20),
                    Ev("storm", "Storm/Zone", 20, 10, 30, 20),
                };
            case "Rocket League":
                return new[]
                {
                    Ev("goal", "Eigen doelpunt", 30, 15, 5, 5),
                    Ev("opp_goal", "Tegendoelpunt", 30, 15, 5, 5),
                    Ev("save", "Save", 25, 10, 8, 5),
                    Ev("assist", "Assist", 25, 10, 8, 5),
                    Ev("shot", "Shot", 20, 8, 6, 4),
                    Ev("demo", "Demolition", 20, 8, 6, 4),
                    Ev("overtime", "Overtime", 45, 30, 20, 20),
                    Ev("win", "Match win", 60, 30, 20, 20),
                };
            case "GTA V":
            case "FiveM":
                return new[]
                {
                    Ev("kill", "Kill", 30, 15, 8, 5),
                    Ev("death", "Death", 30, 15, 8, 5),
                    Ev("shooting", "Schoten", 20, 10, 20, 15),
                    Ev("crash", "Crash/ botsing", 20, 15, 15, 10),
                    Ev("police", "Politie / interactie", 30, 20, 20, 15),
                    Ev("combat", "Combat", 30, 20, 25, 20),
                    Ev("chase", "Achtervolging", 40, 30, 30, 25),
                };
            case "Euro Truck Simulator 2":
            case "American Truck Simulator":
            case "TruckersMP":
                return new[]
                {
                    Ev("crash", "Crash / zware botsing", 25, 15, 15, 10),
                    Ev("damage", "Schade", 20, 10, 15, 10),
                    Ev("near_miss", "Bijna-ongeval", 20, 10, 12, 8),
                    Ev("delivery", "Delivery afgerond", 45, 30, 20, 20),
                    Ev("traffic", "Bijzondere verkeerssituatie", 25, 15, 20, 15),
                };
            default:
                return new[]
                {
                    Ev("kill", "Kill", 30, 15, 8, 5),
                    Ev("death", "Death", 30, 15, 8, 5),
                    Ev("victory", "Victory / Win", 60, 30, 30, 30),
                    Ev("crash", "Crash", 25, 15, 15, 10),
                };
        }
    }

    private static (string Key, string Name, double Pre, double Post, double Cd, double Min) Ev(
        string k, string n, double pre, double post, double cd, double mi)
        => (k, n, pre, post, cd, mi);

    private static (string Key, string Source, string Path, string Pattern, string Options)[] DefaultRules(string game)
    {
        var ets2Log = @"{Documents}\ETS2\game.log.txt";
        var atsLog = @"{Documents}\ATS\game.log.txt";
        var fivemLog = @"{LocalAppData}\FiveM\FiveM.log";
        switch (game)
        {
            case "Euro Truck Simulator 2":
                return new[]
                {
                    R("delivery", "log", ets2Log, @"(?i)(delivery (finished|completed)|job (finished|completed)|cargo delivered)", ""),
                    R("damage", "log", ets2Log, @"(?i)(damage|collision|crash).{0,40}(truck|trailer|vehicle)?", ""),
                    R("crash", "log", ets2Log, @"(?i)(heavy (impact|collision)|truck (damage|crash))", ""),
                    R("near_miss", "log", ets2Log, @"(?i)(near[- ]?miss|almost hit|close call)", ""),
                    A("crash", 0.72, 2.5),
                    A("near_miss", 0.6, 1.5),
                };
            case "American Truck Simulator":
                return new[]
                {
                    R("delivery", "log", atsLog, @"(?i)(delivery (finished|completed)|job (finished|completed)|cargo delivered)", ""),
                    R("damage", "log", atsLog, @"(?i)(damage|collision|crash)", ""),
                    R("crash", "log", atsLog, @"(?i)(heavy (impact|collision)|truck (damage|crash))", ""),
                    A("crash", 0.72, 2.5),
                };
            case "TruckersMP":
                return new[]
                {
                    R("delivery", "log", ets2Log, @"(?i)(delivery (finished|completed)|job (finished|completed)|cargo delivered)", ""),
                    R("crash", "log", ets2Log, @"(?i)(damage|collision|crash)", ""),
                    R("traffic", "log", ets2Log, @"(?i)(traffic|overtak|passing)", ""),
                    A("crash", 0.72, 2.5),
                };
            case "FiveM":
                return new[]
                {
                    R("crash", "log", fivemLog, @"(?i)(crash|access violation|game crashed)", ""),
                    R("death", "log", fivemLog, @"(?i)(died|death|killed by)", ""),
                    R("kill", "log", fivemLog, @"(?i)(killed|eliminated)", ""),
                    A("combat", 0.68, 3.0),
                };
            case "GTA V":
                return new[]
                {
                    R("crash", "ocr", "", @"(?i)(wasted|crashed)", "{\"interval\":2}"),
                    A("shooting", 0.66, 2.0),
                    A("combat", 0.7, 4.0),
                };
            case "Fortnite":
                return new[]
                {
                    R("victory", "ocr", "", @"(?i)(victory royale)", "{\"interval\":1.5,\"region\":\"0,0,1920,1080\"}"),
                    A("combat", 0.66, 4.0),
                    A("kill", 0.78, 6.0),
                };
            case "Rocket League":
                return new[]
                {
                    R("goal", "ocr", "", @"(?i)(goal|doelpunt|own goal)", "{\"interval\":1.5,\"region\":\"0,0,1920,1080\"}"),
                    R("opp_goal", "ocr", "", @"(?i)(opponent scored|opposing team scored|conceded|goal against|tegen doelpunt|tegenstander scoort)", "{\"interval\":1.5,\"region\":\"0,0,1920,1080\"}"),
                    R("win", "ocr", "", @"(?i)(victory|match won|you win|winner|gewonnen|victory|winner)", "{\"interval\":2.5,\"region\":\"0,0,1920,1080\"}"),
                    A("goal", 0.8, 6.0),
                    A("save", 0.75, 5.0),
                    A("assist", 0.75, 8.0),
                    A("demo", 0.78, 6.0),
                    A("opp_goal", 0.78, 6.0),
                    A("win", 0.75, 25.0),
                };
            default:
                return Array.Empty<(string, string, string, string, string)>();
        }
    }

    private static (string Key, string Source, string Path, string Pattern, string Options) R(
        string k, string s, string p, string pat, string o) => (k, s, p, pat, o);
    private static (string Key, string Source, string Path, string Pattern, string Options) A(
        string k, double threshold, double gap) =>
        (k, "audio", "", "", $"{{\"channel\":1,\"threshold\":{threshold.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"min_gap\":{gap.ToString(System.Globalization.CultureInfo.InvariantCulture)}}}");

    private const string VictoryPattern =
        @"(?i)(victory|victoire|you win|winner winner|wins? the (match|game)|you are (the )?(winner|champion)|match won|first place)";

    private static bool IsVictoryKey(string key)
        => key.Equals("victory", StringComparison.OrdinalIgnoreCase) || key.Equals("win", StringComparison.OrdinalIgnoreCase);

    /// <summary>Elke game-events krijgt minstens één kant-en-klare detectieregel + OCR voor victory-achtige events.</summary>
    private static (string Key, string Source, string Path, string Pattern, string Options)[] FullRules(string game)
    {
        var list = new List<(string Key, string Source, string Path, string Pattern, string Options)>(DefaultRules(game));
        foreach (var ev in DefaultEvents(game))
        {
            if (!list.Any(r => r.Key == ev.Key))
                list.Add(FallbackRule(ev.Key));
            if (IsVictoryKey(ev.Key) && !list.Any(r => r.Key == ev.Key && r.Source == "ocr"))
                list.Add(R(ev.Key, "ocr", "", VictoryPattern, "{\"interval\":2.5}"));
        }
        return list.ToArray();
    }

    private static (string Key, string Source, string Path, string Pattern, string Options) FallbackRule(string key)
    {
        (double th, double gap) = key switch
        {
            "kill" => (0.78, 6),
            "multi_kill" => (0.8, 15),
            "death" => (0.72, 5),
            "knock" => (0.75, 8),
            "low_hp" => (0.7, 15),
            "victory" => (0.75, 25),
            "combat" => (0.66, 4),
            "storm" => (0.7, 20),
            "goal" => (0.8, 6),
            "opp_goal" => (0.78, 6),
            "save" => (0.75, 5),
            "assist" => (0.75, 8),
            "shot" => (0.72, 4),
            "demo" => (0.78, 6),
            "overtime" => (0.7, 20),
            "win" => (0.75, 25),
            "shooting" => (0.66, 2),
            "crash" => (0.72, 2.5),
            "damage" => (0.72, 10),
            "near_miss" => (0.6, 1.5),
            "delivery" => (0.7, 15),
            "traffic" => (0.7, 15),
            "police" => (0.7, 20),
            "chase" => (0.7, 25),
            _ => (0.7, 10)
        };
        return A(key, th, gap);
    }

    /// <summary>Vult ontbrekende standaard-events en -regels aan (eenmalig per DB).</summary>
    public void EnsureEventPresets()
    {
        if (GetSetting("event_presets_v2", "0") == "1") return;
        try
        {
            Exec("DELETE FROM event_rules WHERE source NOT IN ('log','audio','ocr');");
            foreach (var g in GetGames())
            {
                foreach (var ev in DefaultEvents(g.Name))
                    AddEvent(g.Id, ev.Key, ev.Name, ev.Pre, ev.Post, ev.Cd, ev.Min);
                foreach (var r in FullRules(g.Name))
                {
                    if (Scalar<long>("SELECT COUNT(*) FROM event_rules WHERE game_id=@g AND event_key=@k AND source=@s;",
                            c =>
                            {
                                c.Parameters.AddWithValue("@g", g.Id);
                                c.Parameters.AddWithValue("@k", r.Key);
                                c.Parameters.AddWithValue("@s", r.Source);
                            }) > 0) continue;
                    AddRule(new EventRule
                    {
                        GameId = g.Id,
                        EventKey = r.Key,
                        Source = r.Source,
                        Path = ExpandPath(r.Path ?? ""),
                        Pattern = r.Pattern ?? "",
                        Enabled = true,
                        Options = r.Options ?? ""
                    });
                }
            }
            SetSetting("event_presets_v2", "1");
        }
        catch { }
    }

    public static string ExpandPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return path;
        return path
            .Replace("{Documents}", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments))
            .Replace("{LocalAppData}", Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData))
            .Replace("{AppData}", Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData))
            .Replace("{UserProfile}", Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    }

    private void SeedAudio()
    {
        string[] inNames = { "Microfoon", "Game", "Discord / Voice Chat", "Muziek", "Custom / Input 5" };
        string[] outNames = { "Headset", "Speakers", "Stream", "Recording", "Custom Output 5" };
        for (int i = 0; i < 5; i++)
        {
            int mode = i == 0 ? (int)SourceMode.Microphone : (int)SourceMode.Process;
            Exec("INSERT OR IGNORE INTO audio_channels(kind, idx, chan_key, name, mode, volume) VALUES(0,@i,@ck,@n,@m,0.8);",
                c => { c.Parameters.AddWithValue("@i", i); c.Parameters.AddWithValue("@ck", "in:legacy" + i); c.Parameters.AddWithValue("@n", inNames[i]); c.Parameters.AddWithValue("@m", mode); });
            Exec("INSERT OR IGNORE INTO audio_channels(kind, idx, chan_key, name, mode, volume) VALUES(1,@i,@ck,@n,0,0.8);",
                c => { c.Parameters.AddWithValue("@i", i); c.Parameters.AddWithValue("@ck", i == 3 ? "recording" : "out:legacy" + i); c.Parameters.AddWithValue("@n", outNames[i]); });
        }
        void Route(int i, int o, int on = 1)
            => Exec("INSERT OR IGNORE INTO audio_routes(input_idx, output_idx, enabled) VALUES(@i,@o,@e);",
                c => { c.Parameters.AddWithValue("@i", i); c.Parameters.AddWithValue("@o", o); c.Parameters.AddWithValue("@e", on); });
        Route(1, 0); Route(2, 0); Route(3, 0);
        Route(1, 1); Route(2, 1);
        Route(0, 2); Route(1, 2); Route(2, 2); Route(3, 2);
        Route(0, 3); Route(1, 3); Route(2, 3); Route(3, 3);
    }

    private void SeedHotkeys()
    {
        void H(string action, string name, string combo)
            => Exec("INSERT OR IGNORE INTO hotkeys(action, name, combo, enabled) VALUES(@a,@n,@c,1);",
                c => { c.Parameters.AddWithValue("@a", action); c.Parameters.AddWithValue("@n", name); c.Parameters.AddWithValue("@c", combo); });
        H("clip", "Clip opslaan", "Ctrl+Shift+S");
        H("record_toggle", "Opname start/stop", "F9");
        H("mute_mic", "Microfoon mute", "F10");
    }

    // ------------------------------------------------------------------ games
    public List<GameInfo> GetGames() => Query(
        "SELECT id, name, category, enabled, priority, auto_record_enabled, auto_clips_enabled FROM games ORDER BY priority DESC, name;",
        r => new GameInfo
        {
            Id = r.GetInt32(0),
            Name = r.GetString(1),
            Category = r.GetString(2),
            Enabled = r.GetInt32(3) != 0,
            Priority = r.GetInt32(4),
            AutoRecordEnabled = r.GetInt32(5) != 0,
            AutoClipsEnabled = r.GetInt32(6) != 0
        });

    public List<GameExecutable> GetExecutables() => Query(
        "SELECT id, game_id, exe_name FROM game_executables;",
        r => new GameExecutable { Id = r.GetInt32(0), GameId = r.GetInt32(1), ExeName = r.GetString(2) });

    public List<GameExecutable> GetExecutables(int gameId) => Query(
        "SELECT id, game_id, exe_name FROM game_executables WHERE game_id=@g;",
        r => new GameExecutable { Id = r.GetInt32(0), GameId = r.GetInt32(1), ExeName = r.GetString(2) },
        c => c.Parameters.AddWithValue("@g", gameId));

    public long AddGame(string name, string category)
    {
        long id = Insert("INSERT INTO games(name, category, enabled, priority) VALUES(@n,@c,1,5);",
            c => { c.Parameters.AddWithValue("@n", name); c.Parameters.AddWithValue("@c", category); });
        foreach (var ev in DefaultEvents("Other"))
            AddEvent((int)id, ev.Key, ev.Name, ev.Pre, ev.Post, ev.Cd, ev.Min);
        foreach (var r in FullRules(name))
            AddRule(new EventRule
            {
                GameId = (int)id,
                EventKey = r.Key,
                Source = r.Source,
                Path = ExpandPath(r.Path ?? ""),
                Pattern = r.Pattern ?? "",
                Enabled = true,
                Options = r.Options ?? ""
            });
        return id;
    }

    public void UpdateGame(GameInfo g)
    {
        Exec("UPDATE games SET name=@n, category=@c, enabled=@e, priority=@p, auto_record_enabled=@ar, auto_clips_enabled=@ac WHERE id=@id;",
            c =>
            {
                c.Parameters.AddWithValue("@n", g.Name);
                c.Parameters.AddWithValue("@c", g.Category);
                c.Parameters.AddWithValue("@e", g.Enabled ? 1 : 0);
                c.Parameters.AddWithValue("@p", g.Priority);
                c.Parameters.AddWithValue("@ar", g.AutoRecordEnabled ? 1 : 0);
                c.Parameters.AddWithValue("@ac", g.AutoClipsEnabled ? 1 : 0);
                c.Parameters.AddWithValue("@id", g.Id);
            });
    }

    public void DeleteGame(int id)
    {
        Exec("DELETE FROM games WHERE id=@id AND name NOT IN ('Fortnite','Rocket League','GTA V','FiveM','Euro Truck Simulator 2','TruckersMP','Other');",
            c => c.Parameters.AddWithValue("@id", id));
    }

    public void AddExecutable(int gameId, string exe)
    {
        Exec("INSERT OR IGNORE INTO game_executables(game_id, exe_name) VALUES(@g,@e);",
            c => { c.Parameters.AddWithValue("@g", gameId); c.Parameters.AddWithValue("@e", exe); });
    }

    public void RemoveExecutable(int id) => Exec("DELETE FROM game_executables WHERE id=@id;",
        c => c.Parameters.AddWithValue("@id", id));

    // ----------------------------------------------------------------- events
    public List<EventConfig> GetEvents(int gameId) => Query(
        @"SELECT e.id, e.game_id, g.name, e.event_key, e.name, e.enabled, e.pre_seconds, e.post_seconds,
                 e.cooldown_seconds, e.min_interval_seconds, e.storage_path
          FROM events e JOIN games g ON g.id=e.game_id WHERE e.game_id=@g ORDER BY e.id;",
        r => new EventConfig
        {
            Id = r.GetInt32(0),
            GameId = r.GetInt32(1),
            GameName = r.GetString(2),
            EventKey = r.GetString(3),
            Name = r.GetString(4),
            Enabled = r.GetInt32(5) != 0,
            PreSeconds = r.GetDouble(6),
            PostSeconds = r.GetDouble(7),
            CooldownSeconds = r.GetDouble(8),
            MinIntervalSeconds = r.GetDouble(9),
            StoragePath = r.GetString(10)
        },
        c => c.Parameters.AddWithValue("@g", gameId));

    public long AddEvent(int gameId, string key, string name, double pre, double post, double cd, double min)
        => Insert(@"INSERT INTO events(game_id, event_key, name, enabled, pre_seconds, post_seconds, cooldown_seconds, min_interval_seconds, storage_path)
                    VALUES(@g,@k,@n,1,@p,@s,@c,@m,'')
                    ON CONFLICT(game_id, event_key) DO NOTHING;",
            c =>
            {
                c.Parameters.AddWithValue("@g", gameId);
                c.Parameters.AddWithValue("@k", key);
                c.Parameters.AddWithValue("@n", name);
                c.Parameters.AddWithValue("@p", pre);
                c.Parameters.AddWithValue("@s", post);
                c.Parameters.AddWithValue("@c", cd);
                c.Parameters.AddWithValue("@m", min);
            });

    public void SaveEvent(EventConfig e)
    {
        Exec(@"UPDATE events SET name=@n, enabled=@e, pre_seconds=@p, post_seconds=@s,
                 cooldown_seconds=@c, min_interval_seconds=@m, storage_path=@sp WHERE id=@id;",
            c =>
            {
                c.Parameters.AddWithValue("@n", e.Name);
                c.Parameters.AddWithValue("@e", e.Enabled ? 1 : 0);
                c.Parameters.AddWithValue("@p", e.PreSeconds);
                c.Parameters.AddWithValue("@s", e.PostSeconds);
                c.Parameters.AddWithValue("@c", e.CooldownSeconds);
                c.Parameters.AddWithValue("@m", e.MinIntervalSeconds);
                c.Parameters.AddWithValue("@sp", e.StoragePath ?? "");
                c.Parameters.AddWithValue("@id", e.Id);
            });
    }

    public void DeleteEvent(int id)
        => Exec("DELETE FROM events WHERE id=@id;", c => c.Parameters.AddWithValue("@id", id));

    public List<EventRule> GetRules(int gameId) => Query(
        "SELECT id, game_id, event_key, source, path, pattern, enabled, options FROM event_rules WHERE game_id=@g ORDER BY id;",
        r => new EventRule
        {
            Id = r.GetInt32(0),
            GameId = r.GetInt32(1),
            EventKey = r.GetString(2),
            Source = r.GetString(3),
            Path = r.GetString(4),
            Pattern = r.GetString(5),
            Enabled = r.GetInt32(6) != 0,
            Options = r.GetString(7)
        },
        c => c.Parameters.AddWithValue("@g", gameId));

    public long AddRule(EventRule rule) => Insert(
        @"INSERT INTO event_rules(game_id, event_key, source, path, pattern, enabled, options)
          VALUES(@g,@k,@s,@p,@r,@e,@o);",
        c =>
        {
            c.Parameters.AddWithValue("@g", rule.GameId);
            c.Parameters.AddWithValue("@k", rule.EventKey);
            c.Parameters.AddWithValue("@s", rule.Source);
            c.Parameters.AddWithValue("@p", rule.Path ?? "");
            c.Parameters.AddWithValue("@r", rule.Pattern ?? "");
            c.Parameters.AddWithValue("@e", rule.Enabled ? 1 : 0);
            c.Parameters.AddWithValue("@o", rule.Options ?? "");
        });

    public void SaveRule(EventRule rule)
    {
        Exec("UPDATE event_rules SET event_key=@k, source=@s, path=@p, pattern=@r, enabled=@e, options=@o WHERE id=@id;",
            c =>
            {
                c.Parameters.AddWithValue("@k", rule.EventKey);
                c.Parameters.AddWithValue("@s", rule.Source);
                c.Parameters.AddWithValue("@p", rule.Path ?? "");
                c.Parameters.AddWithValue("@r", rule.Pattern ?? "");
                c.Parameters.AddWithValue("@e", rule.Enabled ? 1 : 0);
                c.Parameters.AddWithValue("@o", rule.Options ?? "");
                c.Parameters.AddWithValue("@id", rule.Id);
            });
    }

    public void DeleteRule(int id) => Exec("DELETE FROM event_rules WHERE id=@id;",
        c => c.Parameters.AddWithValue("@id", id));

    // ------------------------------------------------------------------ clips
    public long InsertClip(ClipInfo c) => Insert(
        @"INSERT INTO clips(game_name, event_key, event_name, title, file_path, thumbnail_path, created_utc,
                            duration_seconds, file_size_bytes, favorite, source, width, height)
          VALUES(@g,@ek,@en,@t,@f,@th,@c,@d,@s,@fav,@src,@w,@h);",
        cmd =>
        {
            cmd.Parameters.AddWithValue("@g", c.GameName);
            cmd.Parameters.AddWithValue("@ek", c.EventKey ?? "");
            cmd.Parameters.AddWithValue("@en", c.EventName ?? "");
            cmd.Parameters.AddWithValue("@t", c.Title ?? "");
            cmd.Parameters.AddWithValue("@f", c.FilePath);
            cmd.Parameters.AddWithValue("@th", c.ThumbnailPath ?? "");
            cmd.Parameters.AddWithValue("@c", c.CreatedUtc.ToString("o"));
            cmd.Parameters.AddWithValue("@d", c.DurationSeconds);
            cmd.Parameters.AddWithValue("@s", c.FileSizeBytes);
            cmd.Parameters.AddWithValue("@fav", c.Favorite ? 1 : 0);
            cmd.Parameters.AddWithValue("@src", c.Source ?? "manual");
            cmd.Parameters.AddWithValue("@w", c.Width);
            cmd.Parameters.AddWithValue("@h", c.Height);
        });

    public List<ClipInfo> GetClips() => Query(
        @"SELECT id, game_name, event_key, event_name, title, file_path, thumbnail_path, created_utc,
                 duration_seconds, file_size_bytes, favorite, source, width, height
          FROM clips ORDER BY created_utc DESC;",
        r => new ClipInfo
        {
            Id = r.GetInt32(0),
            GameName = r.GetString(1),
            EventKey = r.GetString(2),
            EventName = r.GetString(3),
            Title = r.GetString(4),
            FilePath = r.GetString(5),
            ThumbnailPath = r.GetString(6),
            CreatedUtc = DateTime.Parse(r.GetString(7), null, System.Globalization.DateTimeStyles.RoundtripKind).ToUniversalTime(),
            DurationSeconds = r.GetDouble(8),
            FileSizeBytes = r.GetInt64(9),
            Favorite = r.GetInt32(10) != 0,
            Source = r.GetString(11),
            Width = r.GetInt32(12),
            Height = r.GetInt32(13)
        });

    public void DeleteClip(int id) => Exec("DELETE FROM clips WHERE id=@id;",
        c => c.Parameters.AddWithValue("@id", id));

    public void ToggleFavorite(int id, bool favorite) => Exec("UPDATE clips SET favorite=@f WHERE id=@id;",
        c => { c.Parameters.AddWithValue("@f", favorite ? 1 : 0); c.Parameters.AddWithValue("@id", id); });

    public void RenameClip(int id, string title)
        => Exec("UPDATE clips SET title=@t WHERE id=@id;",
            c => { c.Parameters.AddWithValue("@t", title ?? ""); c.Parameters.AddWithValue("@id", id); });

    // ------------------------------------------------------------------ audio
    public AudioState LoadAudioState()
    {
        var state = new AudioState();
        var rows = Query(
            @"SELECT kind, idx, chan_key, name, device_id, mode, process_name, volume, mute, solo, mono,
                     monitor_key, monitor_vol FROM audio_channels ORDER BY kind, idx;",
            r => new AudioChannelState
            {
                Kind = (ChannelKind)r.GetInt32(0),
                Index = r.GetInt32(1),
                Key = r.GetString(2),
                Name = r.GetString(3),
                DeviceId = r.GetString(4),
                Mode = (SourceMode)r.GetInt32(5),
                ProcessName = r.GetString(6),
                Volume = r.GetDouble(7),
                Mute = r.GetInt32(8) != 0,
                Solo = r.GetInt32(9) != 0,
                Mono = r.GetInt32(10) != 0,
                MonitorKey = r.GetString(11),
                MonitorVolume = r.GetDouble(12)
            });

        void LoadKind(ChannelKind kind, List<AudioChannelState> into, string[] fallbackNames)
        {
            var list = rows.Where(r => r.Kind == kind).OrderBy(r => r.Index).ToList();
            if (list.Count == 0)
                for (int i = 0; i < fallbackNames.Length; i++)
                    list.Add(new AudioChannelState { Kind = kind, Name = fallbackNames[i], Volume = 0.8 });
            for (int i = 0; i < list.Count; i++)
            {
                var ch = list[i];
                ch.Kind = kind;
                ch.Index = i;
                if (string.IsNullOrEmpty(ch.Key))
                    ch.Key = kind == ChannelKind.Output && i == 3 && !list.Any(x => x.Key == "recording")
                        ? "recording"
                        : (kind == ChannelKind.Input ? "in:" : "out:") + (ch.DeviceId.Length > 0 ? ch.DeviceId : "legacy" + i);
                into.Add(ch);
            }
        }

        LoadKind(ChannelKind.Input, state.Inputs, new[] { "Microfoon", "Game", "Discord / Voice Chat", "Muziek", "Custom / Input 5" });
        LoadKind(ChannelKind.Output, state.Outputs, new[] { "Headset", "Speakers", "Stream", "Recording", "Custom Output 5" });

        foreach (var r in Query("SELECT input_idx, output_idx, enabled FROM audio_routes;",
            x => (x.GetInt32(0), x.GetInt32(1), x.GetInt32(2) != 0)))
            if (r.Item1 is >= 0 and < AudioState.MaxChannels && r.Item2 is >= 0 and < AudioState.MaxChannels)
                state.Routes[r.Item1, r.Item2] = r.Item3;
        return state;
    }

    public void SaveAudioState(AudioState state, bool routes = true)
    {
        foreach (var ch in state.Inputs.Concat(state.Outputs))
        {
            // No persistent mic monitoring: monitoring is only allowed by the explicit
            // 8-second mic test in AudioMixerPage.
            if (ch.Kind == ChannelKind.Input)
            {
                ch.MonitorKey = "";
                ch.MonitorVolume = 0;
            }
            Exec(@"INSERT INTO audio_channels(kind, idx, chan_key, name, device_id, mode, process_name, volume, mute, solo, mono, monitor_key, monitor_vol)
                   VALUES(@k,@i,@ck,@n,@d,@m,@p,@v,@mu,@s,@mo,@mk,@mv)
                   ON CONFLICT(kind, idx) DO UPDATE SET chan_key=@ck, name=@n, device_id=@d, mode=@m, process_name=@p,
                     volume=@v, mute=@mu, solo=@s, mono=@mo, monitor_key=@mk, monitor_vol=@mv;",
                c =>
                {
                    c.Parameters.AddWithValue("@k", (int)ch.Kind);
                    c.Parameters.AddWithValue("@i", ch.Index);
                    c.Parameters.AddWithValue("@ck", ch.Key ?? "");
                    c.Parameters.AddWithValue("@n", ch.Name ?? "");
                    c.Parameters.AddWithValue("@d", ch.DeviceId ?? "");
                    c.Parameters.AddWithValue("@m", (int)ch.Mode);
                    c.Parameters.AddWithValue("@p", ch.ProcessName ?? "");
                    c.Parameters.AddWithValue("@v", ch.Volume);
                    c.Parameters.AddWithValue("@mu", ch.Mute ? 1 : 0);
                    c.Parameters.AddWithValue("@s", ch.Solo ? 1 : 0);
                    c.Parameters.AddWithValue("@mo", ch.Mono ? 1 : 0);
                    c.Parameters.AddWithValue("@mk", ch.MonitorKey ?? "");
                    c.Parameters.AddWithValue("@mv", ch.MonitorVolume);
                });
        }
        foreach (var kind in new[] { ChannelKind.Input, ChannelKind.Output })
        {
            int count = kind == ChannelKind.Input ? state.Inputs.Count : state.Outputs.Count;
            Exec("DELETE FROM audio_channels WHERE kind=@k AND idx>=@n;",
                c => { c.Parameters.AddWithValue("@k", (int)kind); c.Parameters.AddWithValue("@n", count); });
        }
        if (!routes) return;
        int nIn = state.Inputs.Count, nOut = state.Outputs.Count;
        Exec("DELETE FROM audio_routes WHERE input_idx>=@i OR output_idx>=@o;",
            c => { c.Parameters.AddWithValue("@i", nIn); c.Parameters.AddWithValue("@o", nOut); });
        for (int i = 0; i < nIn; i++)
        for (int o = 0; o < nOut; o++)
        {
            Exec(@"INSERT INTO audio_routes(input_idx, output_idx, enabled) VALUES(@i,@o,@e)
                   ON CONFLICT(input_idx, output_idx) DO UPDATE SET enabled=@e;",
                c => { c.Parameters.AddWithValue("@i", i); c.Parameters.AddWithValue("@o", o); c.Parameters.AddWithValue("@e", state.Routes[i, o] ? 1 : 0); });
        }
    }

    public void SetRoute(int input, int output, bool enabled)
    {
        Exec(@"INSERT INTO audio_routes(input_idx, output_idx, enabled) VALUES(@i,@o,@e)
               ON CONFLICT(input_idx, output_idx) DO UPDATE SET enabled=@e;",
            c => { c.Parameters.AddWithValue("@i", input); c.Parameters.AddWithValue("@o", output); c.Parameters.AddWithValue("@e", enabled ? 1 : 0); });
    }

    // ---------------------------------------------------------------- hotkeys
    public List<HotkeyConfig> GetHotkeys() => Query(
        "SELECT id, action, name, combo, enabled FROM hotkeys ORDER BY id;",
        r => new HotkeyConfig
        {
            Id = r.GetInt32(0),
            Action = r.GetString(1),
            Name = r.GetString(2),
            Combo = r.GetString(3),
            Enabled = r.GetInt32(4) != 0
        });

    public void SaveHotkey(HotkeyConfig h)
    {
        if (h.Id > 0)
            Exec("UPDATE hotkeys SET action=@a, name=@n, combo=@c, enabled=@e WHERE id=@id;",
                c => { c.Parameters.AddWithValue("@a", h.Action); c.Parameters.AddWithValue("@n", h.Name); c.Parameters.AddWithValue("@c", h.Combo); c.Parameters.AddWithValue("@e", h.Enabled ? 1 : 0); c.Parameters.AddWithValue("@id", h.Id); });
        else
            Insert("INSERT INTO hotkeys(action, name, combo, enabled) VALUES(@a,@n,@c,@e) ON CONFLICT(action) DO UPDATE SET combo=@c, enabled=@e;",
                c => { c.Parameters.AddWithValue("@a", h.Action); c.Parameters.AddWithValue("@n", h.Name); c.Parameters.AddWithValue("@c", h.Combo); c.Parameters.AddWithValue("@e", h.Enabled ? 1 : 0); });
    }

    public void DeleteHotkey(int id) => Exec("DELETE FROM hotkeys WHERE id=@id;",
        c => c.Parameters.AddWithValue("@id", id));

    // --------------------------------------------------------------- settings
    public string GetSetting(string key, string def = "")
    {
        var v = Scalar<string>("SELECT value FROM settings WHERE key=@k;", c => c.Parameters.AddWithValue("@k", key));
        return string.IsNullOrEmpty(v) ? def : v;
    }

    public int GetSettingInt(string key, int def)
        => int.TryParse(GetSetting(key), out var v) ? v : def;

    public bool GetSettingBool(string key, bool def)
    {
        var s = GetSetting(key);
        if (string.IsNullOrEmpty(s)) return def;
        return s is "1" or "true" or "True" or "yes";
    }

    public void SetSetting(string key, string value)
    {
        Exec("INSERT INTO settings(key, value) VALUES(@k,@v) ON CONFLICT(key) DO UPDATE SET value=@v;",
            c => { c.Parameters.AddWithValue("@k", key); c.Parameters.AddWithValue("@v", value ?? ""); });
    }

    public Dictionary<string, string> GetAllSettings()
        => Query("SELECT key, value FROM settings;", r => (r.GetString(0), r.GetString(1)))
            .ToDictionary(x => x.Item1, x => x.Item2);

    public AppSettings LoadSettings()
    {
        var all = GetAllSettings();
        string G(string k, string d) => all.TryGetValue(k, out var v) && v.Length > 0 ? v : d;

        string capture = G("capture_mode", "window");
        string storedCapture = capture;
        if (capture == "auto") capture = "window";
        if (!all.ContainsKey("capture_window_migrated"))
        {
            if (capture == "desktop") capture = "window";
            SetSetting("capture_window_migrated", "1");
        }
        if (capture != storedCapture) SetSetting("capture_mode", capture);

        return new AppSettings
        {
            ServerUrl = G("server_url", "http://192.168.1.42:8090"),
            ServerToken = G("server_token", ""),
            ClipsRoot = G("clips_root", AppPaths.DefaultClipsRoot()),
            AutoCheckUpdates = G("auto_check_updates", "1") == "1",
            AutoInstallUpdates = G("auto_install_updates", "1") == "1",
            FpsOverlayEnabled = G("fps_overlay_enabled", "1") == "1",
            FpsOverlayStyle = G("fps_overlay_style", "REPLAYX"),
            FpsOverlayPosition = G("fps_overlay_position", "Rechtsboven"),
            FpsOverlayShowCpu = G("fps_overlay_show_cpu", "1") == "1",
            FpsOverlayShowGpu = G("fps_overlay_show_gpu", "1") == "1",
            FpsOverlayShowRam = G("fps_overlay_show_ram", "1") == "1",
            FpsOverlayBackground = G("fps_overlay_background", "Dark"),
            AutoClipsEnabled = G("auto_clips_enabled", "1") == "1",
            AutoRecordOnStart = G("auto_record", "1") == "1",
            SyncToServer = G("sync_server", "0") == "1",
            BufferMinutes = int.TryParse(G("buffer_minutes", "3"), out var bm) ? bm : 3,
            ManualClipSeconds = Math.Clamp(int.TryParse(G("manual_clip_seconds", "30"), out var cs) ? cs : 30, 1, 900),
            Fps = int.TryParse(G("fps", "60"), out var f) ? f : 60,
            VideoBitrateKbps = int.TryParse(G("video_bitrate", "12000"), out var vb) ? vb : 12000,
            CaptureMode = capture,
            CaptureMouse = G("capture_mouse", "0") == "1",
            Encoder = G("encoder", "auto"),
            Resolution = G("resolution", "1920x1080"),
            CurrentVersion = G("version", "1.0.0"),
            ClipRetentionAmount = int.TryParse(G("clip_retention_amount", "0"), out var ra) ? ra : 0,
            ClipRetentionUnit = G("clip_retention_unit", "dagen"),
            ShareEnabled = G("share_enabled", "0") == "1",
            ShareDeviceId = G("share_device_id", ""),
            ShareConfigured = G("share_configured", "0") == "1"
        };
    }

    public void SaveSettings(AppSettings s)
    {
        SetSetting("server_url", s.ServerUrl);
        SetSetting("server_token", s.ServerToken);
        SetSetting("clips_root", s.ClipsRoot);
        SetSetting("auto_check_updates", s.AutoCheckUpdates ? "1" : "0");
        SetSetting("auto_install_updates", s.AutoInstallUpdates ? "1" : "0");
        SetSetting("fps_overlay_enabled", s.FpsOverlayEnabled ? "1" : "0");
        SetSetting("fps_overlay_style", s.FpsOverlayStyle);
        SetSetting("fps_overlay_position", s.FpsOverlayPosition);
        SetSetting("fps_overlay_show_cpu", s.FpsOverlayShowCpu ? "1" : "0");
        SetSetting("fps_overlay_show_gpu", s.FpsOverlayShowGpu ? "1" : "0");
        SetSetting("fps_overlay_show_ram", s.FpsOverlayShowRam ? "1" : "0");
        SetSetting("fps_overlay_background", s.FpsOverlayBackground);
        SetSetting("auto_clips_enabled", s.AutoClipsEnabled ? "1" : "0");
        SetSetting("auto_record", s.AutoRecordOnStart ? "1" : "0");
        SetSetting("sync_server", s.SyncToServer ? "1" : "0");
        SetSetting("buffer_minutes", s.BufferMinutes.ToString());
        SetSetting("manual_clip_seconds", Math.Clamp(s.ManualClipSeconds, 1, 900).ToString());
        SetSetting("fps", s.Fps.ToString());
        SetSetting("video_bitrate", s.VideoBitrateKbps.ToString());
        SetSetting("capture_mode", s.CaptureMode);
        SetSetting("capture_mouse", s.CaptureMouse ? "1" : "0");
        SetSetting("encoder", s.Encoder);
        SetSetting("resolution", s.Resolution);
        SetSetting("version", s.CurrentVersion);
        SetSetting("clip_retention_amount", s.ClipRetentionAmount.ToString());
        SetSetting("clip_retention_unit", s.ClipRetentionUnit ?? "dagen");
        SetSetting("share_enabled", s.ShareEnabled ? "1" : "0");
        SetSetting("share_device_id", s.ShareDeviceId ?? "");
        SetSetting("share_configured", s.ShareConfigured ? "1" : "0");
    }
}
