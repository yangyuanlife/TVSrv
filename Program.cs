using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using TVSrv;

var builder = WebApplication.CreateBuilder(args);

// 端口：命令行 --port= > 环境变量 PORT > appsettings.json Server:Port > 8899
var portArg = args.FirstOrDefault(a => a.StartsWith("--port=", StringComparison.OrdinalIgnoreCase));
var port = portArg != null && int.TryParse(portArg.Split('=')[1], out var p)
    ? p
    : int.TryParse(Environment.GetEnvironmentVariable("PORT"), out var ep) ? ep
    : int.TryParse(builder.Configuration["Server:Port"], out var cp) ? cp : 8899;
builder.WebHost.UseUrls($"http://0.0.0.0:{port}");

var store = new Store(builder.Configuration);
var transcodes = new TranscodeService(store);
var library = new LibraryService(store, transcodes);
var covers = new CoverService(store);
var deletes = new DeleteService(store);
builder.Services.AddSingleton(store);
builder.Services.AddSingleton(transcodes);
builder.Services.AddSingleton(library);
builder.Services.AddSingleton(covers);
builder.Services.AddSingleton(deletes);

var app = builder.Build();

static string LocalIp()
{
    try
    {
        using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        s.Connect(new IPEndPoint(IPAddress.Parse("8.8.8.8"), 80));
        return ((IPEndPoint)s.LocalEndPoint!).Address.ToString();
    }
    catch { return "127.0.0.1"; }
}

// 多网卡时，挑选与请求方同子网的服务端本机 IPv4（绝不能回传请求方 IP）
static string LocalIpForPeer(IPAddress peer)
{
    try
    {
        var peerBytes = peer.GetAddressBytes();
        if (peerBytes.Length != 4 || peerBytes[0] == 127 || (peerBytes[0] == 169 && peerBytes[1] == 254))
            return LocalIp();
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || ua.IPv4Mask == null) continue;
                var ip = ua.Address.GetAddressBytes();
                var mask = ua.IPv4Mask.GetAddressBytes();
                if (ip.Length != 4 || mask.Length != 4) continue;
                if (ip[0] == 127 || (ip[0] == 169 && ip[1] == 254)) continue;
                var sameSubnet = true;
                for (var i = 0; i < 4; i++)
                    if ((ip[i] & mask[i]) != (peerBytes[i] & mask[i])) { sameSubnet = false; break; }
                if (sameSubnet) return ua.Address.ToString();
            }
        }
    }
    catch { /* 回退到默认出口 IP */ }
    return LocalIp();
}

var api = app.MapGroup("/api");

string? ExtractToken(HttpContext ctx)
{
    var auth = ctx.Request.Headers.Authorization.ToString();
    return auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)
        ? auth[7..].Trim()
        : ctx.Request.Query["token"].ToString();
}

UserRecord? CurrentUser(HttpContext ctx) => Auth.ValidateToken(store, ExtractToken(ctx));

bool CheckAdmin(HttpContext ctx, out UserRecord? user)
{
    user = CurrentUser(ctx);
    if (user is null) return false;
    return user.IsAdmin;
}

// ---- 连接探测（无鉴权，供 TV 客户端校验服务器地址） ----
api.MapGet("/ping", () => Results.Ok(new { name = "TVSrv", ok = true }));

// ---- 认证 ----
api.MapPost("/auth/login", (LoginReq req) =>
{
    if (!store.VerifyPassword(req.Username ?? "", req.Password ?? ""))
        return Results.Json(new { error = "用户名或密码错误" }, statusCode: 401);
    var user = store.FindUser(req.Username!)!;
    var token = Auth.IssueToken(store, user);
    return Results.Ok(new { token, username = user.Username, isAdmin = user.IsAdmin });
});

api.MapGet("/auth/me", (HttpContext ctx) =>
{
    var user = CurrentUser(ctx);
    return user == null
        ? Results.Json(new { error = "未登录或登录已过期" }, statusCode: 401)
        : Results.Ok(new { username = user.Username, isAdmin = user.IsAdmin, id = user.Id });
});

api.MapPost("/auth/password", (ChangePwdReq req, HttpContext ctx) =>
{
    var user = CurrentUser(ctx);
    if (user == null) return Results.Unauthorized();
    var (ok, msg) = store.ChangePassword(user.Id, req.OldPassword ?? "", req.NewPassword ?? "");
    return ok ? Results.Ok(new { message = msg }) : Results.Json(new { error = msg }, statusCode: 400);
});

// ---- 服务端配置（仅管理员） ----
api.MapGet("/config", (HttpContext ctx) =>
{
    if (!CheckAdmin(ctx, out _)) return Results.Json(new { error = "需要管理员权限" }, statusCode: ctx.Response.StatusCode == 401 ? 401 : 403);
    var cfg = store.GetConfig();
    return Results.Ok(new
    {
        categories = cfg.Categories,
        rangeMode = cfg.RangeMode,
        dataDir = Path.GetDirectoryName(store.UsersPath),
        port
    });
});

api.MapPut("/config", (ConfigReq req, HttpContext ctx) =>
{
    if (!CheckAdmin(ctx, out _)) return Results.Json(new { error = "需要管理员权限" }, statusCode: ctx.Response.StatusCode == 401 ? 401 : 403);
    var cats = req.Categories ?? new List<LibraryCategory>();
    foreach (var c in cats)
    {
        if (string.IsNullOrWhiteSpace(c.Name) || string.IsNullOrWhiteSpace(c.Path))
            return Results.Json(new { error = "每个分类都要填写名称与路径" }, statusCode: 400);
        if (!Directory.Exists(c.Path.Trim()))
            return Results.Json(new { error = $"分类「{c.Name}」的目录不存在：{c.Path}" }, statusCode: 400);
    }
    // 兼容旧版单目录提交
    if (cats.Count == 0 && !string.IsNullOrWhiteSpace(req.MediaRoot))
        cats.Add(new LibraryCategory { Name = "默认剧集", Path = req.MediaRoot });
    store.UpdateConfig(cats, req.RangeMode ?? "single");
    return Results.Ok(new { message = "配置已保存", categories = store.GetConfig().Categories, rangeMode = store.GetConfig().RangeMode });
});

// ---- 目录浏览（仅管理员，新建分类时可视化选目录；Windows / macOS / Linux 通用） ----
api.MapGet("/browse", (HttpContext ctx) =>
{
    if (!CheckAdmin(ctx, out _)) return Results.Json(new { error = "需要管理员权限" }, statusCode: ctx.Response.StatusCode == 401 ? 401 : 403);
    var isWin = OperatingSystem.IsWindows();
    var isMac = OperatingSystem.IsMacOS();
    var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    var roots = new List<object>();
    if (isWin)
    {
        foreach (var d in Directory.GetLogicalDrives()) roots.Add(new { path = d, label = d });
    }
    else roots.Add(new { path = "/", label = "/" });

    var shortcuts = new List<object>();
    if (!string.IsNullOrWhiteSpace(home) && Directory.Exists(home))
        shortcuts.Add(new { path = home, label = "主目录" });
    if (isMac)
    {
        if (Directory.Exists("/Volumes")) shortcuts.Add(new { path = "/Volumes", label = "外接磁盘 /Volumes" });
        if (Directory.Exists("/Users")) shortcuts.Add(new { path = "/Users", label = "用户 /Users" });
    }
    else if (!isWin)
    {
        if (Directory.Exists("/mnt")) shortcuts.Add(new { path = "/mnt", label = "挂载 /mnt" });
        if (Directory.Exists("/media")) shortcuts.Add(new { path = "/media", label = "媒体 /media" });
    }

    var requested = ctx.Request.Query["path"].ToString().Trim();
    string full;
    try
    {
        if (!string.IsNullOrWhiteSpace(requested) && Path.IsPathFullyQualified(requested))
            full = Path.GetFullPath(requested);
        else
            full = !string.IsNullOrWhiteSpace(home) && Directory.Exists(home) ? home
                : isWin ? (Directory.GetLogicalDrives().FirstOrDefault() ?? @"C:\") : "/";
    }
    catch { full = string.IsNullOrWhiteSpace(home) ? "/" : home; }

    var trimmed = full.Length > 1
        ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
        : full;
    string? parent = null;
    try { parent = Path.GetDirectoryName(trimmed); } catch { }
    if (parent == full) parent = null;

    var dirs = new List<object>();
    var denied = false;
    if (Directory.Exists(full))
    {
        try
        {
            foreach (var d in Directory.GetDirectories(full)
                         .OrderBy(x => Path.GetFileName(x), StringComparer.CurrentCultureIgnoreCase))
            {
                var name = Path.GetFileName(d);
                if (string.IsNullOrEmpty(name) || name.StartsWith('.')) continue;
                try
                {
                    var attr = File.GetAttributes(d);
                    if ((attr & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                }
                catch { continue; }
                dirs.Add(new { name, path = d });
            }
        }
        catch { denied = true; }
    }

    return Results.Ok(new
    {
        path = full,
        separator = Path.DirectorySeparatorChar.ToString(),
        platform = isWin ? "win" : isMac ? "mac" : "linux",
        roots,
        shortcuts,
        parent,
        exists = Directory.Exists(full),
        denied,
        dirs
    });
});

// ---- 用户管理（仅管理员） ----
api.MapGet("/users", (HttpContext ctx) =>
{
    if (!CheckAdmin(ctx, out _)) return Results.Json(new { error = "需要管理员权限" }, statusCode: ctx.Response.StatusCode == 401 ? 401 : 403);
    return Results.Ok(store.ListUsers());
});

api.MapPost("/users", (CreateUserReq req, HttpContext ctx) =>
{
    if (!CheckAdmin(ctx, out _)) return Results.Json(new { error = "需要管理员权限" }, statusCode: ctx.Response.StatusCode == 401 ? 401 : 403);
    var (ok, msg) = store.CreateUser(req.Username ?? "", req.Password ?? "", req.IsAdmin);
    return ok ? Results.Ok(new { message = msg }) : Results.Json(new { error = msg }, statusCode: 400);
});

api.MapDelete("/users/{id}", (string id, HttpContext ctx) =>
{
    if (!CheckAdmin(ctx, out var me)) return Results.Json(new { error = "需要管理员权限" }, statusCode: ctx.Response.StatusCode == 401 ? 401 : 403);
    var (ok, msg) = store.DeleteUser(id, me!.Id);
    return ok ? Results.Ok(new { message = msg }) : Results.Json(new { error = msg }, statusCode: 400);
});

// ---- 分类与剧集列表（网页用） ----
app.MapGet("/api/categories", (HttpContext ctx) =>
{
    var user = CurrentUser(ctx);
    if (user == null) return Results.Unauthorized();
    var cats = library.GetCategories();
    return user.IsAdmin
        ? Results.Ok(cats)
        : Results.Ok(cats.Select(c => new { c.Id, c.Name, c.SeriesCount, c.EpisodeCount }));
});

app.MapGet("/api/library", (HttpContext ctx) =>
{
    if (CurrentUser(ctx) == null) return Results.Unauthorized();
    var baseUrl = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
    var category = ctx.Request.Query["category"].ToString();
    var q = ctx.Request.Query["q"].ToString();
    var series = library.Scan(baseUrl, ExtractToken(ctx),
        string.IsNullOrEmpty(category) ? null : category);
    if (!string.IsNullOrWhiteSpace(q))
        series = series.Where(s => Pinyin.Matches(s.Name, q)).ToList();
    return Results.Ok(series);
});

// ---- 剧集名称与简介编辑（仅管理员，写入剧集目录 tvshow.nfo，Kodi/Jellyfin 通用） ----
api.MapPut("/series/meta", (MetaReq req, HttpContext ctx) =>
{
    if (!CheckAdmin(ctx, out _)) return Results.Json(new { error = "需要管理员权限" }, statusCode: ctx.Response.StatusCode == 401 ? 401 : 403);
    var target = library.ResolveMetaTarget(req.CategoryId ?? "", req.MetaPath, req.FolderName);
    if (target == null) return Results.Json(new { error = "找不到该剧集或视频文件" }, statusCode: 404);
    var title = (req.Title ?? "").Trim();
    if (title.Length == 0) return Results.Json(new { error = "名称不能为空" }, statusCode: 400);
    // 目录写 tvshow.nfo；单个视频写同名 movie NFO（Kodi / Jellyfin 通用）
    var path = Directory.Exists(target)
        ? LibraryService.WriteNfo(target, title, req.Plot ?? "")
        : LibraryService.WriteMovieNfo(target, title, req.Plot ?? "");
    return Results.Ok(new { message = "已保存到 " + Path.GetFileName(path), title, plot = req.Plot ?? "" });
});

// ---- 自动封面：从视频随机抽 10 张候选，支持再次生成（仅管理员） ----
api.MapPost("/series/cover/suggest", async (CoverSuggestReq req, HttpContext ctx) =>
{
    if (!CheckAdmin(ctx, out _)) return Results.Json(new { error = "需要管理员权限" }, statusCode: 403);
    if (string.IsNullOrWhiteSpace(req.CategoryId))
        return Results.Json(new { error = "缺少分类 ID" }, statusCode: 400);
    var (video, _, _) = library.ResolveCoverEntry(req.CategoryId!, req.MetaPath, req.FolderName);
    if (video == null) return Results.Json(new { error = "找不到该剧集或视频文件" }, statusCode: 404);
    try
    {
        var result = await Task.Run(() => covers.Generate(video, 10, req.Seed));
        var token = Uri.EscapeDataString(ExtractToken(ctx) ?? "");
        return Results.Ok(new
        {
            ok = true,
            batch = result.Batch,
            covers = result.Files.Select(f => $"/api/cover/{result.Batch}/{f}?token={token}").ToList(),
            times = result.Times,
            video = Path.GetFileName(video)
        });
    }
    catch (Exception ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: 500);
    }
});

// 按候选放大查看：抽 1280px 高清预览图（与最终封面同规格），结果缓存在该批次目录
api.MapPost("/series/cover/preview", async (CoverPreviewReq req, HttpContext ctx) =>
{
    if (!CheckAdmin(ctx, out _)) return Results.Json(new { error = "需要管理员权限" }, statusCode: 403);
    if (string.IsNullOrWhiteSpace(req.CategoryId) || string.IsNullOrWhiteSpace(req.Batch))
        return Results.Json(new { error = "参数不完整" }, statusCode: 400);
    var (video, _, _) = library.ResolveCoverEntry(req.CategoryId!, req.MetaPath, req.FolderName);
    if (video == null) return Results.Json(new { error = "找不到该剧集或视频文件" }, statusCode: 404);
    if (covers.CachePath(req.Batch!, "times.json") == null)
        return Results.Json(new { error = "候选封面已过期，请重新生成" }, statusCode: 400);
    try
    {
        var file = await Task.Run(() => covers.Preview(req.Batch!, req.Index, video));
        if (file == null) return Results.Json(new { error = "候选序号无效" }, statusCode: 400);
        var token = Uri.EscapeDataString(ExtractToken(ctx) ?? "");
        return Results.Ok(new { ok = true, url = $"/api/cover/{req.Batch}/{file}?token={token}" });
    }
    catch (Exception ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: 500);
    }
});

api.MapPost("/series/cover/apply", async (CoverApplyReq req, HttpContext ctx) =>
{
    if (!CheckAdmin(ctx, out _)) return Results.Json(new { error = "需要管理员权限" }, statusCode: 403);
    if (string.IsNullOrWhiteSpace(req.CategoryId) || string.IsNullOrWhiteSpace(req.Batch))
        return Results.Json(new { error = "参数不完整" }, statusCode: 400);
    var (video, cover, coverRel) = library.ResolveCoverEntry(req.CategoryId!, req.MetaPath, req.FolderName);
    if (video == null || cover == null || coverRel == null)
        return Results.Json(new { error = "找不到该剧集或视频文件" }, statusCode: 404);
    if (covers.CachePath(req.Batch!, "times.json") == null)
        return Results.Json(new { error = "候选封面已过期，请重新生成" }, statusCode: 400);
    try
    {
        await Task.Run(() => covers.Apply(req.Batch!, req.Index, video, cover));
        var baseUrl = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
        var token = Uri.EscapeDataString(ExtractToken(ctx) ?? "");
        var picUrl = $"{baseUrl}/media/{Uri.EscapeDataString(req.CategoryId!)}/{LibraryService.EncodeRelative(coverRel)}?token={token}&v={DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        return Results.Ok(new { ok = true, message = "已应用为封面：" + Path.GetFileName(cover), picUrl });
    }
    catch (Exception ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: 500);
    }
});

app.MapGet("/api/cover/{batch}/{file}", (string batch, string file, HttpContext ctx) =>
{
    if (CurrentUser(ctx) == null) return Results.Unauthorized();
    var full = covers.CachePath(batch, file);
    return full == null ? Results.NotFound() : Results.File(full, "image/jpeg");
});

// ---- 物理删除：整部剧集 / 单个选集（仅管理员） ----
api.MapPost("/series/delete/preview", (DeleteSeriesReq req, HttpContext ctx) =>
{
    if (!CheckAdmin(ctx, out _)) return Results.Json(new { error = "需要管理员权限" }, statusCode: 403);
    if (string.IsNullOrWhiteSpace(req.CategoryId))
        return Results.Json(new { error = "缺少分类 ID" }, statusCode: 400);
    var info = deletes.PreviewSeries(req.CategoryId!, req.MetaPath, req.FolderName);
    return info == null
        ? Results.Json(new { error = "找不到该视频或剧集目录" }, statusCode: 404)
        : Results.Ok(new
        {
            ok = true, name = info.Name, isDirectory = info.IsDirectory,
            fileCount = info.FileCount, totalBytes = info.TotalBytes,
            files = info.Files, seriesId = info.SeriesId
        });
});

api.MapDelete("/series", ([FromBody] DeleteSeriesReq req, HttpContext ctx) =>
{
    if (!CheckAdmin(ctx, out _)) return Results.Json(new { error = "需要管理员权限" }, statusCode: 403);
    if (string.IsNullOrWhiteSpace(req.CategoryId))
        return Results.Json(new { error = "缺少分类 ID" }, statusCode: 400);
    try
    {
        var info = deletes.DeleteSeries(req.CategoryId!, req.MetaPath, req.FolderName);
        if (info == null) return Results.Json(new { error = "找不到该视频或剧集目录" }, statusCode: 404);
        transcodes.PruneForPrefix(req.CategoryId!, (req.MetaPath ?? req.FolderName ?? "").Trim('/'));
        store.PruneHistory(info.SeriesId);
        store.PruneRatings(info.SeriesId);
        return Results.Ok(new
        {
            ok = true, seriesId = info.SeriesId,
            message = $"已永久删除「{info.Name}」，共 {info.FileCount} 个物理文件"
        });
    }
    catch (Exception ex)
    {
        return Results.Json(new { error = "删除失败：" + ex.Message }, statusCode: 500);
    }
});

api.MapPost("/episode/delete/preview", (DeleteEpisodeReq req, HttpContext ctx) =>
{
    if (!CheckAdmin(ctx, out _)) return Results.Json(new { error = "需要管理员权限" }, statusCode: 403);
    if (string.IsNullOrWhiteSpace(req.CategoryId))
        return Results.Json(new { error = "缺少分类 ID" }, statusCode: 400);
    var info = deletes.PreviewEpisode(req.CategoryId!, req.MetaPath, req.FolderName, req.EpisodeFile);
    return info == null
        ? Results.Json(new { error = "找不到该选集文件" }, statusCode: 404)
        : Results.Ok(new
        {
            ok = true, name = info.Name, isDirectory = info.IsDirectory,
            fileCount = info.FileCount, totalBytes = info.TotalBytes,
            files = info.Files, seriesId = info.SeriesId
        });
});

api.MapDelete("/episode", ([FromBody] DeleteEpisodeReq req, HttpContext ctx) =>
{
    if (!CheckAdmin(ctx, out _)) return Results.Json(new { error = "需要管理员权限" }, statusCode: 403);
    if (string.IsNullOrWhiteSpace(req.CategoryId))
        return Results.Json(new { error = "缺少分类 ID" }, statusCode: 400);
    try
    {
        var info = deletes.DeleteEpisode(req.CategoryId!, req.MetaPath, req.FolderName, req.EpisodeFile);
        if (info == null) return Results.Json(new { error = "找不到该选集文件" }, statusCode: 404);
        var epRel = ((req.MetaPath ?? req.FolderName ?? "").Trim('/') + "/" + (req.EpisodeFile ?? "")).Trim('/');
        transcodes.PruneForPrefix(req.CategoryId!, epRel);
        store.PruneHistory(info.SeriesId, req.EpisodeLabel);
        return Results.Ok(new
        {
            ok = true, seriesId = info.SeriesId, episodeFile = req.EpisodeFile,
            message = $"已永久删除选集「{info.Name}」（含同名封面/字幕）"
        });
    }
    catch (Exception ex)
    {
        return Results.Json(new { error = "删除失败：" + ex.Message }, statusCode: 500);
    }
});

// ---- TV 兼容版转码（仅管理员） ----
api.MapGet("/transcode/state", (HttpContext ctx) =>
{
    if (!CheckAdmin(ctx, out _)) return Results.Json(new { error = "需要管理员权限" }, statusCode: 403);
    return Results.Ok(transcodes.State());
});

api.MapPost("/transcode/scan", async (HttpContext ctx) =>
{
    if (!CheckAdmin(ctx, out _)) return Results.Json(new { error = "需要管理员权限" }, statusCode: 403);
    try
    {
        var state = await Task.Run(() => transcodes.Scan());
        return Results.Ok(state);
    }
    catch (Exception ex)
    {
        return Results.Json(new { error = ex.Message }, statusCode: 500);
    }
});

api.MapPost("/transcode/enqueue", (TranscodeEnqueueReq req, HttpContext ctx) =>
{
    if (!CheckAdmin(ctx, out _)) return Results.Json(new { error = "需要管理员权限" }, statusCode: 403);
    var keys = req.Keys ?? new List<string>();
    if (keys.Count == 0 && !string.IsNullOrWhiteSpace(req.Key)) keys = new List<string> { req.Key! };
    if (keys.Count == 0) return Results.Json(new { error = "请选择要转化的文件" }, statusCode: 400);
    return Results.Ok(transcodes.Enqueue(keys));
});

api.MapPost("/transcode/cancel", (TranscodeKeyReq req, HttpContext ctx) =>
{
    if (!CheckAdmin(ctx, out _)) return Results.Json(new { error = "需要管理员权限" }, statusCode: 403);
    if (string.IsNullOrWhiteSpace(req.Key)) return Results.Json(new { error = "缺少文件标识" }, statusCode: 400);
    transcodes.Cancel(req.Key!);
    return Results.Ok(transcodes.State());
});

api.MapDelete("/transcode/item", ([FromBody] TranscodeRemoveReq req, HttpContext ctx) =>
{
    if (!CheckAdmin(ctx, out _)) return Results.Json(new { error = "需要管理员权限" }, statusCode: 403);
    if (string.IsNullOrWhiteSpace(req.Key)) return Results.Json(new { error = "缺少文件标识" }, statusCode: 400);
    return Results.Ok(transcodes.Remove(req.Key!, req.DeleteFile));
});

// ---- 剧集评分（按用户隔离，1~5 星） ----
api.MapGet("/ratings", (HttpContext ctx) =>
{
    var user = CurrentUser(ctx);
    if (user == null) return Results.Unauthorized();
    return Results.Ok(store.Ratings(user.Id));
});

api.MapPost("/ratings", (RatingReq req, HttpContext ctx) =>
{
    var user = CurrentUser(ctx);
    if (user == null) return Results.Unauthorized();
    if (string.IsNullOrWhiteSpace(req.SeriesId))
        return Results.Json(new { error = "缺少剧集 ID" }, statusCode: 400);
    store.SetRating(user.Id, req.SeriesId, req.Stars);
    return Results.Ok(new { ratings = store.Ratings(user.Id) });
});

// ---- 播放历史（按用户隔离） ----
api.MapGet("/history", (HttpContext ctx) =>
{
    var user = CurrentUser(ctx);
    if (user == null) return Results.Unauthorized();
    return Results.Ok(store.GetHistory(user.Id));
});

api.MapPost("/history", (ProgressReq req, HttpContext ctx) =>
{
    var user = CurrentUser(ctx);
    if (user == null) return Results.Unauthorized();
    if (string.IsNullOrWhiteSpace(req.SeriesId) || string.IsNullOrWhiteSpace(req.EpisodeLabel))
        return Results.Json(new { error = "缺少剧集或选集信息" }, statusCode: 400);
    store.SaveProgress(user.Id, new ProgressRecord
    {
        CategoryId = req.CategoryId ?? "",
        SeriesId = req.SeriesId,
        SeriesName = req.SeriesName ?? "",
        EpisodeLabel = req.EpisodeLabel,
        Position = Math.Max(0, req.Position),
        Duration = Math.Max(0, req.Duration),
        UpdatedAt = DateTime.UtcNow
    });
    return Results.Ok(new { message = "已记录" });
});

api.MapDelete("/history", (HttpContext ctx) =>
{
    var user = CurrentUser(ctx);
    if (user == null) return Results.Unauthorized();
    store.ClearHistory(user.Id);
    return Results.Ok(new { message = "播放历史已清空" });
});

// ---- TVBox / 影视仓库 MacCMS 接口 ----
app.MapGet("/local.json", (HttpContext ctx) =>
{
    if (CurrentUser(ctx) == null)
        return Results.Json(new { error = "未授权，请在 TVBox 配置地址中附带 token" }, statusCode: 401);
    var baseUrl = $"{ctx.Request.Scheme}://{ctx.Request.Host}";
    var series = library.Scan(baseUrl, ExtractToken(ctx));
    var ac = ctx.Request.Query["ac"].ToString();
    var wd = ctx.Request.Query["wd"].ToString();
    var ids = ctx.Request.Query["ids"].ToString();
    int? typeId = int.TryParse(ctx.Request.Query["type_id"], out var tid) && tid > 0 ? tid : null;
    int.TryParse(ctx.Request.Query["pg"], out var page); if (page < 1) page = 1;
    int.TryParse(ctx.Request.Query["limit"], out var limit); if (limit < 1 || limit > 999) limit = 100;
    var resp = library.ToVodResponse(series, ac == "search" ? wd : "", ids, typeId, page, limit);
    if (ac == "class") { resp.list.Clear(); resp.total = 0; }
    return Results.Json(resp);
});

// ---- 视频流 / 海报（支持 Range） ----
app.MapGet("/media/{**path}", (string path, HttpContext ctx) =>
{
    if (CurrentUser(ctx) == null) return Results.Unauthorized();
    var full = library.ResolveMediaPath(path);
    if (full == null) return Results.NotFound();
    return Results.File(full, LibraryService.ContentTypeOf(full), enableRangeProcessing: true);
});

// ---- 嵌入式 Web 页面 ----
var assets = new WebAssets(Assembly.GetExecutingAssembly());
app.MapGet("/", async (HttpContext ctx) =>
{
    ctx.Response.ContentType = "text/html; charset=utf-8";
    await ctx.Response.WriteAsync(assets.Get("index.html") ?? "<h1>缺少前端资源</h1>");
});
app.MapGet("/{file}", (string file) =>
{
    var content = assets.Get(file);
    if (content == null) return Results.NotFound();
    var contentType = file.EndsWith(".js") ? "application/javascript; charset=utf-8"
        : file.EndsWith(".css") ? "text/css; charset=utf-8" : "text/plain; charset=utf-8";
    return Results.Content(content, contentType);
});

// ---- 局域网 UDP 广播发现（供 Android TV 客户端自动找到服务端） ----
var discoverArg = args.FirstOrDefault(a => a.StartsWith("--discover-port=", StringComparison.OrdinalIgnoreCase));
var discoverPort = discoverArg != null && int.TryParse(discoverArg.Split('=')[1], out var dp) ? dp
    : int.TryParse(Environment.GetEnvironmentVariable("DISCOVER_PORT"), out var edp) ? edp
    : int.TryParse(builder.Configuration["Server:DiscoverPort"], out var cdp) ? cdp : 8898;

if (discoverPort > 0)
{
    _ = Task.Run(async () =>
    {
        try
        {
            using var udp = new UdpClient(new IPEndPoint(IPAddress.Any, discoverPort));
            udp.EnableBroadcast = true;
            var serverId = Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes($"{Environment.MachineName}:{port}:{LocalIp()}")))[..16];
            var serverName = $"TVSrv ({Environment.MachineName})";
            while (true)
            {
                try
                {
                    var res = await udp.ReceiveAsync();
                    var request = Encoding.UTF8.GetString(res.Buffer);
                    if (!request.Contains("TVSRV_DISCOVER", StringComparison.OrdinalIgnoreCase)) continue;
                    var host = LocalIpForPeer(res.RemoteEndPoint.Address);
                    var payload = JsonSerializer.Serialize(new
                    {
                        name = serverName,
                        id = serverId,
                        address = $"http://{host}:{port}",
                        port
                    });
                    await udp.SendAsync(Encoding.UTF8.GetBytes(payload), res.RemoteEndPoint);
                    Console.WriteLine($"[发现] 请求方 {res.RemoteEndPoint.Address} -> 返回 {host}:{port}");
                }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { await Task.Delay(500); }
                catch (Exception) { /* 发现包异常不影响主服务 */ }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  [警告] UDP 发现监听 {discoverPort} 启动失败：{ex.Message}");
        }
    });
}

var ip = LocalIp();
Console.WriteLine();
Console.WriteLine("====================================================");
Console.WriteLine(" TVSrv 服务已启动");
Console.WriteLine($" 本机访问:   http://127.0.0.1:{port}");
Console.WriteLine($" 局域网访问: http://{ip}:{port}  (电视/手机/其他电脑)");
if (discoverPort > 0)
    Console.WriteLine($" 自动发现:   UDP {discoverPort}  (Android TV 客户端免输地址)");
Console.WriteLine($" 数据目录:   {Path.GetDirectoryName(store.UsersPath)}");
Console.WriteLine($" 自动封面:   {(CoverService.Available ? "ffmpeg 就绪" : "未找到 ffmpeg（自动生成封面不可用）")}");
Console.WriteLine($" TV 转码:    {(TranscodeService.Available ? "ffmpeg 就绪" : "未找到 ffmpeg（TV 兼容版转码不可用）")}");
Console.WriteLine(" 默认管理员账号密码见同目录 appsettings.json（首次启动生效）");
Console.WriteLine(" 按 Ctrl+C 停止服务");
Console.WriteLine("====================================================");
Console.WriteLine();

app.Run();

public sealed record LoginReq(string? Username, string? Password);
public sealed record ChangePwdReq(string? OldPassword, string? NewPassword);
public sealed record ConfigReq(List<LibraryCategory>? Categories, string? RangeMode, string? MediaRoot);
public sealed record CreateUserReq(string? Username, string? Password, bool IsAdmin);
public sealed record MetaReq(string? CategoryId, string? FolderName, string? MetaPath, string? Title, string? Plot);
public sealed record CoverSuggestReq(string? CategoryId, string? FolderName, string? MetaPath, int? Seed);
public sealed record DeleteSeriesReq(string? CategoryId, string? FolderName, string? MetaPath);
public sealed record DeleteEpisodeReq(string? CategoryId, string? FolderName, string? MetaPath, string? EpisodeFile, string? EpisodeLabel);
public sealed record CoverPreviewReq(string? CategoryId, string? FolderName, string? MetaPath, string? Batch, int Index);
public sealed record CoverApplyReq(string? CategoryId, string? FolderName, string? MetaPath, string? Batch, int Index);
public sealed record ProgressReq(string? CategoryId, string? SeriesId, string? SeriesName,
    string? EpisodeLabel, double Position, double Duration);
public sealed record RatingReq(string? SeriesId, int Stars);
public sealed record TranscodeEnqueueReq(List<string>? Keys, string? Key);
public sealed record TranscodeKeyReq(string? Key);
public sealed record TranscodeRemoveReq(string? Key, bool DeleteFile = true);

public sealed class WebAssets
{
    private readonly Dictionary<string, string> _map = new(StringComparer.OrdinalIgnoreCase);

    public WebAssets(Assembly asm)
    {
        foreach (var name in asm.GetManifestResourceNames())
        {
            if (!name.Contains(".Web.", StringComparison.OrdinalIgnoreCase)) continue;
            var idx = name.LastIndexOf(".Web.", StringComparison.OrdinalIgnoreCase);
            var fileName = name[(idx + 5)..];
            using var reader = new StreamReader(asm.GetManifestResourceStream(name)!, Encoding.UTF8);
            _map[fileName] = reader.ReadToEnd();
        }
    }

    public string? Get(string file) => _map.TryGetValue(file, out var s) ? s : null;
}
