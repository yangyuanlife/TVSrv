namespace TVSrv;

/// <summary>
/// 物理删除剧集目录或单个选集视频。所有路径均经分类根目录边界校验，调用方须先通过管理员鉴权。
/// </summary>
public sealed class DeleteService
{
    private static readonly string[] SidecarExt =
        { ".jpg", ".jpeg", ".png", ".webp", ".nfo", ".srt", ".ass", ".vtt", ".sub", ".idx", ".txt" };
    private static readonly string[] PosterSuffix = { "-poster", "-cover" };

    private readonly Store _store;
    public DeleteService(Store store) => _store = store;

    public sealed record TargetInfo(
        string Name, bool IsDirectory, int FileCount, long TotalBytes,
        List<string> Files, string SeriesId);

    private sealed class DeletePlan
    {
        public required string FullPath { get; init; }
        public required bool IsDirectory { get; init; }
        public required string SeriesId { get; init; }
        public required string Root { get; init; }
        public required StringComparison Cmp { get; init; }
        public List<string> ExtraFiles { get; } = new();
        public string? RemoveDirAfter { get; set; }
        public string DisplayName => IsDirectory ? Path.GetFileName(FullPath.TrimEnd(Path.DirectorySeparatorChar)) : Path.GetFileName(FullPath);
    }

    public TargetInfo? PreviewSeries(string categoryId, string? metaPath, string? folderName)
    {
        var plan = BuildSeriesPlan(categoryId, metaPath, folderName);
        return plan == null ? null : Describe(plan);
    }

    public TargetInfo? DeleteSeries(string categoryId, string? metaPath, string? folderName)
    {
        var plan = BuildSeriesPlan(categoryId, metaPath, folderName);
        if (plan == null) return null;
        var info = Describe(plan);
        Execute(plan);
        return info;
    }

    public TargetInfo? PreviewEpisode(string categoryId, string? metaPath, string? folderName, string? episodeFile)
    {
        var plan = BuildEpisodePlan(categoryId, metaPath, folderName, episodeFile);
        return plan == null ? null : Describe(plan);
    }

    public TargetInfo? DeleteEpisode(string categoryId, string? metaPath, string? folderName, string? episodeFile)
    {
        var plan = BuildEpisodePlan(categoryId, metaPath, folderName, episodeFile);
        if (plan == null) return null;
        var info = Describe(plan);
        Execute(plan);
        return info;
    }

    private (string Root, StringComparison Cmp)? RootOf(string categoryId)
    {
        var cat = _store.GetConfig().Categories.FirstOrDefault(c => c.Id == categoryId);
        if (cat == null || !Directory.Exists(cat.Path)) return null;
        var root = Path.GetFullPath(cat.Path);
        var cmp = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return (root, cmp);
    }

    private static bool IsUnder(string full, string root, StringComparison cmp) =>
        full.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, cmp);

    private static bool IsValidRel(string? rel)
    {
        if (string.IsNullOrWhiteSpace(rel)) return false;
        rel = rel.Replace('\\', '/').Trim().Trim('/');
        if (rel.Length == 0 || Path.IsPathRooted(rel)) return false;
        return rel.Split('/').All(p => p.Length > 0 && p != "." && p != ".." && !p.Contains(':'));
    }

    private DeletePlan? BuildSeriesPlan(string categoryId, string? metaPath, string? folderName)
    {
        var r = RootOf(categoryId);
        if (r == null || !IsValidRel(metaPath ?? folderName)) return null;
        var (root, cmp) = r.Value;
        var rel = (metaPath ?? folderName)!.Replace('\\', '/').Trim().Trim('/');
        var full = Path.GetFullPath(Path.Combine(root, rel));
        if (!IsUnder(full, root, cmp)) return null;

        var seriesId = LibraryService.StableId(categoryId + "/" + rel);
        if (Directory.Exists(full))
            return new DeletePlan { FullPath = full, IsDirectory = true, SeriesId = seriesId, Root = root, Cmp = cmp };

        if (!File.Exists(full) || !LibraryService.VideoExt.Contains(Path.GetExtension(full).ToLowerInvariant()))
            return null;

        var dir = Path.GetDirectoryName(full)!;
        var plan = new DeletePlan { FullPath = full, IsDirectory = false, SeriesId = seriesId, Root = root, Cmp = cmp };
        plan.ExtraFiles.AddRange(SidecarsOf(full));
        if (IsUnder(dir, root, cmp) && !HasVideo(dir))
            plan.RemoveDirAfter = dir;
        return plan;
    }

    private DeletePlan? BuildEpisodePlan(string categoryId, string? metaPath, string? folderName, string? episodeFile)
    {
        var r = RootOf(categoryId);
        if (r == null || !IsValidRel(metaPath ?? folderName)) return null;
        var (root, cmp) = r.Value;
        var rel = (metaPath ?? folderName)!.Replace('\\', '/').Trim().Trim('/');
        var seriesDir = Path.GetFullPath(Path.Combine(root, rel));
        if (!IsUnder(seriesDir, root, cmp) || !Directory.Exists(seriesDir)) return null;

        if (string.IsNullOrWhiteSpace(episodeFile) ||
            episodeFile.Contains('/') || episodeFile.Contains('\\') || episodeFile.Contains(':') ||
            episodeFile is "." or ".." ||
            !LibraryService.VideoExt.Contains(Path.GetExtension(episodeFile).ToLowerInvariant()))
            return null;

        var full = Path.GetFullPath(Path.Combine(seriesDir, episodeFile));
        if (!IsUnder(full, root, cmp) ||
            !string.Equals(Path.GetDirectoryName(full), seriesDir, cmp) ||
            !File.Exists(full))
            return null;

        var seriesId = LibraryService.StableId(categoryId + "/" + rel);
        var plan = new DeletePlan
        {
            FullPath = full, IsDirectory = false, SeriesId = seriesId,
            Root = root, Cmp = cmp,
            RemoveDirAfter = !HasVideo(seriesDir, except: full) ? seriesDir : null
        };
        plan.ExtraFiles.AddRange(SidecarsOf(full));
        return plan;
    }

    private static IEnumerable<string> SidecarsOf(string videoPath)
    {
        var dir = Path.GetDirectoryName(videoPath);
        if (string.IsNullOrEmpty(dir)) yield break;
        var baseName = Path.GetFileNameWithoutExtension(videoPath);
        foreach (var ext in SidecarExt)
        {
            var candidate = Path.Combine(dir, baseName + ext);
            if (File.Exists(candidate)) yield return candidate;
        }
        foreach (var suffix in PosterSuffix)
            foreach (var ext in SidecarExt.Take(4))
            {
                var candidate = Path.Combine(dir, baseName + suffix + ext);
                if (File.Exists(candidate)) yield return candidate;
            }
    }

    private static bool HasVideo(string dir, string? except = null)
    {
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
            {
                if (except != null && string.Equals(f, except, StringComparison.OrdinalIgnoreCase)) continue;
                if (LibraryService.VideoExt.Contains(Path.GetExtension(f).ToLowerInvariant())) return true;
            }
        }
        catch { /* ignore */ }
        return false;
    }

    private static TargetInfo Describe(DeletePlan plan)
    {
        var files = new List<string>();
        long bytes = 0;
        void Add(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                if (!fi.Exists) return;
                bytes += fi.Length;
                files.Add(plan.IsDirectory
                    ? Path.GetRelativePath(plan.FullPath, path).Replace('\\', '/')
                    : fi.Name);
            }
            catch { /* ignore */ }
        }

        if (plan.IsDirectory)
        {
            try
            {
                foreach (var f in Directory.EnumerateFiles(plan.FullPath, "*", SearchOption.AllDirectories))
                    Add(f);
            }
            catch { /* ignore */ }
        }
        else
        {
            Add(plan.FullPath);
            foreach (var f in plan.ExtraFiles) Add(f);
        }
        return new TargetInfo(plan.DisplayName, plan.IsDirectory, files.Count, bytes,
            files.Take(30).ToList(), plan.SeriesId);
    }

    private static void Execute(DeletePlan plan)
    {
        foreach (var f in plan.ExtraFiles)
        {
            try { File.Delete(f); } catch (IOException) { /* 可能被占用，主文件删除时统一报错 */ }
        }
        if (plan.IsDirectory)
            Directory.Delete(plan.FullPath, recursive: true);
        else
            File.Delete(plan.FullPath);

        if (plan.RemoveDirAfter != null && IsUnder(plan.RemoveDirAfter, plan.Root, plan.Cmp) &&
            Directory.Exists(plan.RemoveDirAfter))
        {
            try
            {
                if (!HasVideo(plan.RemoveDirAfter)) Directory.Delete(plan.RemoveDirAfter, recursive: true);
            }
            catch (IOException) { /* 目录被占用时保留，不影响主文件删除结果 */ }
        }
    }
}
