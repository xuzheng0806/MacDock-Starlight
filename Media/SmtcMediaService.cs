using System.Diagnostics;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace MacDock.Media;

public sealed class MediaSnapshot
{
    public bool HasSession { get; init; }
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Album { get; init; } = "";
    public string AppId { get; init; } = "";
    public bool IsPlaying { get; init; }
    public string Status { get; init; } = "";
    public double PositionMs { get; init; }
    public double DurationMs { get; init; }
    public string? ArtworkDataUrl { get; init; }
    public DateTime UpdatedAt { get; init; }
}

/// <summary>
/// SMTC bridge with one WinRT pump. Only the three control methods send media commands.
/// Start/Stop pause and resume the pump without reacquiring sessions.
/// </summary>
public sealed class SmtcMediaService : IDisposable
{
    private const int MaxArtworkBytes = 2 * 1024 * 1024;
    private readonly object gate = new();
    private readonly SemaphoreSlim wake = new(0);
    private readonly Stopwatch clock = Stopwatch.StartNew();
    private readonly string preferApp;
    private volatile MediaSnapshot current = new();
    private GlobalSystemMediaTransportControlsSessionManager? manager;
    private GlobalSystemMediaTransportControlsSession? source;
    private volatile bool available, disposed, watching, wantWatch;
    private long nextPoll, lifetime;
    private string? thumbnail;

    /// <param name="preferApp">
    /// 优先绑定的媒体来源关键词（默认 "cloudmusic"：网易云音乐）。匹配规则：会话的 SourceAppUserModelId
    /// (或 SourceAppDisplayName) 含该关键词（忽略大小写）。preferApp 非空时：只要该应用有会话就锁定它，
    /// 不被浏览器视频抢走；该应用没有会话 → 返回空快照（待机态）。传 null/空串 → 回退到系统当前会话。
    /// </param>
    public SmtcMediaService(string? preferApp = "cloudmusic")
    {
        this.preferApp = (preferApp ?? "").Trim();
        var thread = new Thread(Pump) { IsBackground = true, Name = "MacDock SMTC" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
    }

    public MediaSnapshot Current => current;

    public bool IsAvailable => available && !disposed;

    public event Action<MediaSnapshot>? Changed;
    public event Action<string>? CommandFailed;

    public void Start()
    {
        lock (gate)
        {
            if (disposed) return;
            wantWatch = true;
            if (!available || watching) return;
            watching = true;
            nextPoll = clock.ElapsedMilliseconds;
        }
        Wake();
    }

    public void Stop()
    {
        lock (gate)
        {
            // An active reader publishes under gate and invokes Changed outside. No cancellation
            // is needed for Changed to stop; commands are allowed to finish when paused.
            wantWatch = false;
            if (!watching) return;
            watching = false;
        }
    }

    public Task<bool> PlayPauseAsync() => ControlAsync(SessionControl.PlayPause);
    public Task<bool> NextAsync() => ControlAsync(SessionControl.Next);
    public Task<bool> PreviousAsync() => ControlAsync(SessionControl.Previous);

    public void Dispose()
    {
        if (disposed) return;
        lock (gate)
        {
            disposed = true;
            watching = false;
            available = false;
        }
        lifetime++;
        Wake();
    }

    private async void Pump()
    {
        var generation = Volatile.Read(ref lifetime);
        try
        {
            manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            if (manager == null || disposed || generation != Volatile.Read(ref lifetime)) return;
            manager.SessionsChanged += SourceChanged;
            lock (gate)
            {
                available = true;
                if (wantWatch) { watching = true; nextPoll = clock.ElapsedMilliseconds; }
            }
            await RefreshAsync(true).ConfigureAwait(false);
            while (!disposed && generation == Volatile.Read(ref lifetime) && available)
            {
                await wake.WaitAsync(1000).ConfigureAwait(false);
                if (disposed || generation != Volatile.Read(ref lifetime)) break;
                var paused = false;
                lock (gate) paused = !watching || disposed;
                if (paused) continue;
                await RefreshAsync(false).ConfigureAwait(false);
            }
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("[SMTC] Pump: " + ex); }
        finally
        {
            available = false;
            try { if (manager != null) manager.SessionsChanged -= SourceChanged; } catch { }
            Unsubscribe();
            manager = null;
        }
    }

    private async Task RefreshAsync(bool initial)
    {
        lock (gate)
        {
            if (disposed || !available || (!initial && !watching)) return;
            if (!initial && clock.ElapsedMilliseconds < nextPoll) return;
            nextPoll = clock.ElapsedMilliseconds + 1000;
        }
        try { await ReadAsync().ConfigureAwait(false); }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("[SMTC] Refresh: " + ex); }
    }

    /// <summary>选择要显示的 SMTC 会话：优先绑定 preferApp（网易云 cloudmusic），否则回退系统当前会话。</summary>
    private GlobalSystemMediaTransportControlsSession? PickSession(GlobalSystemMediaTransportControlsSessionManager mgr)
    {
        if (preferApp.Length == 0) return mgr.GetCurrentSession();
        GlobalSystemMediaTransportControlsSession? best = null;
        int bestScore = -1;
        try
        {
            foreach (var s in mgr.GetSessions())
            {
                if (s == null) continue;
                string id = "";
                try { id = s.SourceAppUserModelId ?? ""; } catch { }
                bool match = id.Contains(preferApp, StringComparison.OrdinalIgnoreCase);
                if (!match) continue;
                int score = 1;
                try
                {
                    var st = s.GetPlaybackInfo().PlaybackStatus;
                    if (st == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing) score += 4;
                    else if (st == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused) score += 2;
                }
                catch { }
                if (score > bestScore) { bestScore = score; best = s; }
            }
        }
        catch { }
        // preferApp 指定且没有匹配会话 → null（待机），不显示浏览器视频等其他来源
        return best;
    }

    private async Task ReadAsync()
    {
        if (manager == null) return;
        var candidate = PickSession(manager);
        if (candidate == null)
        {
            thumbnail = null;
            Publish(new MediaSnapshot());
            return;
        }
        if (!ReferenceEquals(candidate, source))
        {
            Unsubscribe();
            candidate.MediaPropertiesChanged += CurrentMediaChanged;
            candidate.PlaybackInfoChanged += CurrentPlaybackChanged;
            candidate.TimelinePropertiesChanged += CurrentTimelineChanged;
            source = candidate;
        }
        var props = await candidate.TryGetMediaPropertiesAsync().AsTask().ConfigureAwait(false);
        var playback = candidate.GetPlaybackInfo();
        var timeline = candidate.GetTimelineProperties();
        var status = playback.PlaybackStatus;
        var title = props.Title ?? "";
        var artist = props.Artist ?? "";
        if (status is GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
            or GlobalSystemMediaTransportControlsSessionPlaybackStatus.Paused)
        {
            MediaSnapshot previous = current;
            var sameIdentity = previous.Title == title && previous.Artist == artist;
            // Reuse the cached data URL across position/status-only changes for the same media.
            if (thumbnail == null && props.Thumbnail != null && (!sameIdentity || previous.ArtworkDataUrl == null))
                thumbnail = await ReadArtworkAsync(props.Thumbnail).ConfigureAwait(false);
            double durMs = Math.Max(0, (timeline.EndTime - timeline.StartTime).TotalMilliseconds);
            double posMs = Math.Max(0, (timeline.Position - timeline.StartTime).TotalMilliseconds);
            bool isPlaying = status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            if (isPlaying && timeline.LastUpdatedTime > DateTimeOffset.MinValue)
            {
                double delta = (DateTimeOffset.UtcNow - timeline.LastUpdatedTime).TotalMilliseconds;
                if (delta > 0 && delta < 3600_000) posMs += delta;
            }
            if (durMs > 0 && posMs > durMs) posMs = durMs;
            Publish(new MediaSnapshot
            {
                HasSession = true, Title = title, Artist = artist, Album = props.AlbumTitle ?? "",
                AppId = candidate.SourceAppUserModelId ?? "",
                IsPlaying = isPlaying,
                Status = status.ToString(),
                PositionMs = posMs,
                DurationMs = durMs,
                ArtworkDataUrl = thumbnail ?? (sameIdentity ? previous.ArtworkDataUrl : null),
            });
        }
        else
        {
            var stopped = status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped
                || status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed;
            Publish(new MediaSnapshot
            {
                HasSession = true, Title = stopped ? "" : title, Artist = stopped ? "" : artist,
                Album = stopped ? "" : props.AlbumTitle ?? "",
                AppId = stopped ? "" : candidate.SourceAppUserModelId ?? "", Status = stopped ? "" : status.ToString(),
            });
        }
    }

    private async Task<string?> ReadArtworkAsync(IRandomAccessStreamReference reference)
    {
        byte[]? bytes = null;
        try
        {
            using var stream = await reference.OpenReadAsync().AsTask().ConfigureAwait(false);
            if (stream.Size == 0 || stream.Size > MaxArtworkBytes) return null;
            using var memory = new MemoryStream((int)stream.Size);
            using var reader = new DataReader(stream.GetInputStreamAt(0));
            var buffer = new byte[64 * 1024];
            while (memory.Length < (long)stream.Size)
            {
                var remaining = stream.Size - (ulong)memory.Length;
                var budget = remaining > (ulong)buffer.Length ? (uint)buffer.Length : (uint)remaining;
                var loaded = await reader.LoadAsync(budget).AsTask().ConfigureAwait(false);
                if (loaded == 0) break;
                bytes = new byte[loaded];
                reader.ReadBytes(bytes);
                memory.Write(bytes, 0, bytes.Length);
            }
            bytes = memory.ToArray();
        }
        catch (Exception ex) { System.Diagnostics.Debug.WriteLine("[SMTC] Artwork: " + ex); return null; }
        if (bytes == null) return null;
        return await Task.Run(() => EncodeArtwork(bytes)).ConfigureAwait(false);
    }

    private static string? EncodeArtwork(byte[] bytes)
    {
        if (bytes.Length < 12) return null;
        string mime;
        if (bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) mime = "image/jpeg";
        else if (bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
            && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A) mime = "image/png";
        else if (bytes[0] == 'R' && bytes[1] == 'I' && bytes[2] == 'F' && bytes[3] == 'F'
            && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P') mime = "image/webp";
        else return null;
        try
        {
            using var check = System.Drawing.Image.FromStream(new MemoryStream(bytes, false), false, true);
            if (check.Width <= 0 || check.Height <= 0) return null;
        }
        catch { return null; }
        return $"data:{mime};base64,{Convert.ToBase64String(bytes)}";
    }

    private void Publish(MediaSnapshot snapshot)
    {
        lock (gate)
        {
            if (!watching || disposed || SameMetadata(current, snapshot)) return;
            current = new MediaSnapshot
            {
                HasSession = snapshot.HasSession, Title = snapshot.Title, Artist = snapshot.Artist,
                Album = snapshot.Album, AppId = snapshot.AppId, IsPlaying = snapshot.IsPlaying, Status = snapshot.Status,
                PositionMs = snapshot.PositionMs, DurationMs = snapshot.DurationMs,
                ArtworkDataUrl = snapshot.ArtworkDataUrl, UpdatedAt = DateTime.UtcNow,
            };
            snapshot = current;
        }
        try { Changed?.Invoke(snapshot); } catch { }
    }

    private static bool SameMetadata(MediaSnapshot a, MediaSnapshot b) =>
        a.HasSession == b.HasSession && a.Title == b.Title && a.Artist == b.Artist &&
        a.Album == b.Album && a.AppId == b.AppId && a.IsPlaying == b.IsPlaying &&
        a.Status == b.Status && a.PositionMs.Equals(b.PositionMs) && a.DurationMs.Equals(b.DurationMs) &&
        a.ArtworkDataUrl == b.ArtworkDataUrl;

    private void SourceChanged(GlobalSystemMediaTransportControlsSessionManager sender, SessionsChangedEventArgs args) => Wake();

    private void CurrentMediaChanged(GlobalSystemMediaTransportControlsSession sender, MediaPropertiesChangedEventArgs args) => Wake();

    private void CurrentPlaybackChanged(GlobalSystemMediaTransportControlsSession sender, PlaybackInfoChangedEventArgs args) => Wake();

    private void CurrentTimelineChanged(GlobalSystemMediaTransportControlsSession sender, TimelinePropertiesChangedEventArgs args) => Wake();

    private void Unsubscribe()
    {
        if (source == null) return;
        try { source.MediaPropertiesChanged -= CurrentMediaChanged; } catch { }
        try { source.PlaybackInfoChanged -= CurrentPlaybackChanged; } catch { }
        try { source.TimelinePropertiesChanged -= CurrentTimelineChanged; } catch { }
        source = null;
    }

    private enum SessionControl { PlayPause, Next, Previous }

    private async Task<bool> ControlAsync(SessionControl request)
    {
        try
        {
            if (!IsAvailable || manager == null) return await RejectAsync("SMTC is not available.", false);
            var target = PickSession(manager);
            if (target == null) return await RejectAsync("No media session.", false);
            var pending = request switch
            {
                SessionControl.PlayPause => target.TryTogglePlayPauseAsync(),
                SessionControl.Next => target.TrySkipNextAsync(),
                SessionControl.Previous => target.TrySkipPreviousAsync(),
                _ => null,
            };
            if (pending == null) return false;
            var accepted = await pending.AsTask().WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            if (!accepted) await RejectAsync($"{request} was rejected by the media session.", true).ConfigureAwait(false);
            return accepted;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("[SMTC] Control: " + ex);
            return await RejectAsync("Media control failed: " + ex.Message, false).ConfigureAwait(false);
        }
    }

    private async Task<bool> RejectAsync(string reason, bool received)
    {
        // Event errors can unwrap on the calling context. Put both report and state mutation on
        // one worker so callers blocking a legacy UI thread cannot stall the read or the event.
        var waiting = new TaskCompletionSource<bool>();
        var action = new Action(() => { Report(reason); waiting.SetResult(received); });
        if (ThreadPool.QueueUserWorkItem(_ => action(), null))
            return await waiting.Task.ConfigureAwait(false);
        action();
        return received;
    }

    private void Report(string reason)
    {
        try { CommandFailed?.Invoke(reason); } catch { }
    }

    private void Wake()
    {
        if (disposed) return;
        wake.Release();
    }
}
