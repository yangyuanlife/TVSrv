using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace TVSrv;

/// <summary>
/// TV 兼容版批量转码服务：扫描分类目录判定不兼容视频，后台队列逐个用 ffmpeg 转为
/// H.264 High@L4.1 / 8bit 4:2:0 / ≤1080p / ≤10 Mbps / AAC 的 MP4，产物写入分类下隐藏目录 .tvsrv-tv/，
/// 不污染媒体库扫描；Library 通过 GetOutputRelative 为 TV 端附带 tvUrl。
/// </summary>
public sealed partial class TranscodeService
{
    public const string OutputFolder = ".tvsrv-tv";
    public const double MaxBitrateMbps = 12.0;
    public const int MaxWidth = 1920;
    public const int MaxHeight = 1080;
    private const double MaxLevel = 4.2;

    private readonly Store _store;
    private readonly object _gate = new();
    private Dictionary<string, TranscodeItem> _items;
    private readonly ConcurrentQueue<string> _queue = new();
    private readonly HashSet<string> _queued = new(StringComparer.Ordinal);
    private Process? _currentProcess;
    private string? _currentKey;
    private bool _workerRunning;

    public static bool Available => CoverService.Available;
    public static string? Ffmpeg => CoverService.FindFfmpeg();

    public TranscodeService(Store store)
    {
        _store = store;
        _items = store.LoadTranscodes();
        // 重启后把上次未完成的任务复位，并清理残留临时文件
        foreach (var item in _items.Values)
        {
            if (item.Status is "queued" or "running")
            {
                item.Status = "pending";
                item.Progress = 0;
                item.Error = "";
            }
        }
        _store.SaveTranscodes(_items);
        try
        {
            foreach (var cat in _store.GetConfig().Categories)
            {
                var dir = Path.Combine(cat.Path, OutputFolder);
                if (!Directory.Exists(dir)) continue;
                foreach (var part in Directory.EnumerateFiles(dir, "*.part.mp4", SearchOption.AllDirectories))
                {
                    try { File.Delete(part); } catch { /* ignore */ }
                }
            }
        }
        catch { /* ignore */ }
    }

    // ---- 路径与关联 ----

    public static string KeyOf(string categoryId, string relativePath) =>
        categoryId + "/" + relativePath.Replace('\\', '/').Trim('/');

    public static string OutputRelOf(string relativePath)
    {
        var rel = relativePath.Replace('\\', '/').Trim('/');
        return OutputFolder + "/" + Path.ChangeExtension(rel, ".mp4");
    }

    /// <summary>Library.Scan 调用：仅当对应转码已完成且产物存在时返回分类内相对路径。</summary>
    public string? GetOutputRelative(string categoryId, string relativePath)
    {
        var key = KeyOf(categoryId, relativePath);
        lock (_gate)
        {
            if (!_items.TryGetValue(key, out var item) || item.Status != "done") return null;
        }
        var full = ResolveUnderCategory(categoryId, OutputRelOf(relativePath));
        return full != null && File.Exists(full) ? OutputRelOf(relativePath) : null;
    }

    private string? ResolveUnderCategory(string categoryId, string relativePath)
    {
        var cat = _store.GetConfig().Categories.FirstOrDefault(c => c.Id == categoryId);
        if (cat == null || !Directory.Exists(cat.Path)) return null;
        var root = Path.GetFullPath(cat.Path);
        var rel = relativePath.Replace('\\', '/').Trim('/');
        if (rel.Length == 0 || rel.Split('/').Any(p => p is "." or ".." || p.Contains(':'))) return null;
        var full = Path.GetFullPath(Path.Combine(root, rel));
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return full.StartsWith(prefix, cmp) ? full : null;
    }

    // ---- 探测与兼容性判定 ----

    public sealed record ProbeInfo(
        string Codec, string Profile, string PixFmt, string AudioCodec,
        double BitrateMbps, int Width, int Height, double DurationSec, List<string> AllAudioCodecs);

    [GeneratedRegex(@"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex DurationRegex();

    [GeneratedRegex(@"bitrate:\s*(\d+(?:\.\d+)?)\s*kb/s", RegexOptions.IgnoreCase)]
    private static partial Regex BitrateRegex();

    [GeneratedRegex(@"Stream\s+#\d+:\d+[^\n]*?:\s*(Video|Audio):\s*([^,\n]+)", RegexOptions.IgnoreCase)]
    private static partial Regex StreamRegex();

    [GeneratedRegex(@"\b(yuv[a-z0-9]*|rgb[a-z0-9]*|bgr[a-z0-9]*|gray[a-z0-9]*)\b", RegexOptions.IgnoreCase)]
    private static partial Regex PixFmtRegex();

    [GeneratedRegex(@"\b(?:L|level\s+)(\d{1,2})(?:\.(\d))?\b", RegexOptions.IgnoreCase)]
    private static partial Regex LevelRegex();

    public static ProbeInfo Probe(string ffmpeg, string videoPath)
    {
        var info = new ProbeInfo("", "", "", "", 0, 0, 0, 0, new List<string>());
        try
        {
            var psi = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true
            };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(videoPath);
            using var p = Process.Start(psi);
            if (p == null) return info;
            var errTask = p.StandardError.ReadToEndAsync();
            var outTask = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(20_000)) { try { p.Kill(true); } catch { } return info; }
            Task.WaitAll(errTask, outTask);
            var text = errTask.Result;

            var d = DurationRegex().Match(text);
            double duration = 0;
            if (d.Success)
                duration = int.Parse(d.Groups[1].Value, CultureInfo.InvariantCulture) * 3600.0
                         + int.Parse(d.Groups[2].Value, CultureInfo.InvariantCulture) * 60.0
                         + double.Parse(d.Groups[3].Value, CultureInfo.InvariantCulture);

            double overallKbps = 0;
            var bm = BitrateRegex().Match(text);
            if (bm.Success) overallKbps = double.Parse(bm.Groups[1].Value, CultureInfo.InvariantCulture);

            string codec = "", profile = "", pixFmt = "", audio = "";
            double videoKbps = 0;
            int width = 0, height = 0;
            var audios = new List<string>();

            foreach (Match m in StreamRegex().Matches(text))
            {
                var kind = m.Groups[1].Value;
                var rest = text[m.Index..];
                var eol = rest.IndexOf('\n');
                var line = eol > 0 ? rest[..eol] : rest;
                var desc = m.Groups[2].Value.Trim();
                var first = Regex.Split(desc, @"[\s\(]")[0].ToLowerInvariant();
                if (kind.Equals("Video", StringComparison.OrdinalIgnoreCase))
                {
                    codec = first;
                    var pm = Regex.Match(desc, @"\(([^)]+)\)");
                    profile = pm.Success ? pm.Groups[1].Value.Trim() : "";
                    var fm = PixFmtRegex().Match(line);
                    if (fm.Success) pixFmt = fm.Groups[1].Value.ToLowerInvariant();
                    var rm = Regex.Match(line, @"\b(\d{2,5})x(\d{2,5})\b");
                    if (rm.Success)
                    {
                        width = int.Parse(rm.Groups[1].Value, CultureInfo.InvariantCulture);
                        height = int.Parse(rm.Groups[2].Value, CultureInfo.InvariantCulture);
                    }
                    var vb = BitrateRegex().Match(line);
                    if (vb.Success) videoKbps = double.Parse(vb.Groups[1].Value, CultureInfo.InvariantCulture);
                    var lm = LevelRegex().Match(line);
                    if (lm.Success)
                    {
                        var major = int.Parse(lm.Groups[1].Value, CultureInfo.InvariantCulture);
                        var minor = lm.Groups[2].Success ? int.Parse(lm.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
                        var level = major >= 10 ? major / 10.0 : major + minor / 10.0;
                        if (level > 0) profile = string.IsNullOrEmpty(profile) ? $"L{level:0.0}" : $"{profile} L{level:0.0}";
                    }
                }
                else if (kind.Equals("Audio", StringComparison.OrdinalIgnoreCase))
                {
                    if (audios.Count == 0) audio = first;
                    audios.Add(first);
                }
            }

            var kbps = overallKbps > 0 ? overallKbps : videoKbps;
            if (kbps <= 0 && duration > 1)
            {
                try { kbps = new FileInfo(videoPath).Length * 8.0 / duration / 1000.0; }
                catch { /* ignore */ }
            }
            double mbps = Math.Round(kbps / 1000.0, 2);
            return new ProbeInfo(codec, profile, pixFmt, audio, mbps, width, height, duration, audios);
        }
        catch { return info; }
    }

    /// <summary>返回不兼容原因；空列表表示电视可直接硬解播放，不必转码。</summary>
    public static List<string> CompatibilityReasons(ProbeInfo p)
    {
        var reasons = new List<string>();
        if (string.IsNullOrWhiteSpace(p.Codec))
        {
            reasons.Add("无法识别视频编码");
            return reasons;
        }
        if (p.Codec != "h264")
            reasons.Add($"视频编码 {p.Codec.ToUpperInvariant()}（非 H.264）");
        else
        {
            var lm = Regex.Match(p.Profile, @"L(\d+\.\d+)");
            if (lm.Success && double.Parse(lm.Groups[1].Value, CultureInfo.InvariantCulture) > MaxLevel)
                reasons.Add($"H.264 Level {lm.Groups[1].Value} 超 {MaxLevel:0.0}");
            if (p.Profile.Contains("High 10", StringComparison.OrdinalIgnoreCase) ||
                p.Profile.Contains("4:4:4", StringComparison.OrdinalIgnoreCase))
                reasons.Add($"编码规格 {p.Profile}");
        }
        if (!string.IsNullOrWhiteSpace(p.PixFmt) &&
            p.PixFmt != "yuv420p" && p.PixFmt != "yuvj420p")
            reasons.Add($"像素格式 {p.PixFmt}（非 8bit 4:2:0）");
        if (p.Width > MaxWidth || p.Height > MaxHeight)
            reasons.Add($"分辨率 {p.Width}×{p.Height} 超 1080p");
        if (p.BitrateMbps > MaxBitrateMbps)
            reasons.Add($"码率 {p.BitrateMbps:0.0} Mbps 超 {MaxBitrateMbps:0.0} Mbps");
        if (!string.IsNullOrWhiteSpace(p.AudioCodec) &&
            p.AudioCodec is not ("aac" or "ac3" or "eac3" or "mp3"))
            reasons.Add($"音轨 {p.AudioCodec.ToUpperInvariant()}（电视不兼容）");
        return reasons;
    }

    // ---- 全库扫描 ----

    public object Scan()
    {
        var ffmpeg = Ffmpeg ?? throw new InvalidOperationException(
            "服务端未找到 ffmpeg，无法扫描或转码，请使用含 tools/ffmpeg 的最新发布包");
        var fresh = new Dictionary<string, TranscodeItem>(StringComparer.Ordinal);
        var cats = _store.GetConfig().Categories;

        foreach (var cat in cats)
        {
            if (!Directory.Exists(cat.Path)) continue;
            var root = Path.GetFullPath(cat.Path);
            foreach (var full in LibraryService.WalkVideoFiles(root))
            {
                var rel = Path.GetRelativePath(root, full).Replace('\\', '/');
                if (rel.Split('/').Contains(OutputFolder)) continue;
                var key = KeyOf(cat.Id, rel);
                var probe = Probe(ffmpeg, full);
                var reasons = CompatibilityReasons(probe);
                long mtime = 0, size = 0;
                try
                {
                    var fi = new FileInfo(full);
                    mtime = new DateTimeOffset(fi.LastWriteTimeUtc).ToUnixTimeMilliseconds();
                    size = fi.Length;
                }
                catch { /* ignore */ }

                lock (_gate)
                {
                    _items.TryGetValue(key, out var old);
                    var outRel = OutputRelOf(rel);
                    var outFull = ResolveUnderCategory(cat.Id, outRel);
                    var outputExists = outFull != null && File.Exists(outFull);
                    var unchanged = old != null && old.SourceMtime == mtime && old.SourceBytes == size;

                    if (reasons.Count == 0)
                    {
                        if (old == null || !outputExists || !unchanged) continue;
                        // 之前转过现在源文件变了，交由下方重新判定
                        if (old.Status != "done") continue;
                    }

                    var item = old != null && unchanged
                        ? old
                        : new TranscodeItem { Key = key, CategoryId = cat.Id, CategoryName = cat.Name, RelativePath = rel };
                    item.CategoryName = cat.Name;
                    item.OutputRelativePath = outRel;
                    item.Reasons = reasons;
                    item.Codec = probe.Codec;
                    item.PixFmt = probe.PixFmt;
                    item.AudioCodec = probe.AudioCodec;
                    item.BitrateMbps = probe.BitrateMbps;
                    item.Width = probe.Width;
                    item.Height = probe.Height;
                    item.DurationSec = probe.DurationSec;
                    item.SourceBytes = size;
                    item.SourceMtime = mtime;
                    if (outputExists && unchanged && old?.Status == "done")
                    {
                        item.Status = "done";
                        item.Progress = 100;
                        try { item.OutputBytes = new FileInfo(outFull!).Length; } catch { }
                    }
                    else if (item.Status is not ("queued" or "running"))
                    {
                        item.Status = "pending";
                        item.Progress = 0;
                        item.Error = "";
                        item.OutputBytes = 0;
                    }
                    fresh[key] = item;
                }
            }
        }

        lock (_gate)
        {
            // 清理源文件已不存在的条目
            foreach (var key in _items.Keys)
                if (!fresh.ContainsKey(key) && key != _currentKey && !_queued.Contains(key))
                    DeleteOutput(_items[key]);
            _items = fresh;
            _store.SaveTranscodes(_items);
        }
        return State();
    }

    private void DeleteOutput(TranscodeItem item)
    {
        var full = ResolveUnderCategory(item.CategoryId, item.OutputRelativePath);
        if (full == null) return;
        try { if (File.Exists(full)) File.Delete(full); } catch { /* ignore */ }
    }

    // ---- 队列与进度 ----

    public object State()
    {
        lock (_gate)
        {
            var list = _items.Values.OrderBy(x => x.Status switch
            {
                "running" => 0, "queued" => 1, "failed" => 2, "pending" => 3, _ => 4
            }).ThenBy(x => x.CategoryName, StringComparer.CurrentCulture)
              .ThenBy(x => x.RelativePath, StringComparer.CurrentCulture).ToList();
            return new
            {
                ffmpeg = Available,
                maxBitrateMbps = MaxBitrateMbps,
                maxWidth = MaxWidth,
                maxHeight = MaxHeight,
                total = list.Count,
                pending = list.Count(x => x.Status == "pending"),
                queued = list.Count(x => x.Status == "queued"),
                running = list.Count(x => x.Status == "running"),
                done = list.Count(x => x.Status == "done"),
                failed = list.Count(x => x.Status == "failed"),
                items = list
            };
        }
    }

    public object Enqueue(IEnumerable<string> keys)
    {
        var added = 0;
        lock (_gate)
        {
            foreach (var key in keys)
            {
                if (!_items.TryGetValue(key, out var item)) continue;
                if (item.Status is "queued" or "running" or "done") continue;
                item.Status = "queued";
                item.Progress = 0;
                item.Error = "";
                item.UpdatedAt = DateTime.UtcNow;
                if (_queued.Add(key)) _queue.Enqueue(key);
                added++;
            }
            _store.SaveTranscodes(_items);
        }
        if (added > 0) StartWorker();
        return new { queued = added, state = State() };
    }

    public object Remove(string key, bool deleteFile = true)
    {
        Cancel(key);
        lock (_gate)
        {
            if (_items.TryGetValue(key, out var item))
            {
                if (deleteFile) DeleteOutput(item);
                _items.Remove(key);
                _store.SaveTranscodes(_items);
            }
        }
        return State();
    }

    /// <summary>删除剧集或选集时，同步清理对应的 TV 兼容版文件与记录。</summary>
    public void PruneForPrefix(string categoryId, string relativePrefix)
    {
        var prefix = KeyOf(categoryId, relativePrefix.Trim('/'));
        lock (_gate)
        {
            var keys = _items.Keys.Where(k => k == prefix || k.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase)).ToList();
            foreach (var k in keys)
            {
                Cancel(k);
                DeleteOutput(_items[k]);
                _items.Remove(k);
            }
            if (keys.Count > 0) _store.SaveTranscodes(_items);
        }
    }

    public void Cancel(string key)
    {
        lock (_gate)
        {
            _queued.Remove(key);
            var rebuilt = new ConcurrentQueue<string>();
            foreach (var k in _queue) if (k != key) rebuilt.Enqueue(k);
            while (_queue.TryDequeue(out _)) { }
            foreach (var k in rebuilt) _queue.Enqueue(k);
            if (_items.TryGetValue(key, out var item) && item.Status is "queued" or "running")
            {
                item.Status = "pending";
                item.Progress = 0;
                item.Error = "";
                _store.SaveTranscodes(_items);
            }
        }
        if (_currentKey == key)
        {
            try { _currentProcess?.Kill(true); } catch { /* ignore */ }
        }
    }

    private void StartWorker()
    {
        lock (_gate)
        {
            if (_workerRunning) return;
            _workerRunning = true;
        }
        _ = Task.Run(WorkerLoop);
    }

    private async Task WorkerLoop()
    {
        while (true)
        {
            if (!_queue.TryDequeue(out var key))
            {
                lock (_gate)
                {
                    if (_queue.IsEmpty) { _workerRunning = false; return; }
                    continue;
                }
            }
            lock (_gate)
            {
                _queued.Remove(key);
                if (!_items.TryGetValue(key, out var check) || check.Status != "queued") continue;
                check.Status = "running";
                check.Progress = 0;
                check.UpdatedAt = DateTime.UtcNow;
                _store.SaveTranscodes(_items);
            }
            await RunOne(key);
        }
    }

    private async Task RunOne(string key)
    {
        TranscodeItem item;
        lock (_gate)
        {
            if (!_items.TryGetValue(key, out item!)) return;
            _currentKey = key;
        }
        var ffmpeg = Ffmpeg;
        var source = ResolveUnderCategory(item.CategoryId, item.RelativePath);
        var outRel = OutputRelOf(item.RelativePath);
        var output = ResolveUnderCategory(item.CategoryId, outRel);
        if (ffmpeg == null || source == null || output == null)
        {
            Finish(key, false, "找不到源文件或 ffmpeg");
            return;
        }
        try
        {
            var dir = Path.GetDirectoryName(output)!;
            Directory.CreateDirectory(dir);
            try
            {
                if (OperatingSystem.IsWindows()) File.SetAttributes(dir, FileAttributes.Hidden);
            }
            catch { /* ignore */ }
            var tmp = output + ".part.mp4";
            if (File.Exists(tmp)) File.Delete(tmp);

            var psi = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true
            };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-progress");
            psi.ArgumentList.Add("pipe:1");
            psi.ArgumentList.Add("-nostats");
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(source);
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("0:v:0");
            psi.ArgumentList.Add("-map");
            psi.ArgumentList.Add("0:a:0?");
            psi.ArgumentList.Add("-c:v");
            psi.ArgumentList.Add("libx264");
            psi.ArgumentList.Add("-preset");
            psi.ArgumentList.Add("veryfast");
            psi.ArgumentList.Add("-profile:v");
            psi.ArgumentList.Add("high");
            psi.ArgumentList.Add("-level:v");
            psi.ArgumentList.Add("4.1");
            psi.ArgumentList.Add("-pix_fmt");
            psi.ArgumentList.Add("yuv420p");
            psi.ArgumentList.Add("-vf");
            psi.ArgumentList.Add("scale='min(1920,iw)':-2,scale=-2:'min(1080,ih)'");
            psi.ArgumentList.Add("-crf");
            psi.ArgumentList.Add("21");
            psi.ArgumentList.Add("-maxrate");
            psi.ArgumentList.Add("10M");
            psi.ArgumentList.Add("-bufsize");
            psi.ArgumentList.Add("20M");
            psi.ArgumentList.Add("-c:a");
            psi.ArgumentList.Add("aac");
            psi.ArgumentList.Add("-b:a");
            psi.ArgumentList.Add("192k");
            psi.ArgumentList.Add("-ac");
            psi.ArgumentList.Add("2");
            psi.ArgumentList.Add("-movflags");
            psi.ArgumentList.Add("+faststart");
            psi.ArgumentList.Add("-max_muxing_queue_size");
            psi.ArgumentList.Add("1024");
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add(tmp);

            using var p = Process.Start(psi) ?? throw new InvalidOperationException("无法启动 ffmpeg");
            _currentProcess = p;
            var errTask = p.StandardError.ReadToEndAsync();
            var lastSave = DateTime.MinValue;
            var lastPct = -1.0;
            var durationUs = Math.Max(1, item.DurationSec) * 1_000_000.0;
            string? line;
            while ((line = await p.StandardOutput.ReadLineAsync()) != null)
            {
                if (!line.StartsWith("out_time", StringComparison.OrdinalIgnoreCase)) continue;
                var eq = line.IndexOf('=');
                if (eq < 0) continue;
                var value = line[(eq + 1)..].Trim();
                double us = 0;
                if (value.StartsWith("00:", StringComparison.Ordinal))
                {
                    var parts = value.Split(':');
                    if (parts.Length == 3 &&
                        double.TryParse(parts[0], NumberStyles.Any, CultureInfo.InvariantCulture, out var h) &&
                        double.TryParse(parts[1], NumberStyles.Any, CultureInfo.InvariantCulture, out var m) &&
                        double.TryParse(parts[2], NumberStyles.Any, CultureInfo.InvariantCulture, out var s))
                        us = (h * 3600 + m * 60 + s) * 1_000_000.0;
                }
                else double.TryParse(value, NumberStyles.Any, CultureInfo.InvariantCulture, out us);
                if (us <= 0) continue;
                var pct = Math.Min(99.0, Math.Round(us / durationUs * 100.0, 1));
                var now = DateTime.UtcNow;
                if (pct - lastPct < 1.0 && (now - lastSave).TotalSeconds < 2.0) continue;
                lastPct = pct;
                lastSave = now;
                lock (_gate)
                {
                    if (_currentKey != key) break;
                    if (_items.TryGetValue(key, out var cur) && cur.Status == "running")
                    {
                        cur.Progress = pct;
                        cur.UpdatedAt = now;
                        _store.SaveTranscodes(_items);
                    }
                }
            }
            await errTask;
            await p.WaitForExitAsync();
            var stderr = errTask.Result ?? "";
            if (p.ExitCode == 0 && File.Exists(tmp) && new FileInfo(tmp).Length > 0)
            {
                File.Move(tmp, output, overwrite: true);
                Finish(key, true, "", new FileInfo(output).Length);
            }
            else
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { /* ignore */ }
                var tail = stderr.Length > 600 ? stderr[^600..] : stderr;
                Finish(key, false, string.IsNullOrWhiteSpace(tail) ? $"ffmpeg 退出码 {p.ExitCode}" : tail.Replace('\r', ' ').Replace('\n', ' '));
            }
        }
        catch (Exception ex)
        {
            try
            {
                var tmp = output + ".part.mp4";
                if (File.Exists(tmp)) File.Delete(tmp);
            }
            catch { /* ignore */ }
            Finish(key, false, ex.Message);
        }
        finally
        {
            lock (_gate)
            {
                if (_currentKey == key) { _currentKey = null; _currentProcess = null; }
            }
        }
    }

    private void Finish(string key, bool ok, string error, long outputBytes = 0)
    {
        lock (_gate)
        {
            if (!_items.TryGetValue(key, out var item)) return;
            if (item.Status is not ("running" or "queued")) return; // 已被取消
            item.Status = ok ? "done" : "failed";
            item.Progress = ok ? 100 : 0;
            item.Error = error;
            item.OutputBytes = outputBytes;
            item.UpdatedAt = DateTime.UtcNow;
            if (ok) item.FinishedAt = DateTime.UtcNow;
            _store.SaveTranscodes(_items);
        }
    }
}
