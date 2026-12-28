using System.Runtime.InteropServices;
using LibreHardwareMonitor.Hardware;

namespace CleanMonitor;

/// <summary>One hardware snapshot, polled from LibreHardwareMonitor + Win32.</summary>
public sealed class Snapshot
{
    public string CpuName = "CPU";
    public double CpuLoad, CpuTemp, CpuPower, CpuClock;
    public string GpuName = "GPU";
    public double GpuLoad, GpuTemp, GpuMemUsed, GpuMemTotal;
    public double RamUsed, RamTotal, RamTemp;
}

public sealed class Hardware : IDisposable
{
    private readonly Computer _comp = new();
    private bool _noNvidia;   // set once nvidia-smi is confirmed absent (non-NVIDIA machine) — stops per-poll log spam

    public Hardware()
    {
        _comp.IsCpuEnabled = true;
        _comp.IsGpuEnabled = true;
        _comp.IsMemoryEnabled = true;
        _comp.IsStorageEnabled = true;
        try { _comp.Open(); }
        catch (Exception ex) { Log("open: " + ex); }
        try
        {
            // Diagnostic: enumerate every hardware + its sensors so vendor coverage
            // (Intel/AMD CPU, Intel/AMD/NVIDIA GPU) can be verified from the log on any machine.
            var sb = new System.Text.StringBuilder();
            foreach (var hw in _comp.Hardware)
            {
                sb.Append(hw.HardwareType).Append(' ').Append(hw.Name).Append(':');
                foreach (var sn in hw.Sensors) sb.Append(' ').Append(sn.SensorType).Append(':').Append(sn.Name);
                sb.Append("; ");
            }
            Log("hw: " + sb);
        }
        catch (Exception ex) { Log("enum: " + ex); }
    }

    private const int LogCapBytes = 1 << 20;   // 1 MB — keep the log bounded across restarts
    internal static readonly object LogSync = new();   // shared with App.Log: both writers append to the same file
    internal static void Log(string m)
    {
        try
        {
            var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "cleanmonitor_wpf_err.log");
            lock (LogSync)
            {
                try
                {
                    var fi = new System.IO.FileInfo(path);
                    if (fi.Exists && fi.Length > LogCapBytes)
                    {
                        var all = System.IO.File.ReadAllText(path);
                        var cut = all.Substring(all.Length - (LogCapBytes >> 1));
                        var nl = cut.IndexOf('\n');
                        if (nl >= 0) cut = cut.Substring(nl + 1);   // don't keep a half-written line
                        System.IO.File.WriteAllText(path, cut);
                    }
                }
                catch { }
                System.IO.File.AppendAllText(path, DateTime.Now.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + " " + m + "\n");
            }
        }
        catch { }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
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

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus lpBuffer);

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);

    private long _pIdle, _pKernel, _pUser;
    private bool _havePrev;

    private double CpuLoadFromTimes()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user)) return _lastLoad;
        if (_havePrev)
        {
            long dIdle = idle - _pIdle, dKernel = kernel - _pKernel, dUser = user - _pUser;
            long total = dKernel + dUser; // kernel includes idle
            if (total > 0) _lastLoad = Math.Clamp((1.0 - (double)dIdle / total) * 100.0, 0, 100);
        }
        _pIdle = idle; _pKernel = kernel; _pUser = user; _havePrev = true;
        return _lastLoad;
    }

    private double _lastLoad;

    private int _smiFails;
    private bool _smiQuiet;
    private void PollGpuNvidia(Snapshot s)
    {
        if (_noNvidia || _smiQuiet) return;   // absent, or too many consecutive failures — stay quiet
        try
        {
            const string args = "--query-gpu=name,utilization.gpu,temperature.gpu,memory.used,memory.total --format=csv,noheader,nounits";
            System.Diagnostics.Process p = null;
            try
            {
                p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("nvidia-smi", args)
                { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
            }
            catch (System.ComponentModel.Win32Exception)
            {
                // not on PATH — fall back to the explicit System32 location the driver installs to
                var sys32 = System.IO.Path.Combine(System.Environment.GetFolderPath(System.Environment.SpecialFolder.System), "nvidia-smi.exe");
                p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(sys32, args)
                { RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true });
            }
            if (p is null) return;
            using (p)
            {
                var readTask = p.StandardOutput.ReadToEndAsync();
                if (!readTask.Wait(3000)) { try { p.Kill(); } catch { } try { readTask.Wait(500); } catch { } if (++_smiFails >= 5) _smiQuiet = true; return; }  // never hang the poll loop; a timeout counts toward the quiet latch
                var outText = readTask.Result;
                if (outText.Trim().Length == 0) { if (++_smiFails >= 5) _smiQuiet = true; Log("smi: empty output"); return; }
                var inv = System.Globalization.CultureInfo.InvariantCulture;  // invariant numerics; a field may be the literal "[N/A]"
                // Multi-GPU: parse every line and keep the card with the most memory (the discrete one).
                // The name may contain commas, so split off the last 4 numeric fields instead of the first 4.
                string bestName = null; double bestLoad = 0, bestTemp = 0, bestMu = 0, bestMt = 0;
                foreach (var raw in outText.Split('\n'))
                {
                    var line = raw.Trim();
                    if (line.Length == 0) continue;
                    var f = line.Split(',');
                    if (f.Length < 5) { if (++_smiFails >= 5) _smiQuiet = true; Log("smi: fields " + f.Length); return; }
                    var name = string.Join(",", f, 0, f.Length - 4).Trim();
                    if (!double.TryParse(f[^4].Trim(), System.Globalization.NumberStyles.Any, inv, out var gl)) continue;
                    double.TryParse(f[^3].Trim(), System.Globalization.NumberStyles.Any, inv, out var gt);
                    double.TryParse(f[^2].Trim(), System.Globalization.NumberStyles.Any, inv, out var mu);
                    double.TryParse(f[^1].Trim(), System.Globalization.NumberStyles.Any, inv, out var mt);
                    if (bestName is null || mt > bestMt) { bestName = name; bestLoad = gl; bestTemp = gt; bestMu = mu; bestMt = mt; }
                }
                if (bestName is null) { if (++_smiFails >= 5) _smiQuiet = true; Log("smi: no parseable line"); return; }
                _smiFails = 0;
                s.GpuName = bestName;
                s.GpuLoad = bestLoad;
                s.GpuTemp = bestTemp;
                s.GpuMemUsed = bestMu;
                s.GpuMemTotal = bestMt;
            }
        }
        catch (System.ComponentModel.Win32Exception) { _noNvidia = true; }   // not installed — stay quiet from here on
        catch (Exception ex) { if (++_smiFails >= 5) _smiQuiet = true; Log("smi: " + ex.Message); }
    }

    public Snapshot Poll()
    {
        var s = new Snapshot();
        if (_disposed) return s;
        try
        {
            var ms = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
            if (GlobalMemoryStatusEx(ref ms))
            {
                s.RamTotal = ms.TotalPhys / 1024.0 / 1024.0;      // MB
                s.RamUsed = (ms.TotalPhys - ms.AvailPhys) / 1024.0 / 1024.0;
            }
        }
        catch { }
        s.CpuLoad = CpuLoadFromTimes();
        try
        {
            // GPU accumulator: buffer each GPU, keep the best (discrete > integrated, larger memory).
            string bestGpuName = null; double bestGpuTemp = 0, bestGpuLoad = 0, bestGpuMemUsed = 0, bestGpuMemTotal = 0; bool bestGpuIsIgpu = false;
            foreach (var hw in _comp.Hardware)
            {
              try
              {
                hw.Update();
                var htype = hw.HardwareType.ToString();
                if (htype == "Cpu")
                {
                    s.CpuName = hw.Name;
                    var temps = new Dictionary<string, double>();
                    var clockByName = new Dictionary<string, double>();
                    var clockAll = new List<double>();
                    double powerFallback = 0;
                    foreach (var sn in hw.Sensors)
                    {
                        var v = sn.Value;
                        if (v is null || v <= 0) continue;
                        var st = sn.SensorType.ToString();
                        var n = sn.Name;
                        if (st == "Temperature") temps[n] = v.Value;
                        else if (st == "Load" && n == "CPU Total" && s.CpuLoad <= 0) s.CpuLoad = v.Value;
                        else if (st == "Power")
                        {
                            if (n == "Package") s.CpuPower = v.Value;
                            else if (powerFallback <= 0) powerFallback = v.Value;   // Intel names it "CPU Package" etc.
                        }
                        else if (st == "Clock") { clockByName[n] = v.Value; if (!n.Contains("Bus") && !n.Contains("Effective")) clockAll.Add(v.Value); }
                    }
                    // Temperature: vendor-standard names first, else the hottest sensor (most representative).
                    foreach (var pref in new[] { "Core (Tctl/Tdie)", "CCDs Average (Tdie)", "CCDs Max (Tdie)", "CPU Package", "Core Max" })
                        if (temps.TryGetValue(pref, out var t)) { s.CpuTemp = t; break; }
                    if (s.CpuTemp <= 0)
                        foreach (var kv in temps) if (kv.Value > s.CpuTemp) s.CpuTemp = kv.Value;
                    if (s.CpuPower <= 0) s.CpuPower = powerFallback;
                    // Clock: aggregate sensors first, else the average of every per-core clock.
                    // "Core Max" is a Temperature sensor name on Intel, never a Clock — excluded.
                    foreach (var pref in new[] { "Cores (Average)" })
                        if (clockByName.TryGetValue(pref, out var c)) { s.CpuClock = c; break; }
                    if (s.CpuClock <= 0 && clockAll.Count > 0)
                        s.CpuClock = clockAll.Average();
                }
                else if (htype.StartsWith("Gpu"))
                {
                    var name = hw.Name;
                    double t = 0, hottest = 0, l = 0, mu = 0, mt = 0;
                    var loads = new List<double>();
                    bool hasCoreLoad = false;
                    foreach (var sn in hw.Sensors)
                    {
                        var v = sn.Value;
                        if (v is null || v <= 0) continue;
                        var st = sn.SensorType.ToString();
                        var n = sn.Name;
                        if (st == "Temperature")
                        {
                            if (n == "GPU Core" && t <= 0) t = v.Value;
                            if (v.Value > hottest) hottest = v.Value;   // fallback for vendors without a "GPU Core" temp
                        }
                        else if (st == "Load")
                        {
                            loads.Add(v.Value);
                            if (n == "GPU Core" && !hasCoreLoad) { l = v.Value; hasCoreLoad = true; }
                        }
                        // Memory naming varies by vendor: NVIDIA/AMD "GPU Memory Used/Total",
                        // Intel "D3D Dedicated Memory Used", etc. — all SmallData. Requiring the
                        // type excludes the Load sensor literally named "GPU Memory" (0-100 util).
                        else if (st == "SmallData" && n.Contains("Memory") && (n.Contains("Used") || n.EndsWith("Memory")) && mu <= 0) mu = v.Value;
                        else if (st == "SmallData" && n.Contains("Memory") && n.Contains("Total") && mt <= 0) mt = v.Value;
                    }
                    // Intel integrated GPUs expose no "GPU Core" Load sensor (only per-engine
                    // node loads) — fall back to the average of the engine loads.
                    if (!hasCoreLoad && loads.Count > 0) l = loads.Average();
                    if (t <= 0) t = hottest;
                    bool isIgpu = name.Contains("Integrated") || name.Contains("iGPU") || name.Contains("Radeon Graphics") || name.Contains("Radeon(TM) Graphics")
                               || name.Contains("Iris") || name.Contains("UHD") || name.Contains("HD Graphics");
                    bool better = bestGpuName is null
                               || (isIgpu != bestGpuIsIgpu && !isIgpu)                   // discrete beats integrated
                               || (isIgpu == bestGpuIsIgpu && mt > bestGpuMemTotal);     // else larger memory wins
                    if (better) { bestGpuName = name; bestGpuTemp = t; bestGpuLoad = l; bestGpuMemUsed = mu; bestGpuMemTotal = mt; bestGpuIsIgpu = isIgpu; }
                }
                else if (htype == "Memory")
                {
                    foreach (var sn in hw.Sensors)
                        if (sn.SensorType == SensorType.Temperature && sn.Value > 0)
                            s.RamTemp = Math.Max(s.RamTemp, sn.Value.Value);
                }
              }
              catch (Exception ex) { Log("hw " + hw.Name + ": " + ex.Message); }   // one bad device must not abort the rest
            }
            if (bestGpuName is not null) { s.GpuName = bestGpuName; s.GpuTemp = bestGpuTemp; s.GpuLoad = bestGpuLoad; s.GpuMemUsed = bestGpuMemUsed; s.GpuMemTotal = bestGpuMemTotal; }
        }
        catch { }
        PollGpuNvidia(s);
        return s;
    }

    private volatile bool _disposed;
    public void Dispose()
    {
        _disposed = true;
        try { _comp.Close(); } catch { }
    }
}