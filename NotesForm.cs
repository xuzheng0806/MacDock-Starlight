using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace MacDock;

/// <summary>清单直接写盘；计时只在卡片内运行，音频走系统 Asterisk 提示音。</summary>
internal sealed class NotesForm : CardWindowBase
{
    private readonly string _notesFile;
    private readonly List<NoteItem> _todos = new();
    private readonly System.Windows.Forms.Timer _saveTimer = new() { Interval = 120 };
    private bool _dirty, _loaded, _closingNotes, _editing;
    private const uint SWP_NOMOVE = 2, SWP_NOSIZE = 1, SWP_NOZORDER = 4, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20;
    private sealed class NoteItem { public int Id { get; set; } public string Text { get; set; } = ""; public bool Done { get; set; } }
    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
    private const uint WM_ACTIVATE = 0x0006, WM_TABLET_QUERYSYSTEMGESTURESTATUS = 0x02CC;
    private IntPtr _inputHwnd, _previousFocus;
    private uint _editThread, _foregroundThread;
    private bool _attached, _lockedInput;
    private WndProc? _keyboardHook;
    private IntPtr _hook;

    public NotesForm(string wwwRoot, string dataDir, CoreWebView2Environment? env = null)
        : base(wwwRoot, dataDir, "notes", width: 280, height: 250, minW: 220, minH: 200, maxW: 720, maxH: 900, defaultY: 444, env: env)
    {
        TextInputRequired = true;
        _notesFile = Path.Combine(dataDir, "notes-data.json");
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); FlushTodos(); };
        _keyboardHook = KeyboardHook;
        _hook = SetWindowLongPtr(Handle, -4, Marshal.GetFunctionPointerForDelegate(_keyboardHook));
    }
    protected override void OnCardReady()
    {
        try
        {
            if (!File.Exists(_notesFile)) { _loaded = true; _dirty = true; FlushTodos(); }
            else LoadTodos();
            if (_loaded) SendTodos();
        }
        catch (Exception ex)
        {
            Log.Warn("NOTES load: " + ex.Message);
            Send("notes", new { type = "notes-error", message = "便签文件无法读取，未覆盖原内容。" });
        }
    }
    private void LoadTodos()
    {
        string raw = File.ReadAllText(_notesFile, Encoding.UTF8);
        if (string.IsNullOrWhiteSpace(raw)) { _loaded = true; return; }
        using var doc = JsonDocument.Parse(raw); var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("todos", out var arr) || arr.ValueKind != JsonValueKind.Array) throw new JsonException("Expected todos array");
        _todos.Clear(); var ids = new HashSet<int>();
        foreach (var el in arr.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty("id", out var idEl) || !idEl.TryGetInt32(out int id) || !el.TryGetProperty("text", out var textEl) || textEl.ValueKind != JsonValueKind.String) continue;
            string? text = textEl.GetString(); if (string.IsNullOrWhiteSpace(text) || text.Length > 300 || !ids.Add(id)) continue;
            _todos.Add(new NoteItem { Id = id, Text = text, Done = el.TryGetProperty("done", out var d) && d.ValueKind == JsonValueKind.True });
        }
        _loaded = true;
    }
    private void SendTodos() => Send("notes", new { type = "notes", todos = _todos.Select(t => new { id = t.Id, text = t.Text, done = t.Done }) });
    private void SaveSoon() { if (!_loaded) return; _dirty = true; _saveTimer.Stop(); _saveTimer.Start(); }
    private void FlushTodos()
    {
        if (!_loaded || !_dirty || _closingNotes) return;
        try
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(_notesFile, JsonSerializer.Serialize(new { todos = _todos.Select(t => new { id = t.Id, text = t.Text, done = t.Done }), savedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") }, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
            _dirty = false; Send("notes-saved", new { type = "notes-saved" });
        }
        catch (Exception ex) { Log.Warn("NOTES save: " + ex.Message); Send("notes", new { type = "notes-error", message = "便签写入失败，请检查数据目录权限。" }); }
    }
    protected override void OnMessage(string type, JsonElement root)
    {
        switch (type)
        {
            case "editor-focus":
                if (!_editing && root.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String) BeginEdit(id.GetString() ?? ""); return;
            case "editor-blur": EndEdit(); return;
            case "note-edit": EndEdit(); return;
            case "todo-save":
                if (!_loaded) return;
                int key = root.TryGetProperty("id", out var savedId) && savedId.TryGetInt32(out int parsedId) ? parsedId : -1;
                if (root.TryGetProperty("todo", out var todo) && todo.ValueKind == JsonValueKind.Object)
                {
                    string text = todo.TryGetProperty("text", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
                    int idVal = todo.TryGetProperty("id", out var k) && k.TryGetInt32(out int kId) ? kId : key;
                    if (idVal < 0 || text.Length > 300 || string.IsNullOrWhiteSpace(text) || !todo.TryGetProperty("done", out var done) || (done.ValueKind != JsonValueKind.True && done.ValueKind != JsonValueKind.False)) return;
                    var item = _todos.Find(t => t.Id == idVal);
                    if (item == null) _todos.Add(new NoteItem { Id = idVal, Text = text, Done = done.GetBoolean() });
                    else { item.Text = text; item.Done = done.GetBoolean(); }
                }
                else if (key >= 0) _todos.RemoveAll(t => t.Id == key);
                SaveSoon(); return;
            case "timer-finished":
                if (!_closingNotes) FlushTodos();
                try { System.Media.SystemSounds.Asterisk.Play(); } catch { }
                return;
            default: return;
        }
    }

    private void BeginEdit(string id)
    {
        if (_editing || !IsHandleCreated) return;
        _editing = true; _previousFocus = Native.GetForegroundWindow();
        RequestTopMost = false; TopMost = false;
        Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        AttachInput(); _lockedInput = true; Activate();
        if (_inputHwnd == IntPtr.Zero) _inputHwnd = FindInput(Handle);
        if (_inputHwnd != IntPtr.Zero) SetFocus(_inputHwnd);
        Send("focus", new { type = "editor-focus", id, ok = true });
    }
    private void AttachInput()
    {
        if (_attached) return;
        IntPtr fg = Native.GetForegroundWindow();
        uint thread = GetCurrentThreadId(), fgThread = Native.GetWindowThreadProcessId(fg, out _);
        if (fgThread != 0 && fgThread != thread) _attached = Native.AttachThreadInput(thread, fgThread, true);
        _editThread = thread; _foregroundThread = fgThread;
    }
    private void EndEdit()
    {
        if (!_editing) return;
        _editing = false; _lockedInput = false;
        if (_attached) { Native.AttachThreadInput(_editThread, _foregroundThread, false); _attached = false; }
        if (!IsDisposed)
        {
            if (_inputHwnd != IntPtr.Zero) ShowWindow(_inputHwnd, 0);
            RequestTopMost = true; TopMost = true; KeepTopMost();
            Native.SetWindowPos(Handle, IntPtr.Zero, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
            if (_previousFocus != IntPtr.Zero && _previousFocus != Handle && IsWindow(_previousFocus)) Native.SetForegroundWindow(_previousFocus);
            Send("focus", new { type = "editor-focus", ok = false });
        }
    }
    private IntPtr KeyboardHook(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_ACTIVATE && (wParam.ToInt64() & 0xFFFF) == 0 && _editing) { if (IsVisibleToUser) BeginInvoke(new Action(EndEdit)); return IntPtr.Zero; }
        if (msg == WM_TABLET_QUERYSYSTEMGESTURESTATUS) return (IntPtr)0x100;
        return CallWindowProc(_hook, hwnd, msg, wParam, lParam);
    }
    private static IntPtr FindInput(IntPtr parent)
    {
        IntPtr match = IntPtr.Zero;
        EnumChildWindows(parent, (h, _) =>
        {
            if (Native.GetClassName(h).Contains("Chrome_WidgetWin", StringComparison.Ordinal))
            { match = h; return false; }
            return true;
        }, IntPtr.Zero);
        return match;
    }
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (_dirty && !_closingNotes) { _closingNotes = true; FlushTodos(); }
        EndEdit();
        base.OnFormClosing(e);
    }
    protected override void Cleanup()
    {
        _saveTimer.Stop(); _saveTimer.Dispose();
        if (_hook != IntPtr.Zero && IsHandleCreated) { try { SetWindowLongPtr(Handle, -4, _hook); } catch { } }
        _hook = IntPtr.Zero; _keyboardHook = null;
    }
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr hwnd);
    [DllImport("kernel32.dll", EntryPoint = "GetCurrentThreadId")]
    private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern IntPtr SetFocus(IntPtr hwnd);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    private delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc proc, IntPtr l);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr proc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CallWindowProc(IntPtr prev, IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);
}
