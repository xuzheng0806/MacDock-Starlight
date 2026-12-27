using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace MacDock;

/// <summary>通过本地进程快照呈现协作工作台；4000ms 异步采样对比 CPU 与工作集，
/// 不依赖任何私有 AI 平台接口，不启动、关闭或执行外部程序。</summary>
internal sealed class AiBoardForm : CardWindowBase
{
    private sealed record Member(string Id, string Label, string Role, string Mark, string[] Exes);
    private sealed record Sample(int Pid, long Cpu, long Start, long WorkingSet, bool Idle);
    private static readonly Member[] MemberList =
    {
        new("antigravity", "杰米奈", "Antigravity", "J", new[] { "Antigravity.exe", "antigravity.exe" }),
        new("deepseek", "深深", "DeepSeek Harness", "S", new[] { "DeepSeek Harness.exe", "dsh.exe" }),
        new("codex", "龙妈", "GPT龙娘 / Codex", "L", new[] { "codex.exe", "ChatGPT.exe", "GPT.exe", "codex-code-mode-host.exe", "codex-dragongirl.exe" }),
        new("gemini", "Gemini", "Google Gemini", "G", new[] { "Gemini.exe", "chrome.exe", "msedge.exe" }),
    };
    private readonly System.Windows.Forms.Timer _poll = new() { Interval = 4000 }, _cooldown = new() { Interval = 4000 };
    private readonly CancellationTokenSource _cancel = new();
    private readonly Dictionary<string, List<Dictionary<int, (long CPU, long Start, long Work)>>> _samples = new();
    private readonly HashSet<string> _withActivity = new();
    private readonly Dictionary<string, string> _notes = new();
    private readonly Dictionary<string, bool> _running = new();
    private int _probeBusy, _generation;
    private bool _sampled;

    public AiBoardForm(string wwwRoot, string dataDir, CoreWebView2Environment? env = null)
        : base(wwwRoot, dataDir, "aiboard", 280, 248, 220, 180, 720, 900, 176, env)
    {
        _poll.Tick += (_, _) => { _poll.Stop(); StartProbe(); };
        _cooldown.Tick += (_, _) => { _cooldown.Stop(); StartProbe(); };
    }
    protected override void OnCardReady()
    {
        Publish(); PublishNotes();
        StartProbe();
    }
    protected override void OnVisibilityChanged()
    {
        _poll.Stop(); _cooldown.Stop();
        if (EnabledForUser) { StartProbe(); }
        else { _running.Clear(); _samples.Clear(); _withActivity.Clear(); _sampled = false; }
    }
    private void StartProbe()
    {
        if (!EnabledForUser || _cancel.IsCancellationRequested || Interlocked.CompareExchange(ref _probeBusy, 1, 0) != 0) return;
        int gen = ++_generation;
        CancellationToken token = _cancel.Token;
        _ = Task.Run(() =>
        {
            try
            {
                var first = Snapshot();
                if (!token.IsCancellationRequested) Thread.Sleep(500);
                if (token.IsCancellationRequested) return;
                var second = Snapshot();
                if (token.IsCancellationRequested || _closed || IsDisposed || !IsHandleCreated) return;
                BeginInvoke(new Action(() =>
                {
                    if (token.IsCancellationRequested || gen != _generation || !IsHandleCreated) return;
                    Apply(first, second);
                }));
            }
            catch (Exception ex)
            {
                Log.Warn("AIBOARD probe: " + ex.Message);
                Interlocked.Exchange(ref _probeBusy, 0);
                if (!_cancel.IsCancellationRequested && EnabledForUser && IsHandleCreated)
                {
                    try { BeginInvoke(new Action(() => { if (EnabledForUser) _cooldown.Start(); })); }
                    catch (InvalidOperationException) { }
                }
            }
            finally { if (gen == _generation || IsDisposed) Interlocked.Exchange(ref _probeBusy, 0); }
        });
    }
    private static Dictionary<string, Dictionary<int, (long, long, long)>> Snapshot()
    {
        var result = MemberList.ToDictionary(m => m.Id, _ => new Dictionary<int, (long, long, long)>());
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    if (!mExers.Contains(p.ProcessName + ".exe", StringComparer.OrdinalIgnoreCase)) continue;
                    var m = MemberList.First(x => x.Exes.Contains(p.ProcessName + ".exe", StringComparer.OrdinalIgnoreCase));
                    if (m == null) continue;
                    string file = Path.GetFileName(TryPath(p) ?? "");
                    if (m.Id == "gemini" && (!file.Contains("Gemini", StringComparison.OrdinalIgnoreCase) || p.ProcessName.Equals("dsh", StringComparison.OrdinalIgnoreCase))) continue;
                    if (m.Id == "deepseek" && p.ProcessName.Equals("dsh", StringComparison.OrdinalIgnoreCase) && (TryPath(p) ?? "").Contains("app.asar.unpacked", StringComparison.OrdinalIgnoreCase)) continue;
                    if (p.Id == Environment.ProcessId || p.Id == 4) continue;
                    result[m.Id][p.Id] = (p.TotalProcessorTime.Ticks, p.StartTime.ToUniversalTime().Ticks, p.WorkingSet64);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or UnauthorizedAccessException) { }
            }
        }
        return result;
    }
    private static readonly string[] mExers = MemberList.SelectMany(m => m.Exes).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    private static string? TryPath(Process p)
    {
        try { return p.MainModule?.FileName; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException) { return null; }
    }
    private void Apply(Dictionary<string, Dictionary<int, (long, long, long)>> first, Dictionary<string, Dictionary<int, (long, long, long)>> second)
    {
        if (EnabledForUser) _poll.Start();
        foreach (var m in MemberList)
        {
            var now = second[m.Id]; _running[m.Id] = now.Count > 0;
            List<Dictionary<int, (long, long, long)>>? history = null;
            if (now.Count > 0 && _samples.TryGetValue(m.Id, out history) && history.Count >= 1)
            {
                bool active = false;
                foreach (var earlier in history) if (now.Any(kv => earlier.TryGetValue(kv.Key, out var before) && before.Item2 == kv.Value.Item2 && (kv.Value.Item1 > before.Item1 || kv.Value.Item3 != before.Item3))) active = true;
                if (active && m.Id != "gemini") _withActivity.Add(m.Id); else _withActivity.Remove(m.Id);
            }
            if (m.Id != "gemini")
            {
                history = history ?? new(); history.Add(now); if (history.Count > 22) history.RemoveAt(0);
                _samples[m.Id] = history;
            }
        }
        _sampled = true; Publish();
    }
    private void PublishNotes()
    {
        foreach (var kv in _notes) Send("member-note", new { type = "member-status", id = kv.Key, note = kv.Value });
    }
    private void Publish()
    {
        Send("members", new { type = "members", total = MemberList.Length, online = _running.Values.Count(v => v), idle = _withActivity.Count, summary = _sampled ? "点击成员：切到对应工作台" : "正在检测工作台…",
            members = MemberList.Select(m => new { id = m.Id, label = m.Label, role = m.Role, mark = m.Mark, state = !_sampled || !_running.GetValueOrDefault(m.Id) ? "standby" : "online", note = _notes.GetValueOrDefault(m.Id, "") }) });
    }
    protected override void OnMessage(string type, JsonElement root)
    {
        if (type == "member-refresh")
        {
            if (_cooldown.Enabled) return;
            _cooldown.Start(); StartProbe();
        }
        else if (type == "member-status")
        {
            if (root.TryGetProperty("id", out var idEl) && root.TryGetProperty("note", out var noteEl) && idEl.ValueKind == JsonValueKind.String && noteEl.ValueKind == JsonValueKind.String)
            {
                string id = idEl.GetString() ?? "", note = noteEl.GetString() ?? "";
                if (note.Length <= 24 && MemberList.Any(m => m.Id == id)) { _notes[id] = note.Trim(); PublishNotes(); }
            }
        }
        else if (type == "member-open" && root.TryGetProperty("id", out var target) && target.ValueKind == JsonValueKind.String)
            Activate(target.GetString() ?? "");
    }

    private void Activate(string id)
    {
        var m = MemberList.FirstOrDefault(x => x.Id == id); if (m == null) return;
        var found = FindMemberWindows(m);
        var target = found.FirstOrDefault(w => w == Native.GetForegroundWindow());
        if (target == IntPtr.Zero) target = found.FirstOrDefault(w => !Native.IsIconic(w));
        if (target == IntPtr.Zero) target = found.FirstOrDefault();
        if (target == IntPtr.Zero)
        {
            Send("open", new { type = "member-open-result", id, ok = false, message = $"{m.Label} 还没打开可切换的窗口。" });
            return;
        }
        if (Native.IsIconic(target)) Native.ShowWindow(target, Native.SW_RESTORE);
        bool ok = Native.SetForegroundWindow(target);
        Send("open", new { type = "member-open-result", id, ok, message = ok ? $"已切到 {m.Label}" : $"{m.Label} 有窗口，但系统暂时不允许切换。" });
        Log.Info($"AIBOARD switch {id} hwnd=0x{target.ToInt64():X} ok={ok}");
    }
    private List<IntPtr> FindMemberWindows(Member m)
    {
        var pids = new HashSet<uint>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                try
                {
                    if (!m.Exes.Contains(p.ProcessName + ".exe", StringComparer.OrdinalIgnoreCase)) continue;
                    if (m.Id == "gemini" && !(TryPath(p) ?? "").Contains("Gemini", StringComparison.OrdinalIgnoreCase)) continue;
                    if (m.Id == "deepseek" && p.ProcessName.Equals("dsh", StringComparison.OrdinalIgnoreCase)) continue;
                    pids.Add((uint)p.Id);
                }
                catch { }
            }
        }
        var found = new List<IntPtr>();
        Native.EnumWindows((h, _) =>
        {
            if (h == Handle || !Native.IsWindowVisible(h)) return true;
            Native.GetWindowThreadProcessId(h, out uint pid);
            if (!pids.Contains(pid) || (Native.GetWindowLongPtrSafe(h, -20) & Native.WS_EX_TOOLWINDOW) != 0) return true;
            if (!GetWindowRect(h, out Native.RECT rr) || rr.Right - rr.Left < 120 || rr.Bottom - rr.Top < 60) return true;
            if (!Native.IsIconic(h) && string.IsNullOrWhiteSpace(Native.GetWindowText(h))) return true;
            found.Add(h); return true;
        }, IntPtr.Zero);
        return found;
    }
    protected override void Cleanup()
    {
        _cancel.Cancel(); _poll.Stop(); _cooldown.Stop(); _poll.Dispose(); _cooldown.Dispose(); _cancel.Dispose();
    }
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(IntPtr h, out Native.RECT rect);
}
