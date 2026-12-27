using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Text;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace MacDock;

/// <summary>文件暂存架 + 剪切板历史卡（默认 x=18, y=1205, 280x290 CSS）。绝不删除原文件。</summary>
internal sealed class ShelfForm : CardWindowBase
{
    private const int MaxClips = 15;
    private readonly string _shelfFile;
    private readonly List<ShelfFileItem> _files = new();
    private readonly List<ClipItem> _clips = new();
    private readonly System.Windows.Forms.Timer _clipTimer = new() { Interval = 1200 };
    private int _nextFileId = 1;
    private int _nextClipId = 1;
    private string? _lastClipText;
    private string? _lastClipImgSig;
    private bool _picking;

    private sealed class ShelfFileItem
    {
        public int Id { get; set; }
        public string Path { get; set; } = "";
    }

    private sealed class ClipItem
    {
        public int Id { get; set; }
        public string Kind { get; set; } = "text";
        public string Text { get; set; } = "";
        public string Png { get; set; } = "";
        public byte[]? RawPng { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
    }

    public ShelfForm(string wwwRoot, string dataDir, CoreWebView2Environment? env = null)
        : base(wwwRoot, dataDir, "shelf", width: 280, height: 280, minW: 200, minH: 180, maxW: 720, maxH: 900, defaultY: 712, env: env)
    {
        _shelfFile = Path.Combine(dataDir, "shelf-data.json");
        AllowDrop = true;
        DragEnter += (_, e) =>
        {
            if (e.Data != null && e.Data.GetDataPresent(DataFormats.FileDrop))
                e.Effect = DragDropEffects.Copy;
        };
        DragDrop += (_, e) =>
        {
            if (e.Data?.GetData(DataFormats.FileDrop) is string[] paths && paths.Length > 0)
                AddFiles(paths);
        };
        _clipTimer.Tick += (_, _) => PollClipboard();
    }

    protected override void OnCardReady()
    {
        LoadFiles();
        PushFiles();
        PollClipboard();
        PushClips();
        _clipTimer.Start();
    }

    protected override void OnMessage(string type, JsonElement root)
    {
        switch (type)
        {
            case "shelf-ready":
                PushFiles();
                PushClips();
                break;
            case "files-pick":
                PickFiles();
                break;
            case "files-clear":
                _files.Clear();
                SaveFiles();
                PushFiles();
                break;
            case "file-remove":
                if (root.TryGetProperty("id", out var rid) && rid.TryGetInt32(out int removeId))
                {
                    _files.RemoveAll(f => f.Id == removeId);
                    SaveFiles();
                    PushFiles();
                    SendFeedback("已移出列表，原文件仍在原位。", "已移出");
                }
                break;
            case "file-copy":
                if (root.TryGetProperty("id", out var cid) && cid.TryGetInt32(out int copyId))
                {
                    var item = _files.Find(f => f.Id == copyId);
                    if (item != null)
                    {
                        try
                        {
                            _lastClipText = item.Path;
                            Clipboard.SetText(item.Path);
                            SendFeedback("已复制文件路径到剪切板。", "已复制路径");
                        }
                        catch (Exception ex) { Log.Warn("SHELF copy: " + ex.Message); }
                    }
                }
                break;
            case "file-reveal":
                if (root.TryGetProperty("id", out var oid) && oid.TryGetInt32(out int openId))
                {
                    var item = _files.Find(f => f.Id == openId);
                    if (item != null)
                    {
                        try
                        {
                            if (File.Exists(item.Path))
                                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{item.Path}\"") { UseShellExecute = true });
                            else if (Directory.Exists(item.Path))
                                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{item.Path}\"") { UseShellExecute = true });
                            else
                                SendFeedback("原文件已移走或重命名。", "文件不存在");
                        }
                        catch (Exception ex) { Log.Warn("SHELF reveal: " + ex.Message); }
                    }
                }
                break;
            case "clip-copy":
                if (root.TryGetProperty("id", out var clid) && clid.TryGetInt32(out int clipId))
                {
                    var clip = _clips.Find(c => c.Id == clipId);
                    if (clip != null) RestoreClip(clip);
                }
                break;
        }
    }

    private void PickFiles()
    {
        if (_picking) return;
        _picking = true;
        PushFiles();
        try
        {
            using var dlg = new OpenFileDialog
            {
                Title = "添加文件到暂存架（不会移动原文件）",
                Multiselect = true,
                CheckFileExists = true
            };
            if (dlg.ShowDialog(this) == DialogResult.OK && dlg.FileNames.Length > 0)
            {
                AddFiles(dlg.FileNames);
            }
            else
            {
                Send("shelf", new { type = "choice-cancelled" });
            }
        }
        catch (Exception ex)
        {
            Log.Warn("SHELF pick: " + ex.Message);
            Send("shelf", new { type = "choice-cancelled" });
        }
        finally
        {
            _picking = false;
            PushFiles();
        }
    }

    private void AddFiles(IEnumerable<string> paths)
    {
        int added = 0;
        foreach (var raw in paths)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            string full = raw.Trim();
            if (_files.Any(f => string.Equals(f.Path, full, StringComparison.OrdinalIgnoreCase))) continue;
            _files.Insert(0, new ShelfFileItem { Id = _nextFileId++, Path = full });
            added++;
        }
        if (added > 0)
        {
            SaveFiles();
            PushFiles();
            SendFeedback($"已暂存 {added} 个文件（仅记录快捷引用）。", $"已添加 {added} 项");
        }
    }

    private void LoadFiles()
    {
        try
        {
            if (!File.Exists(_shelfFile)) return;
            using var doc = JsonDocument.Parse(File.ReadAllText(_shelfFile, Encoding.UTF8));
            if (doc.RootElement.TryGetProperty("files", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                _files.Clear();
                foreach (var el in arr.EnumerateArray())
                {
                    string? p = el.ValueKind == JsonValueKind.String ? el.GetString()
                        : (el.ValueKind == JsonValueKind.Object && el.TryGetProperty("path", out var pe) ? pe.GetString() : null);
                    if (!string.IsNullOrWhiteSpace(p))
                        _files.Add(new ShelfFileItem { Id = _nextFileId++, Path = p! });
                }
            }
        }
        catch (Exception ex) { Log.Warn("SHELF load: " + ex.Message); }
    }

    private void SaveFiles()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            var json = JsonSerializer.Serialize(new
            {
                files = _files.Select(f => f.Path).ToArray(),
                savedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")
            }, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(_shelfFile, json, new UTF8Encoding(false));
        }
        catch (Exception ex) { Log.Warn("SHELF save: " + ex.Message); }
    }

    private void PushFiles()
    {
        var list = _files.Select(f =>
        {
            bool exists = File.Exists(f.Path) || Directory.Exists(f.Path);
            long size = 0;
            try { if (File.Exists(f.Path)) size = new FileInfo(f.Path).Length; } catch { }
            string name = Path.GetFileName(f.Path);
            if (string.IsNullOrEmpty(name)) name = f.Path;
            string ext = Path.GetExtension(f.Path).TrimStart('.');
            return new { id = f.Id, path = f.Path, name, ext, size, missing = !exists };
        }).ToArray();
        Send("files", new { type = "files", busy = _picking, files = list }, keepLast: true);
    }

    private void PollClipboard()
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            if (Clipboard.ContainsText())
            {
                string txt = Clipboard.GetText();
                if (!string.IsNullOrWhiteSpace(txt) && txt != _lastClipText)
                {
                    _lastClipText = txt;
                    _clips.RemoveAll(c => c.Kind == "text" && c.Text == txt);
                    _clips.Insert(0, new ClipItem { Id = _nextClipId++, Kind = "text", Text = txt.Length > 4000 ? txt[..4000] : txt });
                    TrimClips();
                    PushClips();
                }
            }
            else if (Clipboard.ContainsImage())
            {
                using var img = Clipboard.GetImage();
                if (img == null) return;
                int tw = Math.Min(160, Math.Max(1, img.Width));
                int th = Math.Max(1, (int)Math.Round(img.Height * (tw / (double)Math.Max(1, img.Width))));
                using var thumb = new Bitmap(tw, th);
                using (var g = Graphics.FromImage(thumb))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.DrawImage(img, 0, 0, tw, th);
                }
                using var thumbMs = new MemoryStream();
                thumb.Save(thumbMs, ImageFormat.Png);
                string b64 = Convert.ToBase64String(thumbMs.ToArray());
                string sig = $"{img.Width}x{img.Height}:{b64.Length}:{(b64.Length > 40 ? b64[..40] : b64)}";
                if (sig != _lastClipImgSig)
                {
                    _lastClipImgSig = sig;
                    using var rawMs = new MemoryStream();
                    img.Save(rawMs, ImageFormat.Png);
                    _clips.Insert(0, new ClipItem
                    {
                        Id = _nextClipId++,
                        Kind = "image",
                        Png = "data:image/png;base64," + b64,
                        RawPng = rawMs.ToArray(),
                        Width = img.Width,
                        Height = img.Height
                    });
                    TrimClips();
                    PushClips();
                }
            }
        }
        catch { /* 剪贴板短暂被占用时忽略 */ }
    }

    private void RestoreClip(ClipItem clip)
    {
        try
        {
            if (clip.Kind == "image" && clip.RawPng != null)
            {
                using var ms = new MemoryStream(clip.RawPng);
                using var bmp = new Bitmap(ms);
                Clipboard.SetImage(bmp);
                SendFeedback("图片已写回系统剪切板。", "已复制图片");
            }
            else
            {
                _lastClipText = clip.Text;
                Clipboard.SetText(clip.Text);
                SendFeedback("文本已写回系统剪切板。", "已复制");
            }
        }
        catch (Exception ex)
        {
            Log.Warn("SHELF restore clip: " + ex.Message);
            SendFeedback("写入剪切板失败，请稍后重试。", "复制失败");
        }
    }

    private void TrimClips()
    {
        while (_clips.Count > MaxClips) _clips.RemoveAt(_clips.Count - 1);
    }

    private void PushClips()
    {
        var list = _clips.Select(c => new
        {
            id = c.Id,
            kind = c.Kind,
            text = c.Text,
            png = c.Png,
            width = c.Width,
            height = c.Height
        }).ToArray();
        Send("clips", new { type = "clips", clips = list }, keepLast: true);
    }

    private void SendFeedback(string message, string? toast = null)
        => Send("feedback", new { type = "feedback", message, toast });

    protected override void Cleanup()
    {
        _clipTimer.Stop();
        _clipTimer.Dispose();
    }
}
