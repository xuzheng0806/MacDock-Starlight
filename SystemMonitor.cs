using System.IO;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Win32;

namespace MacDock;

internal sealed record DiskStat(string Name, double FreeGb, double TotalGb, float UsedPct);

internal sealed class PerfSnapshot
{
    public string CpuName { get; init; } = "";
    public float CpuPct { get; init; }
    public float CpuTempC { get; init; }
    public float MemPct { get; init; }
    public double MemUsedGb { get; init; }
    public double MemTotalGb { get; init; }
    public bool GpuAvailable { get; init; }
    public string GpuName { get; init; } = "";
    public float GpuPct { get; init; }
    public float GpuTempC { get; init; }
    public double VramUsedGb { get; init; }
    public double VramTotalGb { get; init; }
    public bool IgpuAvailable { get; init; }
    public float IgpuPct { get; init; }
    public float IgpuTempC { get; init; }
    public double IgpuMemUsedGb { get; init; }
    public double NetDownKbps { get; init; } // KB/s
    public double NetUpKbps { get; init; }   // KB/s
    public DiskStat[] Disks { get; init; } = Array.Empty<DiskStat>();
}

/// <summary>
/// 极低开销系统性能采样器：
/// - CPU: kernel32!GetSystemTimes（零进程枚举、零 GC）
/// - RAM: kernel32!GlobalMemoryStatusEx
/// - GPU: nvml.dll P/Invoke（零子进程，0.05ms 级读取利用率/显存/温度）
/// - NET: NetworkInterface 累计字节差
/// - DISK: DriveInfo（每 30 秒缓存刷新一次）
/// </summary>
internal sealed class SystemMonitor : IDisposable
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out ulong lpIdleTime, out ulong lpKernelTime, out ulong lpUserTime);

    [DllImport("psapi.dll", SetLastError = true)]
    private static extern bool EmptyWorkingSet(IntPtr hProcess);

    // ---- NVML ----
    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization { public uint gpu; public uint memory; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory { public ulong total; public ulong free; public ulong used; }

    [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2")]
    private static extern int NvmlInit();
    [DllImport("nvml.dll", EntryPoint = "nvmlShutdown")]
    private static extern int NvmlShutdown();
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetHandleByIndex_v2")]
    private static extern int NvmlGetHandle(uint index, out IntPtr device);
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetName")]
    private static extern int NvmlGetName(IntPtr device, byte[] name, uint length);
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetUtilizationRates")]
    private static extern int NvmlGetUtil(IntPtr device, out NvmlUtilization util);
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetMemoryInfo")]
    private static extern int NvmlGetMem(IntPtr device, out NvmlMemory mem);
    [DllImport("nvml.dll", EntryPoint = "nvmlDeviceGetTemperature")]
    private static extern int NvmlGetTemp(IntPtr device, uint sensorType, out uint temp);

    private ulong _prevIdle, _prevKernel, _prevUser;
    private bool _hasPrevCpu;
    private readonly string _cpuName;
    private volatile float _cpuTempC;
    private volatile bool _igpuAvailable;
    private volatile float _igpuPct;
    private volatile float _igpuTempC;
    private volatile float _igpuMemUsedGb;
    private DateTime _lastTempAt = DateTime.MinValue;
    private int _tempInFlight;
    private static readonly HttpClient LhmHttp = new() { Timeout = TimeSpan.FromMilliseconds(900) };

    private bool _nvmlOk;
    private IntPtr _gpuDevice;
    private string _gpuShortName = "GPU";

    private long _prevRx, _prevTx;
    private DateTime _prevNetAt = DateTime.MinValue;

    private DateTime _lastDiskAt = DateTime.MinValue;
    private DiskStat[] _disks = Array.Empty<DiskStat>();

    public SystemMonitor()
    {
        _cpuName = ReadCpuName();
        TryInitNvml();
    }

    private static string ReadCpuName()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            string raw = (key?.GetValue("ProcessorNameString")?.ToString() ?? "").Trim();
            if (raw.Length > 0)
            {
                // 精简冗长后缀，如 "AMD Ryzen 7 9700X 8-Core Processor" -> "AMD Ryzen 7 9700X"
                int idx = raw.IndexOf("-Core", StringComparison.OrdinalIgnoreCase);
                if (idx > 0)
                {
                    int sp = raw.LastIndexOf(' ', idx);
                    if (sp > 0) raw = raw.Substring(0, sp).Trim();
                }
                raw = raw.Replace("(R)", "").Replace("(TM)", "").Replace("CPU", "").Trim();
                while (raw.Contains("  ")) raw = raw.Replace("  ", " ");
                return raw;
            }
        }
        catch { }
        return "";
    }

    private void TriggerCpuTempRefresh()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastTempAt).TotalSeconds < 2.0) return;
        if (Interlocked.CompareExchange(ref _tempInFlight, 1, 0) != 0) return;
        _lastTempAt = now;
        _ = Task.Run(async () =>
        {
            try
            {
                string json = await LhmHttp.GetStringAsync("http://127.0.0.1:8085/data.json").ConfigureAwait(false);
                using var doc = JsonDocument.Parse(json);
                float temp = FindCpuTemp(doc.RootElement, false);
                if (temp > 0 && temp < 130) _cpuTempC = temp;
                if (FindAmdIgpu(doc.RootElement, out float igPct, out float igTemp, out float igMemMb))
                {
                    _igpuAvailable = true;
                    _igpuPct = Math.Clamp(igPct, 0f, 100f);
                    if (igTemp > 0 && igTemp < 130) _igpuTempC = igTemp;
                    _igpuMemUsedGb = igMemMb / 1024f;
                }
            }
            catch { }
            finally { Interlocked.Exchange(ref _tempInFlight, 0); }
        });
    }

    private static float FindCpuTemp(JsonElement node, bool inCpu)
    {
        string text = node.TryGetProperty("Text", out var tEl) && tEl.ValueKind == JsonValueKind.String ? (tEl.GetString() ?? "") : "";
        bool nowInCpu = inCpu || text.Contains("Ryzen", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Intel Core", StringComparison.OrdinalIgnoreCase)
            || text.Contains("Processor", StringComparison.OrdinalIgnoreCase);

        if (nowInCpu && (text.Contains("Tctl/Tdie", StringComparison.OrdinalIgnoreCase)
            || text.Equals("CPU Package", StringComparison.OrdinalIgnoreCase)
            || text.Contains("CCD1", StringComparison.OrdinalIgnoreCase)))
        {
            if (node.TryGetProperty("Value", out var vEl) && vEl.ValueKind == JsonValueKind.String)
            {
                string val = (vEl.GetString() ?? "").Replace("°C", "").Trim();
                if (float.TryParse(val, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float f) && f > 0)
                    return f;
            }
        }
        if (node.TryGetProperty("Children", out var ch) && ch.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in ch.EnumerateArray())
            {
                float r = FindCpuTemp(c, nowInCpu);
                if (r > 0) return r;
            }
        }
        return 0;
    }

    private static bool FindAmdIgpu(JsonElement node, out float pct, out float temp, out float memMb)
    {
        pct = 0; temp = 0; memMb = 0;
        string text = node.TryGetProperty("Text", out var tEl) && tEl.ValueKind == JsonValueKind.String ? (tEl.GetString() ?? "") : "";
        if (text.Contains("Radeon", StringComparison.OrdinalIgnoreCase) && !text.Contains("RX ", StringComparison.OrdinalIgnoreCase))
        {
            float dedicated = 0, shared = 0;
            ReadIgpuSubtree(node, "", ref pct, ref temp, ref dedicated, ref shared);
            memMb = dedicated + shared;
            return true;
        }
        if (node.TryGetProperty("Children", out var ch) && ch.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in ch.EnumerateArray())
                if (FindAmdIgpu(c, out pct, out temp, out memMb)) return true;
        }
        return false;
    }

    private static void ReadIgpuSubtree(JsonElement node, string section, ref float pct, ref float temp, ref float dedicatedMb, ref float sharedMb)
    {
        string text = node.TryGetProperty("Text", out var tEl) && tEl.ValueKind == JsonValueKind.String ? (tEl.GetString() ?? "") : "";
        string curSec = text is "Temperatures" or "Load" or "Data" ? text : section;
        if (node.TryGetProperty("Value", out var vEl) && vEl.ValueKind == JsonValueKind.String)
        {
            string raw = (vEl.GetString() ?? "").Trim();
            float ParseNum(string s)
            {
                string clean = s.Replace("°C", "").Replace("%", "").Replace("MB", "").Replace("GB", "").Trim();
                return float.TryParse(clean, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float f) ? f : 0f;
            }
            if (curSec == "Temperatures" && (text.Contains("VR SoC", StringComparison.OrdinalIgnoreCase) || text.Contains("GPU Core", StringComparison.OrdinalIgnoreCase)))
            {
                float v = ParseNum(raw);
                if (v > 0 && temp <= 0) temp = v;
            }
            else if (curSec == "Load" && (text.Equals("GPU Core", StringComparison.OrdinalIgnoreCase) || text.Equals("D3D 3D", StringComparison.OrdinalIgnoreCase)))
            {
                float v = ParseNum(raw);
                if (v > pct) pct = v;
            }
            else if (curSec == "Data")
            {
                if (text.Equals("GPU Memory Used", StringComparison.OrdinalIgnoreCase) || text.Equals("D3D Dedicated Memory Used", StringComparison.OrdinalIgnoreCase))
                {
                    float v = ParseNum(raw);
                    if (raw.EndsWith("GB", StringComparison.OrdinalIgnoreCase)) v *= 1024f;
                    if (v > dedicatedMb) dedicatedMb = v;
                }
                else if (text.Equals("D3D Shared Memory Used", StringComparison.OrdinalIgnoreCase))
                {
                    float v = ParseNum(raw);
                    if (raw.EndsWith("GB", StringComparison.OrdinalIgnoreCase)) v *= 1024f;
                    if (v > sharedMb) sharedMb = v;
                }
            }
        }
        if (node.TryGetProperty("Children", out var ch) && ch.ValueKind == JsonValueKind.Array)
            foreach (var c in ch.EnumerateArray())
                ReadIgpuSubtree(c, curSec, ref pct, ref temp, ref dedicatedMb, ref sharedMb);
    }

    public static async Task<(int FreedRamMb, bool FreedComfyVram)> CleanMemoryAndVramAsync()
    {
        double beforeUsedMb = 0;
        if (Native.GlobalMemoryStatusEx(out var m1))
            beforeUsedMb = (m1.ullTotalPhys - m1.ullAvailPhys) / (1024.0 * 1024.0);

        bool comfyFreed = false;
        // 1) 若本机 ComfyUI 正在运行，请求其官方 /free 接口安全卸载残留模型释放显存
        try
        {
            using var content = new StringContent("{\"unload_models\":true,\"free_memory\":true}", System.Text.Encoding.UTF8, "application/json");
            using var resp = await LhmHttp.PostAsync("http://127.0.0.1:8188/free", content).ConfigureAwait(false);
            comfyFreed = resp.IsSuccessStatusCode;
        }
        catch { }

        // 2) 安全裁剪各非核心进程闲置工作集内存（释放闲置 RAM + 共享显存缓冲）
        await Task.Run(() =>
        {
            try
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, true, true);
                GC.WaitForPendingFinalizers();
                var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                {
                    "Idle", "System", "Registry", "smss", "csrss", "wininit", "services", "lsass", "Memory Compression"
                };
                foreach (var p in System.Diagnostics.Process.GetProcesses())
                {
                    try
                    {
                        if (skip.Contains(p.ProcessName)) continue;
                        if (p.Handle != IntPtr.Zero) EmptyWorkingSet(p.Handle);
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
        }).ConfigureAwait(false);

        double afterUsedMb = beforeUsedMb;
        if (Native.GlobalMemoryStatusEx(out var m2))
            afterUsedMb = (m2.ullTotalPhys - m2.ullAvailPhys) / (1024.0 * 1024.0);
        int freed = Math.Max(0, (int)Math.Round(beforeUsedMb - afterUsedMb));
        Log.Info($"PERF CLEAN freedRam={freed}MB comfyVram={comfyFreed}");
        return (freed, comfyFreed);
    }

    private void TryInitNvml()
    {
        try
        {
            if (NvmlInit() == 0 && NvmlGetHandle(0, out _gpuDevice) == 0 && _gpuDevice != IntPtr.Zero)
            {
                var buf = new byte[96];
                if (NvmlGetName(_gpuDevice, buf, (uint)buf.Length) == 0)
                {
                    int len = Array.IndexOf(buf, (byte)0);
                    if (len < 0) len = buf.Length;
                    string full = System.Text.Encoding.ASCII.GetString(buf, 0, len).Trim();
                    _gpuShortName = full.Replace("NVIDIA GeForce ", "", StringComparison.OrdinalIgnoreCase).Trim();
                }
                _nvmlOk = true;
                Log.Info($"NVML initialized gpu='{_gpuShortName}'");
            }
        }
        catch (Exception ex)
        {
            _nvmlOk = false;
            Log.Warn("NVML unavailable: " + ex.Message);
        }
    }

    public PerfSnapshot Sample()
    {
        // 1) CPU
        float cpu = 0;
        if (GetSystemTimes(out ulong idle, out ulong kernel, out ulong user))
        {
            if (_hasPrevCpu)
            {
                ulong dIdle = idle - _prevIdle;
                ulong dTotal = (kernel - _prevKernel) + (user - _prevUser);
                if (dTotal > 0 && dTotal >= dIdle)
                    cpu = (float)Math.Clamp((double)(dTotal - dIdle) / dTotal * 100.0, 0.0, 100.0);
            }
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasPrevCpu = true;
        }

        // 1.5) CPU 温度（异步 2s 拉取本机 LibreHardwareMonitor 8085，不阻塞主线程）
        TriggerCpuTempRefresh();

        // 2) RAM
        float memPct = 0;
        double memUsedGb = 0, memTotalGb = 0;
        if (Native.GlobalMemoryStatusEx(out var ms) && ms.ullTotalPhys > 0)
        {
            memTotalGb = ms.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
            double availGb = ms.ullAvailPhys / (1024.0 * 1024.0 * 1024.0);
            memUsedGb = Math.Max(0, memTotalGb - availGb);
            memPct = (float)(memUsedGb / memTotalGb * 100.0);
        }

        // 3) GPU (NVML)
        float gpuPct = 0, gpuTemp = 0;
        double vramUsedGb = 0, vramTotalGb = 0;
        if (_nvmlOk && _gpuDevice != IntPtr.Zero)
        {
            try
            {
                if (NvmlGetUtil(_gpuDevice, out var u) == 0) gpuPct = u.gpu;
                if (NvmlGetMem(_gpuDevice, out var m) == 0 && m.total > 0)
                {
                    vramTotalGb = m.total / (1024.0 * 1024.0 * 1024.0);
                    vramUsedGb = m.used / (1024.0 * 1024.0 * 1024.0);
                }
                if (NvmlGetTemp(_gpuDevice, 0, out uint t) == 0) gpuTemp = t;
            }
            catch { }
        }

        // 4) NET
        double downKbps = 0, upKbps = 0;
        try
        {
            long rx = 0, tx = 0;
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up) continue;
                if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback || nic.NetworkInterfaceType == NetworkInterfaceType.Tunnel) continue;
                var st = nic.GetIPv4Statistics();
                rx += st.BytesReceived;
                tx += st.BytesSent;
            }
            var now = DateTime.UtcNow;
            if (_prevNetAt != DateTime.MinValue)
            {
                double dt = (now - _prevNetAt).TotalSeconds;
                if (dt > 0.15 && rx >= _prevRx && tx >= _prevTx)
                {
                    downKbps = (rx - _prevRx) / 1024.0 / dt;
                    upKbps = (tx - _prevTx) / 1024.0 / dt;
                }
            }
            _prevRx = rx;
            _prevTx = tx;
            _prevNetAt = now;
        }
        catch { }

        // 5) DISK (30s cache, 自动扫描全部本地固定盘)
        var nowLocal = DateTime.UtcNow;
        if ((nowLocal - _lastDiskAt).TotalSeconds >= 30)
        {
            _lastDiskAt = nowLocal;
            _disks = ReadFixedDrives();
        }

        return new PerfSnapshot
        {
            CpuName = _cpuName,
            CpuPct = cpu,
            CpuTempC = _cpuTempC,
            MemPct = memPct,
            MemUsedGb = memUsedGb,
            MemTotalGb = memTotalGb,
            GpuAvailable = _nvmlOk,
            GpuName = _gpuShortName,
            GpuPct = gpuPct,
            GpuTempC = gpuTemp,
            VramUsedGb = vramUsedGb,
            VramTotalGb = vramTotalGb,
            IgpuAvailable = _igpuAvailable,
            IgpuPct = _igpuPct,
            IgpuTempC = _igpuTempC,
            IgpuMemUsedGb = _igpuMemUsedGb,
            NetDownKbps = downKbps,
            NetUpKbps = upKbps,
            Disks = _disks,
        };
    }

    private static DiskStat[] ReadFixedDrives()
    {
        var list = new List<DiskStat>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.DriveType != DriveType.Fixed || !d.IsReady || d.TotalSize <= 0) continue;
                    string name = d.Name.TrimEnd('\\');
                    double freeGb = d.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                    double totalGb = d.TotalSize / (1024.0 * 1024.0 * 1024.0);
                    float usedPct = (float)Math.Clamp((totalGb - freeGb) / totalGb * 100.0, 0.0, 100.0);
                    list.Add(new DiskStat(name, freeGb, totalGb, usedPct));
                }
                catch { }
            }
        }
        catch { }
        return list.OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public void Dispose()
    {
        if (_nvmlOk)
        {
            _nvmlOk = false;
            try { NvmlShutdown(); } catch { }
        }
    }
}
