using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace TVSrv;

public sealed class CategoryInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public int SeriesCount { get; set; }
    public int EpisodeCount { get; set; }
}

public sealed class EpisodeEntry
{
    public string Label { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Url { get; set; } = "";
    public bool IsRange { get; set; }
    /// <summary>已完成的 TV 兼容版 URL；Web/PC 播放 Url，Android TV 有值时优先播放此地址。</summary>
    public string? TvUrl { get; set; }
}

public sealed class SeriesInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string FolderName { get; set; } = "";
    public string Plot { get; set; } = "";
    public string Year { get; set; } = "";
    public string Genre { get; set; } = "";
    public string CategoryId { get; set; } = "";
    public string CategoryName { get; set; } = "";
    public string PicUrl { get; set; } = "";
    public string Remarks { get; set; } = "";
    public long UpdatedAt { get; set; }
    public int EpisodeCount { get; set; }
    public int FileCount { get; set; }
    /// <summary>series = 剧集目录；video = 单个视频文件（电影/非剧集）</summary>
    public string Kind { get; set; } = "series";
    /// <summary>相对分类根目录的路径（剧集为目录名，视频为含文件名的相对路径），用于编辑 NFO</summary>
    public string MetaPath { get; set; } = "";
    /// <summary>剧名拼音首字母（如「西游记」→ xyj），供 Web 端即时搜索</summary>
    public string Initials { get; set; } = "";
    public List<EpisodeEntry> Episodes { get; set; } = new();
}

public static partial class NameParser
{
    [GeneratedRegex(@"S(?<s>\d{1,2})\s*E(?<e>\d{1,3})(?:\s*[-~–_至]\s*(?:S\d{1,2}\s*)?E?(?<e2>\d{1,3}))?", RegexOptions.IgnoreCase)]
    private static partial Regex SeasonRegex();

    [GeneratedRegex(@"(?:EP|E|第)\s*(?<e>\d{1,3})\s*(?:[-~–_至]\s*(?:EP|E|第)?\s*(?<e2>\d{1,3})\s*集?)?", RegexOptions.IgnoreCase)]
    private static partial Regex EpRegex();

    public static (int? start, int? end, int? season) Parse(string filename)
    {
        var m = SeasonRegex().Match(filename);
        if (m.Success)
        {
            var s = int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture);
            var e = m.Groups["e2"].Success
                ? int.Parse(m.Groups["e2"].Value, CultureInfo.InvariantCulture) : s;
            return (s, Math.Max(s, e), int.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture));
        }
        m = EpRegex().Match(filename);
        if (m.Success)
        {
            var s = int.Parse(m.Groups["e"].Value, CultureInfo.InvariantCulture);
            var e = m.Groups["e2"].Success
                ? int.Parse(m.Groups["e2"].Value, CultureInfo.InvariantCulture) : s;
            return (s, Math.Max(s, e), null);
        }
        return (null, null, null);
    }
}

// MacCMS / TVBox type=1 接口模型
public sealed class ClassItem
{
    public int type_id { get; set; }
    public string type_name { get; set; } = "";
}

public sealed class VodItem
{
    public string vod_id { get; set; } = "";
    public string vod_name { get; set; } = "";
    public string vod_pic { get; set; } = "";
    public string vod_remarks { get; set; } = "";
    public string vod_year { get; set; } = "";
    public string vod_area { get; set; } = "本地";
    public string vod_actor { get; set; } = "";
    public string vod_director { get; set; } = "";
    public string vod_content { get; set; } = "";
    public int type_id { get; set; } = 1;
    public string type_name { get; set; } = "本地剧集";
    public string vod_play_from { get; set; } = "本地";
    public string vod_play_url { get; set; } = "";
}

public sealed class VodResponse
{
    public int code { get; set; } = 1;
    public string msg { get; set; } = "数据列表";
    public int page { get; set; } = 1;
    public int pagecount { get; set; } = 1;
    public int limit { get; set; } = 100;
    public int total { get; set; }
    public List<ClassItem> @class { get; set; } = new();
    public List<ClassItem> type { get; set; } = new();
    public List<VodItem> list { get; set; } = new();
}

public sealed class LibraryService
{
    public static readonly string[] VideoExt =
        { ".mp4", ".mkv", ".avi", ".mov", ".flv", ".ts", ".m4v", ".rmvb", ".webm", ".wmv" };
    public static readonly string[] ImageExt = { ".jpg", ".jpeg", ".png", ".webp" };
    private static readonly string[] CoverSuffixes = { "-poster", "-cover" };
    private static readonly string[] PosterNames =
        { "folder.jpg", "folder.png", "folder.jpeg", "poster.jpg", "poster.png", "cover.jpg", "cover.png" };
    private static readonly string[] NfoNames =
        { "tvshow.nfo", "series.nfo", "folder.nfo" };

    private readonly Store _store;
    private readonly TranscodeService? _transcodes;

    public LibraryService(Store store, TranscodeService? transcodes = null)
    {
        _store = store;
        _transcodes = transcodes;
    }

    public static int TypeIdOf(string categoryId)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(categoryId));
        return (BitConverter.ToInt32(hash, 0) & 0x7fffffff) % 100000 + 1;
    }

    /// <summary>relative 首段为分类 ID，其后为分类目录内的相对路径。</summary>
    public string? ResolveMediaPath(string relative)
    {
        var parts = relative.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        var catId = parts[0];
        var rest = parts.Skip(1).ToArray();
        if (rest.Any(p => p == ".." || p == "." || p.Contains(':'))) return null;

        var cfg = _store.GetConfig();
        var cat = cfg.Categories.FirstOrDefault(c => c.Id == catId);
        if (cat == null || !Directory.Exists(cat.Path)) return null;

        var root = Path.GetFullPath(cat.Path);
        var full = Path.GetFullPath(Path.Combine(new[] { root }.Concat(rest).ToArray()));
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (!full.StartsWith(prefix, cmp)) return null;
        var ext = Path.GetExtension(full).ToLowerInvariant();
        if (!VideoExt.Contains(ext) && !ImageExt.Contains(ext)) return null;
        return File.Exists(full) ? full : null;
    }

    public string? ResolveSeriesDir(string categoryId, string folderName)
    {
        if (string.IsNullOrWhiteSpace(folderName) ||
            folderName is "." or ".." ||
            folderName.Contains('/') || folderName.Contains('\\') || folderName.Contains(':'))
            return null;
        var cat = _store.GetConfig().Categories.FirstOrDefault(c => c.Id == categoryId);
        if (cat == null || !Directory.Exists(cat.Path)) return null;
        var root = Path.GetFullPath(cat.Path);
        var full = Path.GetFullPath(Path.Combine(root, folderName));
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return full.StartsWith(prefix, cmp) && Directory.Exists(full) ? full : null;
    }

    /// <summary>解析编辑元数据的目标：目录返回目录本身，视频文件返回同名 .nfo 路径。</summary>
    public string? ResolveMetaTarget(string categoryId, string? metaPath, string? folderName)
    {
        var cat = _store.GetConfig().Categories.FirstOrDefault(c => c.Id == categoryId);
        if (cat == null || !Directory.Exists(cat.Path)) return null;
        var root = Path.GetFullPath(cat.Path);
        var rel = (metaPath ?? folderName ?? "").Trim().Replace('\\', '/').Trim('/');
        if (rel.Length == 0 || rel.Split('/').Any(p => p == ".." || p == "." || p.Contains(':'))) return null;
        var full = Path.GetFullPath(Path.Combine(root, rel));
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (!full.StartsWith(prefix, cmp)) return null;
        if (File.Exists(full) && VideoExt.Contains(Path.GetExtension(full).ToLowerInvariant()))
            return Path.ChangeExtension(full, ".nfo");
        return Directory.Exists(full) ? full : null;
    }

    /// <summary>解析自动封面目标：返回（用于抽帧的视频，最终封面绝对路径，封面相对分类根路径）。</summary>
    public (string? VideoPath, string? CoverPath, string? CoverRel) ResolveCoverEntry(
        string categoryId, string? metaPath, string? folderName)
    {
        var cat = _store.GetConfig().Categories.FirstOrDefault(c => c.Id == categoryId);
        if (cat == null || !Directory.Exists(cat.Path)) return (null, null, null);
        var root = Path.GetFullPath(cat.Path);
        var rel = (metaPath ?? folderName ?? "").Trim().Replace('\\', '/').Trim('/');
        if (rel.Length == 0 || rel.Split('/').Any(p => p == ".." || p == "." || p.Contains(':')))
            return (null, null, null);
        var full = Path.GetFullPath(Path.Combine(root, rel));
        var prefix = root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        if (!full.StartsWith(prefix, cmp)) return (null, null, null);

        string video;
        string cover;
        string coverRel;
        if (File.Exists(full) && IsVideo(full))
        {
            video = full;
            // 统一写同名 .jpg：扫描优先级最高，兼容旧 -poster/-cover 封面（旧文件保留不冲突）
            cover = Path.Combine(Path.GetDirectoryName(full)!, Path.GetFileNameWithoutExtension(full) + ".jpg");
            coverRel = Path.GetRelativePath(root, cover).Replace('\\', '/');
        }
        else if (Directory.Exists(full))
        {
            video = SafeFiles(full).Where(IsVideo)
                .OrderBy(f => f, StringComparer.CurrentCulture).FirstOrDefault() ?? "";
            if (video.Length == 0) return (null, null, null);
            cover = Path.Combine(full, "folder.jpg");
            coverRel = Path.GetFileName(full) + "/folder.jpg";
        }
        else return (null, null, null);

        var coverFull = Path.GetFullPath(cover);
        if (!coverFull.StartsWith(prefix, cmp)) return (null, null, null);
        return (video, coverFull, coverRel);
    }

    private static bool IsVideo(string path) => VideoExt.Contains(Path.GetExtension(path).ToLowerInvariant());

    private static bool IsHiddenOrSystemDir(string dir)
    {
        var name = Path.GetFileName(dir);
        if (string.IsNullOrEmpty(name) || name.StartsWith('.')) return true;
        try
        {
            var attr = File.GetAttributes(dir);
            return (attr & (FileAttributes.Hidden | FileAttributes.System)) != 0;
        }
        catch { return true; }
    }

    private static string[] SafeDirs(string dir)
    {
        try { return Directory.GetDirectories(dir).Where(d => !IsHiddenOrSystemDir(d)).ToArray(); }
        catch { return Array.Empty<string>(); }
    }

    private static string[] SafeFiles(string dir)
    {
        try { return Directory.GetFiles(dir); }
        catch { return Array.Empty<string>(); }
    }

    /// <summary>自动判断分类模式：根目录直接有视频，或存在两级以上子目录视频 → videos；否则 series。</summary>
    private static string DetectMode(string root)
    {
        if (SafeFiles(root).Any(IsVideo)) return "videos";
        foreach (var d1 in SafeDirs(root))
        {
            foreach (var d2 in SafeDirs(d1))
            {
                if (SafeFiles(d2).Any(IsVideo)) return "videos";
                if (SafeDirs(d2).Any(d3 => SafeFiles(d3).Any(IsVideo))) return "videos";
            }
        }
        return "series";
    }

    /// <summary>递归枚举分类目录下所有视频文件，跳过隐藏/系统目录。</summary>
    public static IEnumerable<string> WalkVideoFiles(string root)
    {
        var stack = new Stack<string>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            foreach (var f in SafeFiles(dir))
                if (IsVideo(f)) yield return f;
            foreach (var d in SafeDirs(dir).OrderByDescending(x => x, StringComparer.CurrentCulture))
                stack.Push(d);
        }
    }

    /// <summary>查找视频封面：优先同名 a.jpg，其次 a-poster.jpg / a-cover.jpg（jpg/jpeg/png/webp），兜底所在目录的 folder/poster/cover。</summary>
    private static string? CoverForVideo(string full)
    {
        var dir = Path.GetDirectoryName(full);
        if (dir == null) return null;
        var baseName = Path.GetFileNameWithoutExtension(full);
        var map = SafeFiles(dir).ToDictionary(f => Path.GetFileName(f), f => f, StringComparer.OrdinalIgnoreCase);
        foreach (var ext in ImageExt)
            if (map.TryGetValue(baseName + ext, out var same)) return same;
        foreach (var suffix in CoverSuffixes)
            foreach (var ext in ImageExt)
                if (map.TryGetValue(baseName + suffix + ext, out var named)) return named;
        foreach (var n in PosterNames)
            if (map.TryGetValue(n, out var folder)) return folder;
        return null;
    }

    /// <summary>读取视频同名 NFO；若目录内仅有一个视频，也兼容目录级 movie/tvshow NFO。</summary>
    private static (string? title, string? plot, string? year, string? genre) NfoForVideo(string full, int directVideoCount)
    {
        var dir = Path.GetDirectoryName(full);
        if (dir == null) return (null, null, null, null);
        var same = Path.Combine(dir, Path.GetFileNameWithoutExtension(full) + ".nfo");
        if (File.Exists(same))
        {
            var r = ReadNfoFile(same);
            if (r.title != null || r.plot != null) return r;
        }
        if (directVideoCount <= 1)
        {
            var dirNfo = NfoFile(dir);
            if (dirNfo != null) return ReadNfoFile(dirNfo);
        }
        return (null, null, null, null);
    }

    public static string ContentTypeOf(string path)
    {
        var ext = Path.GetExtension(path).ToLowerInvariant();
        return ext switch
        {
            ".mp4" => "video/mp4",
            ".mkv" => "video/x-matroska",
            ".avi" => "video/x-msvideo",
            ".mov" => "video/quicktime",
            ".flv" => "video/x-flv",
            ".ts" => "video/mp2t",
            ".webm" => "video/webm",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".png" => "image/png",
            ".webp" => "image/webp",
            _ => "application/octet-stream"
        };
    }

    public static string StableId(string name)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(name));
        return Convert.ToHexString(hash)[..12].ToLowerInvariant();
    }

    public static string EncodeRelative(string relative) =>
        string.Join("/", relative.Replace('\\', '/').Split('/').Select(Uri.EscapeDataString));

    private static string? NfoFile(string dir)
    {
        try
        {
            var files = Directory.GetFiles(dir).ToDictionary(f => Path.GetFileName(f).ToLowerInvariant(), f => f);
            foreach (var n in NfoNames) if (files.TryGetValue(n, out var p)) return p;
        }
        catch { }
        return null;
    }

    /// <summary>读取指定 NFO 文件（兼容 Kodi / Jellyfin 的 tvshow / movie 根节点）。</summary>
    public static (string? title, string? plot, string? year, string? genre) ReadNfoFile(string path)
    {
        try
        {
            var root = XDocument.Load(path).Root;
            if (root == null) return (null, null, null, null);
            string? Get(params string[] names) => names
                .Select(n => root.Elements().FirstOrDefault(e => e.Name.LocalName.Equals(n, StringComparison.OrdinalIgnoreCase))?.Value.Trim())
                .FirstOrDefault(v => !string.IsNullOrEmpty(v));
            return (Get("title", "name", "localtitle"), Get("plot", "outline"), Get("year"), Get("genre"));
        }
        catch { return (null, null, null, null); }
    }

    /// <summary>读取 Kodi / Jellyfin 风格 TVShow NFO（tvshow.nfo 优先，兼容 series.nfo / folder.nfo）。</summary>
    public static (string? title, string? plot, string? year, string? genre) ReadNfo(string dir)
    {
        var path = NfoFile(dir);
        return path == null ? (null, null, null, null) : ReadNfoFile(path);
    }

    /// <summary>剧集目录及内部文件的最后修改时间（Unix 毫秒），供客户端「最新」排序使用。</summary>
    private static long FolderUpdatedAt(string dir)
    {
        try
        {
            var latest = Directory.GetLastWriteTimeUtc(dir);
            foreach (var f in Directory.GetFiles(dir))
            {
                var t = File.GetLastWriteTimeUtc(f);
                if (t > latest) latest = t;
            }
            return new DateTimeOffset(latest).ToUnixTimeMilliseconds();
        }
        catch { return 0; }
    }

    /// <summary>更新（或创建）剧集目录下的 tvshow.nfo（Kodi / Jellyfin 标准），保留原有其他标签；旧命名同步更新避免冲突。</summary>
    public static string WriteNfo(string seriesDir, string title, string plot)
    {
        var path = Path.Combine(seriesDir, "tvshow.nfo");
        UpdateNfoFile(path, title, plot, "tvshow");
        foreach (var legacy in new[] { "series.nfo", "folder.nfo" })
        {
            var old = Path.Combine(seriesDir, legacy);
            if (File.Exists(old)) UpdateNfoFile(old, title, plot, "tvshow");
        }
        return path;
    }

    /// <summary>更新（或创建）单个视频同名的 movie NFO（Kodi / Jellyfin 电影标准）。</summary>
    public static string WriteMovieNfo(string nfoPath, string title, string plot)
    {
        UpdateNfoFile(nfoPath, title, plot, "movie");
        return nfoPath;
    }

    private static void UpdateNfoFile(string path, string title, string plot, string rootName)
    {
        XDocument doc;
        XElement root;
        try
        {
            doc = XDocument.Load(path);
            root = doc.Root ?? new XElement(rootName);
            if (doc.Root == null) doc.Add(root);
        }
        catch
        {
            root = new XElement(rootName);
            doc = new XDocument(new XDeclaration("1.0", "utf-8", null), root);
        }
        void Set(string name, string value)
        {
            var el = root.Elements().FirstOrDefault(e => e.Name.LocalName.Equals(name, StringComparison.OrdinalIgnoreCase));
            if (el == null) root.Add(new XElement(name, value));
            else el.Value = value;
        }
        Set("title", title.Trim());
        Set("plot", plot.Trim());
        using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
        doc.Save(writer);
    }

    public List<CategoryInfo> GetCategories()
    {
        var cfg = _store.GetConfig();
        var list = new List<CategoryInfo>();
        foreach (var c in cfg.Categories)
        {
            var items = Scan("", "", c.Id);
            list.Add(new CategoryInfo
            {
                Id = c.Id,
                Name = c.Name,
                Path = c.Path,
                SeriesCount = items.Count,
                EpisodeCount = items.Sum(s => s.EpisodeCount)
            });
        }
        return list;
    }

    public List<SeriesInfo> Scan(string baseUrl, string? token, string? categoryId = null)
    {
        var cfg = _store.GetConfig();
        var result = new List<SeriesInfo>();
        var tokenSuffix = string.IsNullOrEmpty(token) ? "" : "?token=" + Uri.EscapeDataString(token);
        var cats = string.IsNullOrEmpty(categoryId)
            ? cfg.Categories
            : cfg.Categories.Where(c => c.Id == categoryId).ToList();

        foreach (var cat in cats)
        {
            if (!Directory.Exists(cat.Path)) continue;
            string UrlOf(string rel) =>
                baseUrl + "/media/" + Uri.EscapeDataString(cat.Id) + "/" + EncodeRelative(rel) + tokenSuffix;
            string? TvUrlOf(string rel)
            {
                var outRel = _transcodes?.GetOutputRelative(cat.Id, rel);
                return outRel == null ? null : UrlOf(outRel);
            }

            var mode = (cat.Mode ?? "auto").Trim().ToLowerInvariant();
            if (mode == "auto") mode = DetectMode(cat.Path);
            if (mode == "videos")
            {
                ScanVideos(result, UrlOf, TvUrlOf, cat);
                continue;
            }

            IEnumerable<string> dirs;
            try { dirs = Directory.GetDirectories(cat.Path).OrderBy(d => d, StringComparer.CurrentCulture); }
            catch (Exception ex) { Console.WriteLine($"[警告] 扫描分类 {cat.Name} 失败: {ex.Message}"); continue; }

            foreach (var dir in dirs)
            {
                if (Path.GetFileName(dir).StartsWith('.')) continue;
                string[] files;
                try { files = Directory.GetFiles(dir).Select(Path.GetFileName).OfType<string>().ToArray(); }
                catch { continue; }

                var videos = files.Where(f => VideoExt.Contains(Path.GetExtension(f).ToLowerInvariant()))
                                  .OrderBy(f => f, StringComparer.CurrentCulture).ToArray();
                if (videos.Length == 0) continue;

                var seriesName = Path.GetFileName(dir);
                var nfo = ReadNfo(dir);
                var poster = files.FirstOrDefault(f => PosterNames.Contains(f.ToLowerInvariant()));
                var parsed = videos.Select(v =>
                {
                    var (start, end, season) = NameParser.Parse(v);
                    return (start, end, season, name: v);
                }).OrderBy(x => x.start is null).ThenBy(x => x.start ?? 0)
                  .ThenBy(x => x.start is null ? 0 : x.end!.Value - x.start.Value)
                  .ThenBy(x => x.season ?? 0).ThenBy(x => x.name, StringComparer.CurrentCulture).ToList();

                var episodes = new List<EpisodeEntry>();
                var seenEp = new HashSet<int>();
                var seenRange = new HashSet<(int, int)>();

                foreach (var (start, end, season, name) in parsed)
                {
                    var url = UrlOf(seriesName + "/" + name);
                    if (start is null)
                    {
                        episodes.Add(new EpisodeEntry
                        {
                            Label = Path.GetFileNameWithoutExtension(name), FileName = name, Url = url
                        });
                    }
                    else if (start == end)
                    {
                        if (!seenEp.Add(start.Value)) continue;
                        episodes.Add(new EpisodeEntry
                        {
                            Label = $"第{start.Value}集", FileName = name, Url = url
                        });
                    }
                    else if (cfg.RangeMode != "expand")
                    {
                        var range = (start.Value, end!.Value);
                        if (!seenRange.Add(range)) continue;
                        episodes.Add(new EpisodeEntry
                        {
                            Label = $"EP{start.Value:D2}-{end!.Value:D2} 合集",
                            FileName = name, Url = url, IsRange = true
                        });
                    }
                    else
                    {
                        if (end!.Value - start.Value > 200)
                        {
                            episodes.Add(new EpisodeEntry
                            {
                                Label = Path.GetFileNameWithoutExtension(name), FileName = name, Url = url
                            });
                            continue;
                        }
                        for (var ep = start.Value; ep <= end.Value; ep++)
                        {
                        if (!seenEp.Add(ep)) continue;
                        episodes.Add(new EpisodeEntry
                            {
                                Label = $"第{ep}集", FileName = name, Url = url, IsRange = true
                            });
                        }
                    }
                }

                foreach (var ep in episodes)
                    ep.TvUrl = TvUrlOf(seriesName + "/" + ep.FileName);

                var displayName = string.IsNullOrWhiteSpace(nfo.title) ? seriesName : nfo.title!;
                result.Add(new SeriesInfo
                {
                    Id = StableId(cat.Id + "/" + seriesName),
                    Name = displayName,
                    Initials = Pinyin.Initials(displayName),
                    FolderName = seriesName,
                    Plot = nfo.plot ?? "",
                    Year = nfo.year ?? "",
                    Genre = nfo.genre ?? "",
                    CategoryId = cat.Id,
                    CategoryName = cat.Name,
                    PicUrl = poster == null ? "" : UrlOf(seriesName + "/" + poster),
                    Remarks = $"{episodes.Count}集 · 本地",
                    UpdatedAt = FolderUpdatedAt(dir),
                    EpisodeCount = episodes.Count,
                    FileCount = videos.Length,
                    Kind = "series",
                    MetaPath = seriesName,
                    Episodes = episodes
                });
            }
        }
        return result;
    }

    /// <summary>视频文件模式：递归扫描多级目录，每个视频独立成条目，优先使用同名或 -poster 封面。</summary>
    private static void ScanVideos(List<SeriesInfo> result, Func<string, string> urlOf,
        Func<string, string?> tvUrlOf, LibraryCategory cat)
    {
        var root = Path.GetFullPath(cat.Path);
        var videos = WalkVideoFiles(root).OrderBy(f => f, StringComparer.CurrentCulture).ToArray();
        var directVideoCount = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var v in videos)
        {
            var d = Path.GetDirectoryName(v) ?? root;
            directVideoCount[d] = directVideoCount.GetValueOrDefault(d) + 1;
        }

        foreach (var full in videos)
        {
            var dir = Path.GetDirectoryName(full) ?? root;
            var fileName = Path.GetFileName(full);
            var baseName = Path.GetFileNameWithoutExtension(fileName);
            var rel = Path.GetRelativePath(root, full).Replace('\\', '/');
            var relDir = Path.GetDirectoryName(rel)?.Replace('\\', '/') ?? "";
            if (relDir == ".") relDir = "";

            var nfo = NfoForVideo(full, directVideoCount.GetValueOrDefault(dir));
            var cover = CoverForVideo(full);
            var coverRel = cover == null ? "" : (relDir.Length > 0 ? relDir + "/" : "") + Path.GetFileName(cover);
            var url = urlOf(rel);
            long updated;
            try { updated = new DateTimeOffset(File.GetLastWriteTimeUtc(full)).ToUnixTimeMilliseconds(); }
            catch { updated = 0; }

            var displayName = string.IsNullOrWhiteSpace(nfo.title) ? baseName : nfo.title!;
            result.Add(new SeriesInfo
            {
                Id = StableId(cat.Id + "/" + rel),
                Name = displayName,
                Initials = Pinyin.Initials(displayName),
                FolderName = relDir,
                Plot = nfo.plot ?? "",
                Year = nfo.year ?? "",
                Genre = nfo.genre ?? "",
                CategoryId = cat.Id,
                CategoryName = cat.Name,
                PicUrl = cover == null ? "" : urlOf(coverRel),
                Remarks = "视频",
                UpdatedAt = updated,
                EpisodeCount = 1,
                FileCount = 1,
                Kind = "video",
                MetaPath = rel,
                Episodes = new List<EpisodeEntry>
                {
                    new() { Label = baseName, FileName = fileName, Url = url, TvUrl = tvUrlOf(rel) }
                }
            });
        }
    }

    public VodResponse ToVodResponse(List<SeriesInfo> series, string? keyword = null,
        string? ids = null, int? typeId = null, int page = 1, int limit = 100)
    {
        var classes = GetCategories().Select(c => new ClassItem
        {
            type_id = TypeIdOf(c.Id), type_name = c.Name
        }).ToList();

        IEnumerable<SeriesInfo> items = series;
        if (typeId.HasValue && typeId.Value > 0)
            items = items.Where(s => TypeIdOf(s.CategoryId) == typeId.Value);
        if (!string.IsNullOrWhiteSpace(keyword))
            items = items.Where(s => Pinyin.Matches(s.Name, keyword));
        if (!string.IsNullOrWhiteSpace(ids))
        {
            var set = new HashSet<string>(ids.Split(',', StringSplitOptions.RemoveEmptyEntries));
            items = items.Where(s => set.Contains(s.Id));
        }
        var all = items.ToList();
        var slice = all.Skip((page - 1) * limit).Take(limit).ToList();
        return new VodResponse
        {
            page = page,
            pagecount = Math.Max(1, (all.Count + limit - 1) / limit),
            limit = limit,
            total = all.Count,
            @class = classes,
            type = classes,
            list = slice.Select(s => new VodItem
            {
                vod_id = s.Id,
                vod_name = s.Name,
                vod_pic = s.PicUrl,
                vod_remarks = s.Remarks,
                vod_content = string.IsNullOrWhiteSpace(s.Plot)
                    ? (s.Kind == "video"
                        ? $"本地视频：{s.Name}"
                        : $"本地剧集：{s.Name}（{s.FileCount} 个视频文件）")
                    : s.Plot,
                vod_year = s.Year,
                type_id = TypeIdOf(s.CategoryId),
                type_name = s.CategoryName,
                vod_play_url = string.Join("#", s.Episodes.Select(e => $"{e.Label}${e.Url}"))
            }).ToList()
        };
    }
}
