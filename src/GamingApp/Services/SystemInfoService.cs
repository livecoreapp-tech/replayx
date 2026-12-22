#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;

namespace GamingApp.Services;

/// <summary>
/// Leest echte hardwarewaarden uit Windows:
///   CPU  - GetSystemTimes (kernel32)
///   GPU  - PDH "GPU Engine(*)\Utilization Percentage"
///   RAM  - GlobalMemoryStatusEx (kernel32)
/// Een waarde die niet uitgelezen kan worden blijft null; er wordt nooit een
/// geschat of verzonnen getal teruggegeven.
/// </summary>
public sealed class SystemInfoService : IDisposable
{
    private const uint PDH_FMT_DOUBLE = 0x00000200;
    private const uint ERROR_SUCCESS = 0;
    private const uint PDH_MORE_DATA = 0x800007D2;   // pdhmsg.h: PDH_MORE_DATA

    private readonly object _gate = new();
    private Timer? _timer;
    private IntPtr _pdhQuery;
    private IntPtr _gpuCounter;
    private bool _gpuTried;
    private ulong _prevIdle, _prevKernel, _prevUser;
    private bool _havePrev;

    public double? CpuPercent { get; private set; }
    public double? GpuPercent { get; private set; }
    public double? RamPercent { get; private set; }
    public double RamUsedGb { get; private set; }
    public double RamTotalGb { get; private set; }
    public string Status { get; private set; } = "Metingen gestart";
    public bool IsRunning { get { lock (_gate) return _timer != null; } }

    /// <summary>Wordt vanaf een achtergrondthread aangeroepen; afhandelen op de UI-thread.</summary>
    public event Action? Changed;

    public void Start(int intervalMs = 1000)
    {
        lock (_gate)
        {
            if (_timer != null) return;
            SampleLocked();          // eerste meting = baseline voor de CPU-delta
            _timer = new Timer(_ => Sample(), null, intervalMs, intervalMs);
        }
    }

    public void Stop()
    {
        Timer? t;
        lock (_gate)
        {
            t = _timer;
            _timer = null;
        }
        t?.Dispose();
    }

    private void Sample()
    {
        try
        {
            lock (_gate) SampleLocked();
            Changed?.Invoke();
        }
        catch (Exception ex)
        {
            App.Log("SYSINFO", ex.ToString());
        }
    }

    private void SampleLocked()
    {
        SampleCpuLocked();
        SampleRamLocked();
        SampleGpuLocked();
        Status = CpuPercent == null && GpuPercent == null && RamPercent == null
            ? "Geen hardwaremetingen beschikbaar"
            : "Metingen actief";
    }

    // ---------------------------------------------------------------- CPU

    private void SampleCpuLocked()
    {
        try
        {
            if (!GetSystemTimes(out var idle, out var kernel, out var user)) return;
            ulong i = FileTimeToUlong(idle), k = FileTimeToUlong(kernel), u = FileTimeToUlong(user);

            if (_havePrev)
            {
                ulong dIdle = i - _prevIdle;
                ulong dTotal = (k - _prevKernel) + (u - _prevUser);
                if (dTotal > 0)
                {
                    double busy = 1.0 - ((double)dIdle / dTotal);
                    CpuPercent = Math.Clamp(busy * 100.0, 0.0, 100.0);
                }
            }

            _prevIdle = i; _prevKernel = k; _prevUser = u;
            _havePrev = true;
        }
        catch { /* CPU niet uitleesbaar -> blijft ongewijzigd/null */ }
    }

    // ---------------------------------------------------------------- RAM

    private void SampleRamLocked()
    {
        try
        {
            var stat = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (!GlobalMemoryStatusEx(ref stat)) return;
            // MEMORYSTATUSEX.dwMemoryLoad is een DWORD; de struct moet64 bytes zijn.
            RamPercent = Math.Clamp((double)stat.MemoryLoad, 0.0, 100.0);
            RamTotalGb = stat.TotalPhys / (1024.0 * 1024.0 * 1024.0);
            double availGb = stat.AvailPhys / (1024.0 * 1024.0 * 1024.0);
            RamUsedGb = Math.Max(0, RamTotalGb - availGb);
        }
        catch { }
    }

    // ---------------------------------------------------------------- GPU

    private void EnsureGpuLocked()
    {
        if (_gpuTried) return;
        _gpuTried = true;
        try
        {
            if (PdhOpenQueryW(IntPtr.Zero, IntPtr.Zero, out _pdhQuery) != ERROR_SUCCESS)
            {
                _pdhQuery = IntPtr.Zero;
                return;
            }
            // Wildcard-teller: alle GPU-engines van alle adapters in één keer.
            if (PdhAddEnglishCounterW(_pdhQuery, @"\GPU Engine(*)\Utilization Percentage",
                                      IntPtr.Zero, out _gpuCounter) != ERROR_SUCCESS)
            {
                _gpuCounter = IntPtr.Zero;
                PdhCloseQuery(_pdhQuery);
                _pdhQuery = IntPtr.Zero;
                return;
            }
            // Warm-up: de allereerste vulling na het toevoegen van de teller faalt
            // structureel (0xC0000BBA); één verwaarloosde ronde voorkomt dat.
            ReadGpuArray();
        }
        catch
        {
            _gpuCounter = IntPtr.Zero;
            if (_pdhQuery != IntPtr.Zero)
            {
                try { PdhCloseQuery(_pdhQuery); } catch { }
                _pdhQuery = IntPtr.Zero;
            }
        }
    }

    private void SampleGpuLocked()
    {
        try
        {
            EnsureGpuLocked();
            if (_pdhQuery == IntPtr.Zero || _gpuCounter == IntPtr.Zero) { GpuPercent = null; return; }

            var value = ReadGpuArray() ?? ReadGpuArray();   // één herhaling bij dezelfde fout
            GpuPercent = value;
        }
        catch { GpuPercent = null; }
    }

    /// <summary>
    /// Leest de teller-array in onbeheerd geheugen. Het managed-equivalent liep vast:
    /// PDH schrijft de item-structen plus alle naamstrings in één blok, dus de buffer
    /// moet exact zo groot zijn als PDH opgeeft (plus marge).
    /// </summary>
    private double? ReadGpuArray()
    {
        if (PdhCollectQueryData(_pdhQuery) != ERROR_SUCCESS) return null;

        uint bytes = 0, count = 0;
        uint rc = PdhGetFormattedCounterArrayW(_gpuCounter, PDH_FMT_DOUBLE, ref bytes, ref count, IntPtr.Zero);
        if ((rc != ERROR_SUCCESS && rc != PDH_MORE_DATA) || bytes == 0 || count == 0) return null;

        int capacity = (int)bytes + 65536;
        IntPtr buffer = Marshal.AllocHGlobal(capacity);
        try
        {
            uint size = (uint)capacity, items = count;
            rc = PdhGetFormattedCounterArrayW(_gpuCounter, PDH_FMT_DOUBLE, ref size, ref items, buffer);
            if (rc != ERROR_SUCCESS || items == 0) return null;

            // Opbouw per item: LPTSTR Name (8) + { CStatus (4) + padding (4) + double (8) }.
            const int itemSize = 8 + 16;
            double total = 0, total3d = 0;
            bool any = false, any3d = false;

            for (int i = 0; i < items; i++)
            {
                IntPtr item = IntPtr.Add(buffer, i * itemSize);
                if ((uint)Marshal.ReadInt32(item, 8) != 0) continue;   // CStatus != PDH_CSTATUS_VALID_DATA

                double v = Marshal.PtrToStructure<double>(IntPtr.Add(item, 16));
                if (double.IsNaN(v) || v < 0) continue;

                total += v; any = true;
                try
                {
                    string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item)) ?? "";
                    if (name.IndexOf("engtype_3D", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        total3d += v; any3d = true;
                    }
                }
                catch { /* naam niet leesbaar -> alleen totaal gebruiken */ }
            }

            if (!any) return null;
            // Meerdere 3D-contexts tellen op voorbij 100%; dat is de fysieke limiet niet.
            return Math.Clamp(any3d ? total3d : total, 0.0, 100.0);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public void Dispose()
    {
        Stop();
        lock (_gate)
        {
            // Tellers horen bij de query; alleen de query sluiten. PdhCloseQuery op een
            // teller-handle zou de verkeerde handle afsluiten.
            _gpuCounter = IntPtr.Zero;
            if (_pdhQuery != IntPtr.Zero)
            {
                try { PdhCloseQuery(_pdhQuery); } catch { }
                _pdhQuery = IntPtr.Zero;
            }
        }
    }

    // ---------------------------------------------------------------- interop

    private static ulong FileTimeToUlong(FileTime ft)
        => ((ulong)ft.HighDateTime << 32) | ft.LowDateTime;

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint LowDateTime;
        public uint HighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FileTime idle, out FileTime kernel, out FileTime user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQueryW(IntPtr szDataSource, IntPtr dwUserData, out IntPtr phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr hQuery, string szFullCounterPath,
                                                     IntPtr dwUserData, out IntPtr phCounter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr hQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArrayW(IntPtr hCounter, uint dwFormat,
                                                            ref uint lpdwBufferSize, ref uint lpdwItemCount,
                                                            IntPtr itemArray);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr hQuery);
}
