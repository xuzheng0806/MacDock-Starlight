using System.Drawing;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace MacDock;

/// <summary>玻璃画廊宿主：照片走本地虚拟域名，位置与相册配置分开保存。</summary>
internal sealed class GalleryForm : Form
{
    private const double DefaultWidthCss = 275, DefaultHeightCss = 340;
    private const double MinWidthCss = 200, MinHeightCss = 220, MaxWidthCss = 1200, MaxHeightCss = 1800;
    private const double ShadowPadCss = 8, RadiusCss = 26, MaxPhotoBytes = 64L * 1024 * 1024;
    private const int DefaultIntervalMs = 15000;
    private static readonly string[] PhotoExtensions = [".jpg", ".jpeg", ".png", ".webp"];
    private static readonly JsonSerializerOptions JsonOut = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    private readonly string _wwwRoot, _dataDir, _galleryDir, _posFile, _configFile;
    private readonly WebView2 _webView;
    private readonly System.Windows.Forms.Timer _topMostTimer;
    private readonly SynchronizationContext _ui;
    private readonly SemaphoreSlim _configGate = new(1, 1);
    private readonly Dictionary<string, Image> _photoCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _lifetime = new();
    private string _theme = "starlight", _resizeEdge = "", _photoDir = "";
    private List<string> _photos = [];
    private Rectangle _dragStartWin, _resizeStartWin;
    private double _dpr = 1, _cardWidthCss = DefaultWidthCss, _cardHeightCss = DefaultHeightCss;
    private int _current, _configVersion;
    private bool _dragging, _resizing, _closed, _userHidden, _suppressed, _coreReady, _pageReady, _pickingFolder;
    private bool _refittingRegion, _savedPaused, _wasFullscreenSuppressed, _configDirty, _closing, _pagePaused;
    private int _session;

    public GalleryForm(string wwwRoot, string dataDir, CoreWebView2Environment env)
    {
        _wwwRoot = wwwRoot;
        _dataDir = dataDir;
        const string preferredGallery = @"F:\01_AI创作与素材库\角色图库\出图总库";
        _galleryDir = Directory.Exists(preferredGallery) ? preferredGallery : Path.Combine(dataDir, "gallery");
        _posFile = Path.Combine(dataDir, "gallery-pos.json");
        _configFile = Path.Combine(dataDir, "gallery-config.json");
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();
        Text = "MacDockGalleryCard";
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = false;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.Black;
        DoubleBuffered = true;
        try { Directory.CreateDirectory(_galleryDir); Directory.CreateDirectory(Path.Combine(_dataDir, "WebView2")); }
        catch (Exception ex) { Log.Warn("GALLERY std init failed: " + ex.Message); }
        LoadGallery(resetPhoto: false);
        _webView = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = Color.Transparent, TabStop = false };
        Controls.Add(_webView);
        _topMostTimer = new System.Windows.Forms.Timer { Interval = 400 };
        _topMostTimer.Tick += (_, _) => { };
        Shown += async (_, _) =>
        {
            try { await InitializeWebViewAsync(env, _lifetime.Token); }
            catch (Exception ex) { Log.Warn("GALLERY init failed: " + ex.Message); }
        };
        FormClosed += (_, _) => { _lifetime.Cancel(); _lifetime.Dispose(); _topMostTimer.Dispose(); _configGate.Dispose(); _photoCache.Clear(); };
    }

    public void ApplyTheme(string theme)
    {
        _theme = string.Equals(theme, "blackgold", StringComparison.OrdinalIgnoreCase) ? "blackgold" : "starlight";
        SendJson(new { type = "theme", theme = _theme });
    }

    public void SetFullscreenHidden(bool hidden)
    {
        if (hidden && !_suppressed && !_userHidden) { _wasFullscreenSuppressed = true; _ = SavePauseAsync(true); }
        _suppressed = hidden;
        ApplyVisibility();
        if (!hidden && _wasFullscreenSuppressed && !_userHidden && !_suppressed) { _wasFullscreenSuppressed = false; _ = SyncPausedFromPageAsync(_savedPaused); }
    }

    public void SetUserVisible(bool visible)
    {
        if (!visible) _ = SavePauseAsync(true);
        _userHidden = !visible;
        if (visible && !_suppressed) _wasFullscreenSuppressed = true;
        ApplyVisibility();
        if (visible && !_suppressed) _ = SyncPausedFromPageAsync(_savedPaused);
    }

    public void ResetToDefaultPosition()
    {
        if (_closed || IsDisposed || !IsHandleCreated) return;
        _dragging = _resizing = false; _resizeEdge = "";
        _cardWidthCss = DefaultWidthCss; _cardHeightCss = DefaultHeightCss;
        _dpr = Math.Max(0.1, Native.GetDpiForWindow(Handle) / 96.0);
        Bounds = ClampToScreen(DefaultRect(2805, 14));
        FitShadowRegion(); SendInit(); SavePosition();
        Log.Info($"GALLERY reset to default {Bounds}");
    }

    protected override async void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_closed)
        {
            _closed = true; _closing = true; _lifetime.Cancel(); _topMostTimer?.Stop();
            _dragging = _resizing = false;
            try { SavePosition(); } catch (Exception ex) { Log.Warn("GALLERY pos save failed: " + ex.Message); }
            try { await SavePauseAsync(false, force: true); } catch { }
            try { if (_configDirty && !_pickingFolder) SaveConfigFromLastPage(); } catch { }
        }
        base.OnFormClosing(e);
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        try
        {
            _dpr = Native.GetDpiForWindow(Handle) / 96.0;
            if (_dpr <= 0) _dpr = DeviceDpi / 96.0;
            TryLoadSavedPosition(out var saved);
            Bounds = ClampToScreen(DefaultRect(saved.X, saved.Y));
            Log.Info($"GALLERY window bounds={Bounds} dpr={_dpr:0.###}");
        }
        catch (Exception ex) { Log.Warn("GALLERY geometry: " + ex.Message); }
        try
        {
            var margins = new Native.MARGINS { cxLeftWidth = -1, cxRightWidth = -1, cyTopHeight = -1, cyBottomHeight = -1 };
            Native.DwmExtendFrameIntoClientArea(Handle, ref margins);
        }
        catch (Exception ex) { Log.Warn("GALLERY DwmExtendFrame failed: " + ex.Message); }
        FitShadowRegion();
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x00000080; // WS_EX_TOOLWINDOW: 从 Alt+Tab 隐藏
            return cp;
        }
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }

    private async Task InitializeWebViewAsync(CoreWebView2Environment env, CancellationToken token)
    {
        await _webView.EnsureCoreWebView2Async(env);
        if (_closed || IsDisposed || token.IsCancellationRequested) return;
        var core = _webView.CoreWebView2;
        _coreReady = true;
        _webView.DefaultBackgroundColor = Color.Transparent; _webView.AllowExternalDrop = false;
        var settings = core.Settings;
        settings.AreDefaultContextMenusEnabled = false; settings.AreDevToolsEnabled = false;
        settings.IsGeneralAutofillEnabled = false; settings.IsPasswordAutosaveEnabled = false;
        settings.IsStatusBarEnabled = false; settings.AreBrowserAcceleratorKeysEnabled = false;
        settings.IsZoomControlEnabled = false; settings.IsPinchZoomEnabled = false;
        settings.IsSwipeNavigationEnabled = false; settings.IsBuiltInErrorPageEnabled = true;
        settings.IsWebMessageEnabled = true;
        core.WebMessageReceived += OnWebMessageReceived;
        core.NavigationCompleted += (_, ev) =>
        {
            if (ev.IsSuccess) Log.Info("GALLERY READY");
            else Log.Warn($"GALLERY navigation failed status={ev.WebErrorStatus}");
        };
        core.SetVirtualHostNameToFolderMapping("macdock.local", _wwwRoot, CoreWebView2HostResourceAccessKind.Allow);
        try
        {
            Directory.CreateDirectory(_photoDir);
            core.SetVirtualHostNameToFolderMapping("gallery.local", _photoDir, CoreWebView2HostResourceAccessKind.Allow);
        }
        catch { }
        core.AddWebResourceRequestedFilter("https://macdock.local/gallery-image/*", CoreWebView2WebResourceContext.All);
        core.AddWebResourceRequestedFilter("https://macdock.local/gallery-clock", CoreWebView2WebResourceContext.All);
        core.AddWebResourceRequestedFilter("https://macdock.local/gallery-config/*", CoreWebView2WebResourceContext.All);
        core.WebResourceRequested += OnWebResourceRequested;
        core.Navigate("https://macdock.local/gallery.html");
    }

    private Rectangle DefaultRect(int x, int y)
    {
        double dpiScale = Math.Max(_dpr, DeviceDpi / 96.0);
        int w = (int)Math.Round((_cardWidthCss + 2 * ShadowPadCss) * dpiScale);
        int h = (int)Math.Round((_cardHeightCss + 2 * ShadowPadCss) * dpiScale);
        return new Rectangle(x, y, w, h);
    }

    private static Rectangle ClampToScreen(Rectangle r)
    {
        var screen = Screen.FromRectangle(r).WorkingArea;
        if (r.Width > screen.Width || r.Height > screen.Height) return r;
        return new Rectangle(Math.Max(screen.Left, Math.Min(screen.Right - r.Width, r.X)),
            Math.Max(screen.Top, Math.Min(screen.Bottom - r.Height, r.Y)), r.Width, r.Height);
    }

    private bool TryLoadSavedPosition(out Point p)
    {
        p = new Point(2830, 18);
        try
        {
            if (!File.Exists(_posFile)) return false;
            using var doc = JsonDocument.Parse(File.ReadAllText(_posFile));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (root.TryGetProperty("w", out var wEl) && wEl.TryGetDouble(out double wCss) && double.IsFinite(wCss))
                _cardWidthCss = Math.Clamp(wCss, MinWidthCss, MaxWidthCss);
            if (root.TryGetProperty("h", out var hEl) && hEl.TryGetDouble(out double hCss) && double.IsFinite(hCss))
                _cardHeightCss = Math.Clamp(hCss, MinHeightCss, MaxHeightCss);
            if (!TryNum(root, "x", out double x) || !TryNum(root, "y", out double y)) return false;
            p = new Point((int)Math.Round(x), (int)Math.Round(y));
            return true;
        }
        catch { return false; }
    }

    private void SavePosition()
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
            WriteTextAtomic(_posFile, JsonSerializer.Serialize(new
            {
                x = Left, y = Top, w = Math.Round(_cardWidthCss, 1), h = Math.Round(_cardHeightCss, 1),
                savedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            }, JsonOut));
        }
        catch (Exception ex) { Log.Warn("GALLERY pos save failed: " + ex.Message); }
    }

    private static void WriteTextAtomic(string file, string json)
    {
        string tmp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { File.WriteAllText(tmp, json, new UTF8Encoding(false)); File.Move(tmp, file, true); }
        finally { try { if (File.Exists(tmp)) File.Delete(tmp); } catch { } }
    }

    private void LoadGallery(bool resetPhoto)
    {
        string configured = _galleryDir;
        int interval = DefaultIntervalMs;
        try
        {
            if (File.Exists(_configFile))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(_configFile));
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    if (root.TryGetProperty("folder", out var folderEl) && folderEl.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(folderEl.GetString()))
                    {
                        try { configured = Path.GetFullPath(folderEl.GetString()!); } catch { }
                    }
                    if (root.TryGetProperty("intervalMs", out var msEl) && msEl.TryGetInt32(out int ms))
                        interval = Math.Max(1500, Math.Min(24 * 60 * 60 * 1000, ms));
                    if (root.TryGetProperty("paused", out var pausedEl) && pausedEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        _savedPaused = pausedEl.GetBoolean();
                }
            }
        }
        catch (Exception ex) { Log.Warn("GALLERY config load failed: " + ex.Message); }
        string previousDir = _photoDir;
        _photos = ScanPhotos(configured, out bool isFallback);
        _photoDir = configured;
        if (resetPhoto && (configured != previousDir || isFallback)) _current = 0;
        else if (_photos.Count > 0) _current = Math.Clamp(_current, 0, _photos.Count - 1);
        FitShadowRegion();
    }

    private List<string> ScanPhotos(string directory, out bool fallback)
    {
        string defaultImage = Path.Combine(_wwwRoot, "dragon-bg.jpg");
        var result = new List<string>();
        fallback = false;
        try
        {
            Directory.CreateDirectory(_galleryDir);
            if (Directory.Exists(directory))
            {
                var files = new List<(string Path, DateTime Mtime)>();
                foreach (var path in Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories))
                {
                    if (!PhotoExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)) continue;
                    try
                    {
                        var fi = new FileInfo(path);
                        if (fi.Length is > 0 and <= (long)MaxPhotoBytes)
                            files.Add((path, fi.LastWriteTimeUtc));
                    }
                    catch { }
                }
                foreach (var item in files.OrderByDescending(x => x.Mtime))
                {
                    string rel = Path.GetRelativePath(directory, item.Path);
                    string urlPath = string.Join("/", rel.Split(['\\', '/'], StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));
                    result.Add("https://gallery.local/" + urlPath);
                }
            }
        }
        catch (Exception ex) { Log.Warn("GALLERY scan failed: " + ex.Message); }
        if (result.Count == 0 && File.Exists(defaultImage)) { result.Add("https://macdock.local/dragon-bg.jpg"); fallback = true; }
        return result;
    }

    // 相册图片 URL 是不透明令牌；真正路径和文件大小都在宿主解析，不把磁盘路径暴露给页面。
    private static string ImageUri(string path) =>
        "gallery-image/" + Convert.ToBase64String(Encoding.UTF8.GetBytes(path)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private bool TryDecodePath(string url, out string path)
    {
        path = "";
        const string hostPrefix = "https://macdock.local/";
        if (url.StartsWith(hostPrefix, StringComparison.OrdinalIgnoreCase))
            url = url[hostPrefix.Length..];
        const string stem = "gallery-image/";
        if (!url.StartsWith(stem, StringComparison.Ordinal)) return false;
        try
        {
            string encoded = url[stem.Length..].Split('?', 2)[0].Replace('-', '+').Replace('_', '/');
            encoded += new string('=', (4 - encoded.Length % 4) % 4);
            path = Path.GetFullPath(Encoding.UTF8.GetString(Convert.FromBase64String(encoded)));
            return PhotoExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase)
                && _photos.Contains(ImageUri(path), StringComparer.Ordinal);
        }
        catch { return false; }
    }

    private void OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        try
        {
            string url = e.Request.Uri;
            if (url.StartsWith("https://macdock.local/gallery-config/", StringComparison.OrdinalIgnoreCase))
            {
                int version = _configVersion, session = _session;
                string request = url;
                _ui.Post(async _ =>
                {
                    if (session != _session || version != _configVersion || _closed || _pickingFolder) return;
                    await WriteConfigFromPageAsync(request);
                }, null);
                return;
            }
            bool clockRequest = url.StartsWith("https://macdock.local/gallery-clock", StringComparison.OrdinalIgnoreCase);
            string photoPath = "";
            if (!clockRequest && !TryDecodePath(url, out photoPath)) return;
            byte[] bytes;
            string mime;
            if (clockRequest)
            {
                bytes = Encoding.UTF8.GetBytes(DateTimeOffset.UtcNow.ToString("O")); mime = "text/plain; charset=utf-8";
            }
            else if (DecodePhoto(photoPath) is Image image && ImageBytes(image) is byte[] photoBytes)
            {
                bytes = photoBytes; mime = PhotoMime(Path.GetExtension(photoPath));
            }
            else return;
            e.Response = _webView.CoreWebView2.Environment.CreateWebResourceResponse(new MemoryStream(bytes, writable: false), 200, "OK",
                $"Content-Type: {mime}\nCache-Control: no-store");
        }
        catch (Exception ex) { Log.Warn("GALLERY photo response failed: " + ex.Message); }
    }

    private Image? DecodePhoto(string path)
    {
        if (_photoCache.TryGetValue(path, out var cached)) return cached;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxPhotoBytes) return null;
            byte[] bytes = File.ReadAllBytes(path);
            using var raw = new MemoryStream(bytes, writable: false);
            using var source = Image.FromStream(raw, useEmbeddedColorManagement: false, validateImageData: true);
            var image = new Bitmap(source.Width, source.Height);
            try
            {
                using var g = Graphics.FromImage(image);
                g.Clear(Color.FromArgb(10, 17, 39)); g.DrawImageUnscaled(source, 0, 0);
                image.Tag = bytes;
            }
            catch { image.Dispose(); throw; }
            if (_photoCache.Count > 8) _photoCache.Remove(_photoCache.Keys.First());
            _photoCache[path] = image;
            return image;
        }
        catch { return null; }
    }

    private static byte[]? ImageBytes(Image image) => image.Tag as byte[];
    private static string PhotoMime(string ext) => ext.ToLowerInvariant() switch { ".png" => "image/png", ".webp" => "image/webp", _ => "image/jpeg" };

    private void SendInit()
    {
        bool ready = _coreReady && !_closed && !IsDisposed;
        if (!ready) return;
        string displayFolder = _photoDir.Length > 0 ? Path.GetFileName(_photoDir.TrimEnd('\\', '/')) : "出图总库";
        if (string.IsNullOrWhiteSpace(displayFolder)) displayFolder = "出图总库";
        SendJson(new
        {
            type = "gallery-init", width = _cardWidthCss, height = _cardHeightCss, padding = ShadowPadCss, switching = _pickingFolder,
            radius = RadiusCss, theme = _theme, interval = DefaultIntervalMs, current = _photos, folderName = displayFolder,
            index = _current, paused = _pagePaused || _userHidden || _suppressed || _wasFullscreenSuppressed, session = _session,
        });
    }

    private void OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_closed || IsDisposed) return;
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return;
            string type = root.TryGetProperty("type", out var tp) ? (tp.GetString() ?? "") : "";
            switch (type)
            {
                case "gallery-ready": _pageReady = true; SendInit(); break;
                case "gallery-drag-start": _dragging = true; _dragStartWin = Bounds; break;
                case "gallery-drag-move":
                    if (_dragging && TryNum(root, "dx", out double dx) && TryNum(root, "dy", out double dy) && !_refittingRegion)
                        Bounds = ClampToScreen(new Rectangle(_dragStartWin.X + (int)Math.Round(dx), _dragStartWin.Y + (int)Math.Round(dy), _dragStartWin.Width, _dragStartWin.Height));
                    break;
                case "gallery-drag-end": if (_dragging) { _dragging = false; SavePosition(); } break;
                case "gallery-resize-start":
                    _resizeEdge = root.TryGetProperty("edge", out var edgeEl) ? edgeEl.GetString() ?? "" : "";
                    if (IsValidResizeEdge(_resizeEdge)) { _resizing = true; _resizeStartWin = Bounds; FitShadowRegion(); }
                    break;
                case "gallery-resize-move":
                    if (_resizing && TryNum(root, "dx", out double rdx) && TryNum(root, "dy", out double rdy)) ResizeMove(rdx, rdy);
                    break;
                case "gallery-resize-layout": if (!_dragging && !_resizing) FitShadowRegion(); break;
                case "gallery-resize-end":
                    if (_resizing) { _resizing = false; _resizeEdge = ""; SavePosition(); FitShadowRegion(); }
                    break;
                case "gallery-reset": if (!_dragging && !_resizing) ResetToDefaultPosition(); break;
                case "gallery-pause":
                    if (root.TryGetProperty("paused", out var pausedEl) && pausedEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    {
                        _pagePaused = pausedEl.GetBoolean(); _savedPaused = _pagePaused; _ = SavePauseAsync(_pagePaused);
                    }
                    break;
                case "gallery-config":
                    if (root.TryGetProperty("paused", out var stateEl) && stateEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                        _savedPaused = stateEl.GetBoolean() || _userHidden || _suppressed || _wasFullscreenSuppressed;
                    SendJson(new { type = "gallery-config", paused = _savedPaused, session = _session });
                    break;
                case "gallery-open-folder": OpenFolder(); break;
                case "gallery-pick-folder": _ = PickFolderAsync(); break;
            }
        }
        catch (Exception ex) { Log.Warn("GALLERY message failed: " + ex.Message); }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (!_closed && !_dragging && !_resizing) FitShadowRegion();
    }

    // 阴影留白在圆角窗裁切之外；不加 WS_EX_NOACTIVATE，否则选择文件夹对话框拿不到焦点。
    private void FitShadowRegion()
    {
        if (_closed || IsDisposed || !IsHandleCreated) return;
        int w = ClientSize.Width, h = ClientSize.Height;
        if (w <= 2 || h <= 2) return;
        int k = (int)Math.Round(RadiusCss * Math.Max(0.1, _dpr));
        IntPtr rgn = Native.CreateRoundRectRgn(0, 0, w + 1, h + 1, k * 2, k * 2);
        if (rgn != IntPtr.Zero && Native.SetWindowRgn(Handle, rgn, true) == 0) Native.DeleteObject(rgn);
    }

    private void ResizeMove(double dx, double dy)
    {
        if (!_resizing || !IsValidResizeEdge(_resizeEdge) || _dpr <= 0) return;
        double s = _dpr;
        int minW = (int)Math.Round((MinWidthCss + 2 * ShadowPadCss) * s), maxW = (int)Math.Round((MaxWidthCss + 2 * ShadowPadCss) * s);
        int minH = (int)Math.Round((MinHeightCss + 2 * ShadowPadCss) * s), maxH = (int)Math.Round((MaxHeightCss + 2 * ShadowPadCss) * s);
        var screen = Screen.FromRectangle(_resizeStartWin).WorkingArea;
        int l = _resizeStartWin.Left, t = _resizeStartWin.Top, r = _resizeStartWin.Right, b = _resizeStartWin.Bottom;
        if (_resizeEdge.Contains('e')) r = Math.Clamp(r + (int)Math.Round(dx), l + minW, Math.Min(l + maxW, Math.Max(r, screen.Right)));
        if (_resizeEdge.Contains('w')) l = Math.Clamp(l + (int)Math.Round(dx), Math.Max(r - maxW, Math.Min(l, screen.Left)), r - minW);
        if (_resizeEdge.Contains('s')) b = Math.Clamp(b + (int)Math.Round(dy), t + minH, Math.Min(t + maxH, Math.Max(b, screen.Bottom)));
        if (_resizeEdge.Contains('n')) t = Math.Clamp(t + (int)Math.Round(dy), Math.Max(b - maxH, Math.Min(t, screen.Top)), b - minH);
        var next = new Rectangle(l, t, r - l, b - t); Bounds = next;
        _cardWidthCss = Math.Clamp(next.Width / s - 2 * ShadowPadCss, MinWidthCss, MaxWidthCss);
        _cardHeightCss = Math.Clamp(next.Height / s - 2 * ShadowPadCss, MinHeightCss, MaxHeightCss);
        FitShadowRegion(); SendInit();
    }

    private static bool IsValidResizeEdge(string edge) => edge is "n" or "s" or "e" or "w" or "ne" or "nw" or "se" or "sw";

    private async Task PickFolderAsync()
    {
        if (_pickingFolder || _closed || IsDisposed) return;
        _pickingFolder = true;
        var old = Bounds;
        bool picked = false;
        try
        {
            Native.GetCursorPos(out var pt);
            try
            {
                Bounds = ClampToScreen(DefaultRect(16384, 16384));
                Show(); Activate();
                using var dialog = new FolderBrowserDialog
                {
                    Description = "选择作为桌面画廊的图片文件夹",
                    InitialDirectory = Directory.Exists(_photoDir) ? _photoDir : _galleryDir,
                    UseDescriptionForTitle = true, ShowNewFolderButton = false,
                };
                if (dialog.ShowDialog(this) != DialogResult.OK || string.IsNullOrWhiteSpace(dialog.SelectedPath)) return;
                string selected = Path.GetFullPath(dialog.SelectedPath);
                await _configGate.WaitAsync(_lifetime.Token);
                try
                {
                    if (_closed || IsDisposed) return;
                    _photoDir = selected; _current = 0; _savedPaused = false; _pagePaused = false;
                    SaveConfig();
                    try { _webView.CoreWebView2?.SetVirtualHostNameToFolderMapping("gallery.local", _photoDir, CoreWebView2HostResourceAccessKind.Allow); } catch { }
                    LoadGallery(resetPhoto: true);
                    picked = true;
                    _session++;
                }
                finally { _configGate.Release(); }
            }
            finally { Native.SetCursorPos(pt.X, pt.Y); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Log.Warn("GALLERY picker failed: " + ex.Message); }
        finally { _pickingFolder = false; }
        if (_closed || IsDisposed || !IsHandleCreated) return;
        Bounds = ClampToScreen(old);
        FitShadowRegion();
        if (picked) SendInit();
    }

    private void OpenFolder()
    {
        try
        {
            if (!Directory.Exists(_photoDir)) { Directory.CreateDirectory(_galleryDir); if (_photoDir != _galleryDir) Directory.CreateDirectory(_photoDir); return; }
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe", _photoDir) { UseShellExecute = true });
        }
        catch (Exception ex) { Log.Warn("GALLERY open folder failed: " + ex.Message); }
    }

    private async Task<bool> ReadPagePausedAsync()
    {
        if (!_coreReady || !_pageReady || _closed || IsDisposed) return false;
        try
        {
            using var doc = JsonDocument.Parse(await _webView.ExecuteScriptAsync("window.macDockGalleryPaused()"));
            if (doc.RootElement.ValueKind == JsonValueKind.String && bool.TryParse(doc.RootElement.GetString(), out bool v)) return v;
            if (doc.RootElement.ValueKind is JsonValueKind.True or JsonValueKind.False) return doc.RootElement.GetBoolean();
        }
        catch { }
        return false;
    }

    private Task SyncPausedFromPageAsync(bool forcePause)
    {
        if (_closed || IsDisposed || _userHidden || _suppressed) return Task.CompletedTask;
        return SyncPausedAsync(forcePause);
    }

    private async Task SyncPausedAsync(bool forcePause)
    {
        if (_closed || IsDisposed) return;
        bool pause = forcePause || await ReadPagePausedAsync();
        _savedPaused = pause;
        if (!_closed && !_userHidden && !_suppressed) SendJson(new { type = "gallery-paused", paused = pause });
        if (!_closed && _configVersion > 0) await SavePauseAsync(pause);
    }

    private async Task WriteConfigFromPageAsync(string request)
    {
        try
        {
            byte[] bytes = Convert.FromBase64String(request["https://macdock.local/gallery-config/".Length..].Split('?', 2)[0]);
            using var doc = JsonDocument.Parse(bytes);
            var root = doc.RootElement;
            if (!TryNum(root, "intervalMs", out double ms) || ms < 1500 || ms > 86_400_000
                || !root.TryGetProperty("paused", out var pausedEl) || pausedEl.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                || !root.TryGetProperty("folder", out var folderEl) || folderEl.GetString() != _photoDir) return;
            _savedPaused = pausedEl.GetBoolean();
            if (File.Exists(_configFile)) File.Copy(_configFile, _configFile + ".bak", true);
            WriteTextAtomic(_configFile, JsonSerializer.Serialize(new
            {
                folder = _photoDir, folderName = _photoDir.Length > 0 ? Path.GetFileName(_photoDir) : "", intervalMs = (int)ms, paused = _savedPaused,
            }, JsonOut));
        }
        catch (Exception ex) { Log.Warn("GALLERY config save failed: " + ex.Message); }
    }

    private void SaveConfig()
    {
        if (File.Exists(_configFile)) File.Copy(_configFile, _configFile + ".bak", true);
        WriteTextAtomic(_configFile, JsonSerializer.Serialize(new
        {
            folder = _photoDir, folderName = _photoDir.Length > 0 ? Path.GetFileName(_photoDir) : "", intervalMs = DefaultIntervalMs, paused = _savedPaused,
        }, JsonOut));
    }

    private async Task SavePauseAsync(bool paused, bool force = false)
    {
        if (_pickingFolder) return;
        await _configGate.WaitAsync();
        try
        {
            if (_closing && !force) return;
            if (File.Exists(_configFile)) File.Copy(_configFile, _configFile + ".bak", true);
            WriteTextAtomic(_configFile, JsonSerializer.Serialize(new
            {
                folder = _photoDir, folderName = _photoDir.Length > 0 ? Path.GetFileName(_photoDir) : "", intervalMs = DefaultIntervalMs, paused,
            }, JsonOut));
            _configDirty = true;
        }
        catch (Exception ex) { Log.Warn("GALLERY config save failed: " + ex.Message); }
        finally { _configGate.Release(); }
    }

    private void SaveConfigFromLastPage()
    {
        if (File.Exists(_configFile)) File.Copy(_configFile, _configFile + ".bak", true);
        WriteTextAtomic(_configFile, JsonSerializer.Serialize(new
        {
            folder = _photoDir, folderName = _photoDir.Length > 0 ? Path.GetFileName(_photoDir) : "", intervalMs = DefaultIntervalMs, paused = _savedPaused,
        }, JsonOut));
    }

    private void ApplyVisibility()
    {
        if (_closed || IsDisposed) return;
        if (_userHidden || _suppressed) { if (Visible) Hide(); }
        else if (!Visible) { Show(); SendInit(); }
    }

    private void SendJson(object payload)
    {
        if (!_coreReady || _closed || IsDisposed) return;
        try { _webView.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(payload, JsonOut)); } catch { }
    }

    private static bool TryNum(JsonElement el, string name, out double value)
    {
        value = 0;
        return el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out value) && double.IsFinite(value);
    }
}
