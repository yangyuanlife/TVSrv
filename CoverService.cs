using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace TVSrv;

/// <summary>
/// 自动封面：调用 ffmpeg 从视频按分散随机时间点抽取候选帧，用户选中后再抽高清图作为正式封面。
/// ffmpeg 优先取发布包内 tools 目录，其次取环境变量 TVSRV_FFMPEG，最后取系统 PATH。
/// </summary>
public sealed partial class CoverService
{
    private readonly string _cacheDir;
    private static readonly SemaphoreSlim FfmpegSlots = new(3, 3);
    private static readonly string? FfmpegPath = LocateFfmpeg();

    public CoverService(Store store)
    {
        _cacheDir = Path.Combine(Path.GetDirectoryName(store.UsersPath)!, "cover-cache");
        Directory.CreateDirectory(_cacheDir);
    }

    public static bool Available => FfmpegPath != null;

    public static string? FindFfmpeg() => FfmpegPath;

    private static string? LocateFfmpeg()
    {
        var exe = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var env = Environment.GetEnvironmentVariable("TVSRV_FFMPEG");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
        var bundled = Path.Combine(AppContext.BaseDirectory, "tools", exe);
        if (File.Exists(bundled)) return bundled;
        try
        {
            var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (var dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                var candidate = Path.Combine(dir, exe);
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch { /* ignore */ }
        return null;
    }

    [GeneratedRegex(@"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)", RegexOptions.IgnoreCase)]
    private static partial Regex DurationRegex();

    public sealed record SuggestResult(string Batch, List<string> Files, List<double> Times);

    /// <summary>从视频随机抽取 count 张候选封面缩略图；seed 改变即重新随机。</summary>
    public SuggestResult Generate(string videoPath, int count = 10, int? seed = null)
    {
        var ffmpeg = FfmpegPath ?? throw new InvalidOperationException(
            "服务端未找到 ffmpeg，请使用最新版发布包，或设置环境变量 TVSRV_FFMPEG 指向 ffmpeg");
        if (!File.Exists(videoPath)) throw new FileNotFoundException("视频文件不存在", videoPath);

        var duration = ProbeDuration(ffmpeg, videoPath);
        var rnd = new Random(seed ?? (Environment.TickCount ^ Guid.NewGuid().GetHashCode()));
        var batch = Guid.NewGuid().ToString("N")[..12];
        var dir = Path.Combine(_cacheDir, batch);
        Directory.CreateDirectory(dir);

        // 避开片头片尾，在每个时间桶内随机取一点：既分散又每次不同
        var lo = duration > 20 ? duration * 0.05 : 0;
        var hi = duration > 20 ? duration * 0.95 : duration;
        var times = new List<double>(count);
        for (var i = 0; i < count; i++)
        {
            var a = lo + (hi - lo) * i / count;
            var b = lo + (hi - lo) * (i + 1) / count;
            times.Add(a + rnd.NextDouble() * (b - a));
        }

        Parallel.For(0, count, new ParallelOptions { MaxDegreeOfParallelism = 3 }, i =>
        {
            FfmpegSlots.Wait();
            try
            {
                var outFile = Path.Combine(dir, (i + 1) + ".jpg");
                ExtractFrame(ffmpeg, videoPath, times[i], outFile, 960, 25_000);
            }
            finally { FfmpegSlots.Release(); }
        });

        var files = Enumerable.Range(1, count)
            .Where(i => File.Exists(Path.Combine(dir, i + ".jpg")) && new FileInfo(Path.Combine(dir, i + ".jpg")).Length > 0)
            .Select(i => i + ".jpg").ToList();
        if (files.Count == 0)
            throw new InvalidOperationException("无法从该视频提取画面，请确认文件可播放或换一个视频试一下");
        File.WriteAllText(Path.Combine(dir, "times.json"), JsonSerializer.Serialize(times));
        PruneOldBatches();
        return new SuggestResult(batch, files, times);
    }

    /// <summary>按用户选中的候选时间点重新抽取高清图并写入正式封面路径。</summary>
    public void Apply(string batch, int index, string videoPath, string coverPath)
    {
        var ffmpeg = FfmpegPath ?? throw new InvalidOperationException("服务端未找到 ffmpeg");
        var timesPath = CachePath(batch, "times.json");
        if (!File.Exists(timesPath)) throw new InvalidOperationException("候选封面已过期，请重新生成");
        var times = JsonSerializer.Deserialize<List<double>>(File.ReadAllText(timesPath)) ?? new();
        if (index < 0 || index >= times.Count) throw new ArgumentOutOfRangeException(nameof(index));

        var tmp = coverPath + ".tmp.jpg";
        FfmpegSlots.Wait();
        try
        {
            if (!ExtractFrame(ffmpeg, videoPath, times[index], tmp, 1280, 30_000))
                throw new InvalidOperationException("高清封面提取失败，请重新生成候选");
        }
        finally { FfmpegSlots.Release(); }
        var dir = Path.GetDirectoryName(coverPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        File.Move(tmp, coverPath, overwrite: true);
    }

    private static readonly object PreviewLock = new();

    /// <summary>按候选时间点抽 1280px 高清预览图（与最终封面同规格），便于放大查看细节。</summary>
    public string? Preview(string batch, int index, string videoPath)
    {
        lock (PreviewLock)
        {
            var timesPath = CachePath(batch, "times.json");
            if (timesPath == null) return null;
            var times = JsonSerializer.Deserialize<List<double>>(File.ReadAllText(timesPath)) ?? new();
            if (index < 0 || index >= times.Count) return null;
            var fileName = $"hd-{index + 1}.jpg";
            if (CachePath(batch, fileName) != null) return fileName;

            var ffmpeg = FfmpegPath ?? throw new InvalidOperationException("服务端未找到 ffmpeg");
            var target = Path.Combine(Path.GetDirectoryName(timesPath)!, fileName);
            var tmp = target + ".tmp.jpg";
            FfmpegSlots.Wait();
            try
            {
                if (!ExtractFrame(ffmpeg, videoPath, times[index], tmp, 1280, 30_000))
                    throw new InvalidOperationException("高清预览提取失败");
                File.Move(tmp, target, overwrite: true);
            }
            finally { FfmpegSlots.Release(); }
            return fileName;
        }
    }

    public string? CachePath(string batch, string file)
    {
        if (!Regex.IsMatch(batch, "^[0-9a-f]{12}$") ||
            !Regex.IsMatch(file, @"^(?:[1-9][0-9]*\.jpg|hd-[1-9][0-9]*\.jpg|times\.json)$")) return null;
        var full = Path.GetFullPath(Path.Combine(_cacheDir, batch, file));
        var prefix = Path.GetFullPath(_cacheDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(prefix, StringComparison.Ordinal) && File.Exists(full) ? full : null;
    }

    private void PruneOldBatches()
    {
        try
        {
            var batches = Directory.GetDirectories(_cacheDir)
                .OrderByDescending(d => Directory.GetLastWriteTimeUtc(d)).Skip(8);
            foreach (var d in batches)
            {
                try { Directory.Delete(d, true); } catch { /* ignore */ }
            }
        }
        catch { /* ignore */ }
    }

    private static double ProbeDuration(string ffmpeg, string videoPath)
    {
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
            if (p == null) return 0;
            var errTask = p.StandardError.ReadToEndAsync();
            var outTask = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(15_000)) { try { p.Kill(true); } catch { } return 0; }
            Task.WaitAll(errTask, outTask);
            var m = DurationRegex().Match(errTask.Result);
            if (!m.Success) return 0;
            var h = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
            var min = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
            var sec = double.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture);
            return h * 3600.0 + min * 60.0 + sec;
        }
        catch { return 0; }
    }

    private static bool ExtractFrame(string ffmpeg, string videoPath, double seconds,
        string outPath, int width, int timeoutMs)
    {
        try
        {
            var psi = new ProcessStartInfo(ffmpeg)
            {
                UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true
            };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-ss");
            psi.ArgumentList.Add(seconds.ToString("0.000", CultureInfo.InvariantCulture));
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(videoPath);
            psi.ArgumentList.Add("-frames:v");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-vf");
            psi.ArgumentList.Add($"scale={width}:-2");
            psi.ArgumentList.Add("-q:v");
            psi.ArgumentList.Add("2");
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add(outPath);
            using var p = Process.Start(psi);
            if (p == null) return false;
            var errTask = p.StandardError.ReadToEndAsync();
            var outTask = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return false; }
            Task.WaitAll(errTask, outTask);
            return p.ExitCode == 0 && File.Exists(outPath) && new FileInfo(outPath).Length > 0;
        }
        catch { return false; }
    }
}
