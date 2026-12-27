using System.Collections.Concurrent;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MacDock.Media;

internal sealed record LyricLine(double TimeMs, string Text);
internal sealed record NeteaseSearchItem(long SongId, string Title, string Artist, string Album, double DurationMs);
internal sealed record NeteaseTrackInfo(long SongId, string Title, string Artist, string Album, double DurationMs, string? CoverUrl, LyricLine[] Lyrics);

/// <summary>
/// 网易云歌曲元数据与 LRC 歌词拉取器：
/// 1) 优先读取本地 %LOCALAPPDATA%\NetEase\CloudMusic\webdata\file\playingList 获取精确 songId / 时长 / 封面；
/// 2) 本地未命中时通过公开搜索多候选打分（过滤伴奏/DJ/翻唱，带去括号降级重试）；
/// 3) 仅缓存成功结果，网络抖动或临时失败绝不永久缓存 null。
/// </summary>
internal static class NeteaseLyricService
{
    private static readonly HttpClient Http = CreateClient();
    private static readonly ConcurrentDictionary<string, NeteaseTrackInfo> InfoCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Regex TimeTag = new(@"\[(\d{1,2}):(\d{2})(?:[\.:](\d{1,3}))?\]", RegexOptions.Compiled);
    private static readonly Regex BracketNoise = new(@"[\(（【\[《][^\)）】\]》]*[\)）】\]》]", RegexOptions.Compiled);
    private static readonly string PlayingListPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NetEase", "CloudMusic", "webdata", "file", "playingList");

    private static DateTime _playingListMtime;
    private static List<LocalTrackEntry> _playingListCache = new();
    private static readonly object _plLock = new();

    private sealed record LocalTrackEntry(long Id, string Name, string Artist, string Album, double DurationMs, string? CoverUrl);

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
        c.DefaultRequestHeaders.TryAddWithoutValidation("Referer", "https://music.163.com/");
        return c;
    }

    public static async Task<NeteaseSearchItem[]> SearchSongsAsync(string query, int limit = 6)
    {
        string q = (query ?? "").Trim();
        if (q.Length == 0) return Array.Empty<NeteaseSearchItem>();
        try
        {
            string url = $"https://music.163.com/api/search/get/web?csrf_token=&type=1&limit={limit}&s={Uri.EscapeDataString(q)}";
            string json = await Http.GetStringAsync(url).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("result", out var result)) return Array.Empty<NeteaseSearchItem>();
            if (!result.TryGetProperty("songs", out var songs) || songs.ValueKind != JsonValueKind.Array) return Array.Empty<NeteaseSearchItem>();
            var list = new List<NeteaseSearchItem>();
            foreach (var s in songs.EnumerateArray())
            {
                if (!s.TryGetProperty("id", out var idEl) || !idEl.TryGetInt64(out long id) || id <= 0) continue;
                string name = s.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                string artist = JoinArtists(s);
                string album = s.TryGetProperty("album", out var alEl) && alEl.ValueKind == JsonValueKind.Object && alEl.TryGetProperty("name", out var aln) ? (aln.GetString() ?? "") : "";
                double dur = s.TryGetProperty("duration", out var dEl) && dEl.TryGetDouble(out double d) ? d : 0;
                list.Add(new NeteaseSearchItem(id, name, artist, album, dur));
            }
            return list.ToArray();
        }
        catch (Exception ex)
        {
            Log.Warn($"SEARCH failed for '{q}': {ex.Message}");
            return Array.Empty<NeteaseSearchItem>();
        }
    }

    public static async Task<LyricLine[]> GetLyricsAsync(string title, string artist)
    {
        var info = await GetTrackInfoAsync(title, artist).ConfigureAwait(false);
        return info?.Lyrics ?? Array.Empty<LyricLine>();
    }

    public static async Task<NeteaseTrackInfo?> GetTrackInfoAsync(string title, string artist)
    {
        string cleanTitle = (title ?? "").Trim();
        string cleanArtist = (artist ?? "").Trim();
        if (cleanTitle.Length == 0) return null;

        string key = cleanTitle + "|" + cleanArtist;
        if (InfoCache.TryGetValue(key, out var cached)) return cached;

        try
        {
            // 1) 优先从网易云本地 playingList 精确匹配 songId（100% 同版本，绝不错词）
            LocalTrackEntry? match = FindInLocalPlayingList(cleanTitle, cleanArtist);

            // 2) 本地未命中则走在线多候选打分搜索（支持去括号副标题降级）
            if (match == null)
                match = await SearchBestOnlineAsync(cleanTitle, cleanArtist).ConfigureAwait(false);

            if (match == null || match.Id <= 0)
                return null;

            string lyricUrl = $"https://music.163.com/api/song/lyric?id={match.Id}&lv=1&tv=0";
            var lyricTask = Http.GetStringAsync(lyricUrl);
            Task<string>? detailTask = string.IsNullOrEmpty(match.CoverUrl)
                ? Http.GetStringAsync($"https://music.163.com/api/song/detail/?id={match.Id}&ids=[{match.Id}]")
                : null;

            string lyricJson = await lyricTask.ConfigureAwait(false);
            string? coverUrl = match.CoverUrl;
            if (string.IsNullOrEmpty(coverUrl) && detailTask != null)
            {
                try { coverUrl = ExtractCoverFromDetail(await detailTask.ConfigureAwait(false)); } catch { }
            }
            if (!string.IsNullOrEmpty(coverUrl) && !coverUrl.Contains('?'))
                coverUrl += "?param=640y640";

            var lines = ParseLyricResponse(lyricJson);
            var info = new NeteaseTrackInfo(match.Id, match.Name, match.Artist, match.Album, match.DurationMs, coverUrl, lines);
            InfoCache[key] = info;
            return info;
        }
        catch (Exception ex)
        {
            Log.Warn($"LYRIC/META fetch failed for '{cleanTitle}': {ex.Message}");
            return null;
        }
    }

    private static LocalTrackEntry? FindInLocalPlayingList(string title, string artist)
    {
        try
        {
            if (!File.Exists(PlayingListPath)) return null;
            DateTime mtime = File.GetLastWriteTimeUtc(PlayingListPath);
            List<LocalTrackEntry> snapshot;
            lock (_plLock)
            {
                if (mtime != _playingListMtime || _playingListCache.Count == 0)
                {
                    _playingListCache = ParsePlayingListFile(PlayingListPath);
                    _playingListMtime = mtime;
                }
                snapshot = _playingListCache;
            }
            if (snapshot.Count == 0) return null;

            string nt = NormalizeKey(title);
            string na = NormalizeKey(artist);
            LocalTrackEntry? best = null;
            int bestScore = 0;

            foreach (var item in snapshot)
            {
                int score = ScoreCandidate(item.Name, item.Artist, nt, na);
                if (score > bestScore)
                {
                    bestScore = score;
                    best = item;
                }
            }
            return bestScore >= 60 ? best : null;
        }
        catch
        {
            return null;
        }
    }

    private static List<LocalTrackEntry> ParsePlayingListFile(string path)
    {
        var result = new List<LocalTrackEntry>();
        try
        {
            string raw;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (var sr = new StreamReader(fs))
                raw = sr.ReadToEnd();

            using var doc = JsonDocument.Parse(raw);
            if (!doc.RootElement.TryGetProperty("list", out var list) || list.ValueKind != JsonValueKind.Array)
                return result;

            foreach (var entry in list.EnumerateArray())
            {
                if (!entry.TryGetProperty("track", out var tr) || tr.ValueKind != JsonValueKind.Object) continue;
                long id = 0;
                if (tr.TryGetProperty("id", out var idEl))
                {
                    if (idEl.ValueKind == JsonValueKind.Number) idEl.TryGetInt64(out id);
                    else if (idEl.ValueKind == JsonValueKind.String) long.TryParse(idEl.GetString(), out id);
                }
                if (id <= 0) continue;

                string name = tr.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                string artist = JoinArtists(tr);
                string album = "";
                string? cover = null;
                if (tr.TryGetProperty("album", out var alEl) && alEl.ValueKind == JsonValueKind.Object)
                {
                    if (alEl.TryGetProperty("name", out var aln)) album = aln.GetString() ?? "";
                    if (alEl.TryGetProperty("picUrl", out var pEl)) cover = pEl.GetString();
                }
                double dur = tr.TryGetProperty("duration", out var dEl) && dEl.TryGetDouble(out double d) ? d : 0;
                result.Add(new LocalTrackEntry(id, name, artist, album, dur, cover));
            }
        }
        catch { }
        return result;
    }

    private static async Task<LocalTrackEntry?> SearchBestOnlineAsync(string title, string artist)
    {
        var queries = new List<string>();
        if (!string.IsNullOrEmpty(artist)) queries.Add($"{title} {artist}");
        queries.Add(title);
        string stripped = BracketNoise.Replace(title, " ").Trim();
        if (stripped.Length >= 2 && !stripped.Equals(title, StringComparison.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(artist)) queries.Add($"{stripped} {artist}");
            queries.Add(stripped);
        }

        string nt = NormalizeKey(title);
        string na = NormalizeKey(artist);
        LocalTrackEntry? best = null;
        int bestScore = int.MinValue;

        foreach (string q in queries.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                string searchUrl = "https://music.163.com/api/search/get/web?csrf_token=&type=1&limit=8&s=" + Uri.EscapeDataString(q);
                string json = await Http.GetStringAsync(searchUrl).ConfigureAwait(false);
                var candidates = ExtractSearchCandidates(json);
                foreach (var c in candidates)
                {
                    int score = ScoreCandidate(c.Name, c.Artist, nt, na);
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = c;
                    }
                }
                if (best != null && bestScore >= 75) break;
            }
            catch { }
        }
        return best;
    }

    private static List<LocalTrackEntry> ExtractSearchCandidates(string json)
    {
        var list = new List<LocalTrackEntry>();
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("result", out var result)) return list;
            if (!result.TryGetProperty("songs", out var songs) || songs.ValueKind != JsonValueKind.Array) return list;
            foreach (var s in songs.EnumerateArray())
            {
                if (!s.TryGetProperty("id", out var idEl) || !idEl.TryGetInt64(out long id) || id <= 0) continue;
                string name = s.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                string artist = JoinArtists(s);
                string album = "";
                string? cover = null;
                if (s.TryGetProperty("album", out var alEl) && alEl.ValueKind == JsonValueKind.Object)
                {
                    if (alEl.TryGetProperty("name", out var aln)) album = aln.GetString() ?? "";
                    if (alEl.TryGetProperty("picUrl", out var pEl)) cover = pEl.GetString();
                }
                double dur = s.TryGetProperty("duration", out var dEl) && dEl.TryGetDouble(out double d) ? d : 0;
                list.Add(new LocalTrackEntry(id, name, artist, album, dur, cover));
            }
        }
        catch { }
        return list;
    }

    private static int ScoreCandidate(string candName, string candArtist, string targetNormTitle, string targetNormArtist)
    {
        string cn = NormalizeKey(candName);
        string ca = NormalizeKey(candArtist);
        if (cn.Length == 0) return -100;

        int score = 0;
        if (cn == targetNormTitle) score += 70;
        else if (cn.StartsWith(targetNormTitle, StringComparison.Ordinal) || targetNormTitle.StartsWith(cn, StringComparison.Ordinal)) score += 55;
        else if (cn.Contains(targetNormTitle, StringComparison.Ordinal) || targetNormTitle.Contains(cn, StringComparison.Ordinal)) score += 40;

        if (targetNormArtist.Length > 0 && ca.Length > 0)
        {
            if (ca == targetNormArtist) score += 35;
            else if (ca.Contains(targetNormArtist, StringComparison.Ordinal) || targetNormArtist.Contains(ca, StringComparison.Ordinal)) score += 25;
            else
            {
                // 多歌手场景：任意一位歌手命中即加分
                var parts = targetNormArtist.Split(new[] { '/', ',', '&' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Any(p => p.Length >= 2 && ca.Contains(p, StringComparison.Ordinal))) score += 20;
            }
        }

        // 若目标歌名不含伴奏/DJ/翻唱，惩罚这些干扰版本
        string lowerName = candName.ToLowerInvariant();
        if (!targetNormTitle.Contains("伴奏") && (lowerName.Contains("伴奏") || lowerName.Contains("instrumental") || lowerName.Contains("off vocal")))
            score -= 45;
        if (!targetNormTitle.Contains("dj") && lowerName.Contains("dj"))
            score -= 25;
        if (!targetNormTitle.Contains("翻唱") && lowerName.Contains("翻唱"))
            score -= 25;

        return score;
    }

    private static string NormalizeKey(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var sb = new System.Text.StringBuilder(s.Length);
        foreach (char ch in s.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) || ch >= 0x4E00 && ch <= 0x9FFF)
                sb.Append(ch);
            else if (ch == '/' || ch == ',' || ch == '&')
                sb.Append('/');
        }
        return sb.ToString();
    }

    private static string JoinArtists(JsonElement song)
    {
        if (!song.TryGetProperty("artists", out var arEl) || arEl.ValueKind != JsonValueKind.Array) return "";
        var names = new List<string>();
        foreach (var a in arEl.EnumerateArray())
            if (a.TryGetProperty("name", out var an) && !string.IsNullOrEmpty(an.GetString()))
                names.Add(an.GetString()!);
        return string.Join(" / ", names);
    }

    private static string? ExtractCoverFromDetail(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("songs", out var songs) || songs.ValueKind != JsonValueKind.Array) return null;
            foreach (var s in songs.EnumerateArray())
            {
                if (s.TryGetProperty("album", out var al) && al.ValueKind == JsonValueKind.Object)
                {
                    if (al.TryGetProperty("picUrl", out var p) && p.ValueKind == JsonValueKind.String)
                    {
                        string url = p.GetString() ?? "";
                        if (url.Length > 0) return url;
                    }
                }
            }
        }
        catch { }
        return null;
    }

    private static LyricLine[] ParseLyricResponse(string json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("lrc", out var lrc)) return Array.Empty<LyricLine>();
            if (!lrc.TryGetProperty("lyric", out var textEl) || textEl.ValueKind != JsonValueKind.String) return Array.Empty<LyricLine>();
            string raw = textEl.GetString() ?? "";
            if (raw.Length == 0) return Array.Empty<LyricLine>();

            var list = new List<LyricLine>();
            foreach (string rawLine in raw.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.Length == 0) continue;
                var matches = TimeTag.Matches(line);
                if (matches.Count == 0) continue;

                string text = TimeTag.Replace(line, "").Trim();
                if (text.Length == 0) continue;

                foreach (Match m in matches)
                {
                    int min = int.Parse(m.Groups[1].Value);
                    int sec = int.Parse(m.Groups[2].Value);
                    int ms = 0;
                    if (m.Groups[3].Success)
                    {
                        string frac = m.Groups[3].Value.PadRight(3, '0').Substring(0, 3);
                        int.TryParse(frac, out ms);
                    }
                    double totalMs = (min * 60 + sec) * 1000.0 + ms;
                    list.Add(new LyricLine(totalMs, text));
                }
            }
            return list.OrderBy(l => l.TimeMs).ToArray();
        }
        catch { }
        return Array.Empty<LyricLine>();
    }
}
