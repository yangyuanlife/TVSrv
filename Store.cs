using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace TVSrv;

public sealed class UserRecord
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Username { get; set; } = "";
    public string Salt { get; set; } = "";
    public string PasswordHash { get; set; } = "";
    public bool IsAdmin { get; set; }
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
}

public sealed class LibraryCategory
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    /// <summary>auto | series | videos（默认 auto，自动识别剧集目录或视频文件）</summary>
    public string Mode { get; set; } = "auto";
}

public sealed class ServerConfig
{
    public string MediaRoot { get; set; } = ""; // 旧版单目录配置，加载时自动迁移
    public List<LibraryCategory> Categories { get; set; } = new();
    public string RangeMode { get; set; } = "single"; // single | expand
}

public sealed class ProgressRecord
{
    public string CategoryId { get; set; } = "";
    public string SeriesId { get; set; } = "";
    public string SeriesName { get; set; } = "";
    public string EpisodeLabel { get; set; } = "";
    public double Position { get; set; }
    public double Duration { get; set; }
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}

/// <summary>TV 兼容版转码记录：Key = 分类ID/分类内相对路径，与原始视频一一对应。</summary>
public sealed class TranscodeItem
{
    public string Key { get; set; } = "";
    public string CategoryId { get; set; } = "";
    public string CategoryName { get; set; } = "";
    public string RelativePath { get; set; } = "";
    public string OutputRelativePath { get; set; } = "";
    /// <summary>pending | queued | running | done | failed</summary>
    public string Status { get; set; } = "pending";
    public double Progress { get; set; }
    public string Error { get; set; } = "";
    public List<string> Reasons { get; set; } = new();
    public string Codec { get; set; } = "";
    public string PixFmt { get; set; } = "";
    public string AudioCodec { get; set; } = "";
    public double BitrateMbps { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public double DurationSec { get; set; }
    public long SourceBytes { get; set; }
    public long OutputBytes { get; set; }
    public long SourceMtime { get; set; }
    public DateTime? UpdatedAt { get; set; }
    public DateTime? FinishedAt { get; set; }
}

public sealed class Store
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    private readonly object _lock = new();
    private readonly string _dataDir;
    private List<UserRecord> _users = new();
    private ServerConfig _config = new();
    private byte[] _secret = Array.Empty<byte>();
    private Dictionary<string, Dictionary<string, ProgressRecord>> _history = new();
    private Dictionary<string, Dictionary<string, int>> _ratings = new();
    private Dictionary<string, TranscodeItem> _transcodes = new(StringComparer.Ordinal);

    public string UsersPath => Path.Combine(_dataDir, "users.json");
    public string ConfigPath => Path.Combine(_dataDir, "config.json");
    public string SecretPath => Path.Combine(_dataDir, "secret.key");
    public string HistoryPath => Path.Combine(_dataDir, "history.json");
    public string RatingsPath => Path.Combine(_dataDir, "ratings.json");
    public string TranscodesPath => Path.Combine(_dataDir, "transcodes.json");
    public string AdminPasswordPath => Path.Combine(_dataDir, "admin-password.txt");

    public Store(IConfiguration cfg, string? dataDirOverride = null)
    {
        var configured = dataDirOverride ?? cfg["Server:DataDir"] ?? "data";
        _dataDir = Path.IsPathRooted(configured)
            ? configured
            : Path.Combine(AppContext.BaseDirectory, configured);
        Directory.CreateDirectory(_dataDir);
        Load();
        EnsureAdmin(cfg["Admin:Username"] ?? "admin", cfg["Admin:Password"]);
    }

    private void Load()
    {
        lock (_lock)
        {
            if (File.Exists(UsersPath))
            {
                try
                {
                    _users = JsonSerializer.Deserialize<List<UserRecord>>(
                        File.ReadAllText(UsersPath, Encoding.UTF8), JsonOpts) ?? new();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[警告] 读取 users.json 失败: {ex.Message}");
                }
            }
            if (File.Exists(ConfigPath))
            {
                try
                {
                    _config = JsonSerializer.Deserialize<ServerConfig>(
                        File.ReadAllText(ConfigPath, Encoding.UTF8), JsonOpts) ?? new();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[警告] 读取 config.json 失败: {ex.Message}");
                }
            }
            if (File.Exists(SecretPath))
            {
                _secret = Convert.FromBase64String(File.ReadAllText(SecretPath, Encoding.UTF8).Trim());
            }
            else
            {
                _secret = RandomNumberGenerator.GetBytes(32);
                File.WriteAllText(SecretPath, Convert.ToBase64String(_secret), Encoding.UTF8);
            }
            if (File.Exists(HistoryPath))
            {
                try
                {
                    _history = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, ProgressRecord>>>(
                        File.ReadAllText(HistoryPath, Encoding.UTF8), JsonOpts) ?? new();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[警告] 读取 history.json 失败: {ex.Message}");
                }
            }
            if (File.Exists(RatingsPath))
            {
                try
                {
                    _ratings = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, int>>>(
                        File.ReadAllText(RatingsPath, Encoding.UTF8), JsonOpts) ?? new();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[警告] 读取 ratings.json 失败: {ex.Message}");
                }
            }

            if (File.Exists(TranscodesPath))
            {
                try
                {
                    _transcodes = JsonSerializer.Deserialize<Dictionary<string, TranscodeItem>>(
                        File.ReadAllText(TranscodesPath, Encoding.UTF8), JsonOpts) ?? new();
                }
                catch (Exception ex)
                {
                    Console.WriteLine($"[警告] 读取 transcodes.json 失败: {ex.Message}");
                }
            }

            // 旧版单目录配置迁移为一个分类
            if (_config.Categories.Count == 0 && !string.IsNullOrWhiteSpace(_config.MediaRoot))
            {
                _config.Categories.Add(new LibraryCategory
                {
                    Id = "default", Name = "默认剧集", Path = _config.MediaRoot
                });
                SaveConfigLocked();
            }
            _config.MediaRoot = "";
        }
    }

    private void EnsureAdmin(string username, string? configuredPassword)
    {
        lock (_lock)
        {
            if (_users.Count > 0) return;
            if (string.IsNullOrWhiteSpace(username))
                throw new InvalidOperationException("请在 appsettings.json 中配置 Admin:Username");

            bool generated = string.IsNullOrEmpty(configuredPassword);
            var password = generated ? GenerateAdminPassword() : configuredPassword!;
            var (salt, hash) = Auth.HashPassword(password);
            _users.Add(new UserRecord
            {
                Username = username,
                Salt = salt,
                PasswordHash = hash,
                IsAdmin = true
            });
            SaveUsersLocked();

            Console.WriteLine($"[初始化] 已创建管理员账号：{username}");
            if (generated)
            {
                File.WriteAllText(AdminPasswordPath,
                    $"TVSrv 管理员初始密码（建议登录后立即修改）{Environment.NewLine}" +
                    $"用户名：{username}{Environment.NewLine}" +
                    $"密码：{password}{Environment.NewLine}", new UTF8Encoding(false));
                Console.WriteLine($"[初始化] 初始密码：{password}");
                Console.WriteLine($"[初始化] 已保存至：{AdminPasswordPath}（请妥善保管，登录后可在“修改密码”中更改）");
            }
            else
            {
                Console.WriteLine("[初始化] 密码来自 appsettings.json 的 Admin:Password");
            }
        }
    }

    private static string GenerateAdminPassword()
    {
        const string alphabet = "ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz23456789";
        var chars = new char[16];
        for (int i = 0; i < chars.Length; i++)
            chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
        return new string(chars);
    }

    private void SaveUsersLocked()
    {
        File.WriteAllText(UsersPath, JsonSerializer.Serialize(_users, JsonOpts), new UTF8Encoding(false));
    }

    private void SaveConfigLocked()
    {
        File.WriteAllText(ConfigPath, JsonSerializer.Serialize(_config, JsonOpts), new UTF8Encoding(false));
    }

    private void SaveHistoryLocked()
    {
        File.WriteAllText(HistoryPath, JsonSerializer.Serialize(_history, JsonOpts), new UTF8Encoding(false));
    }

    private void SaveRatingsLocked()
    {
        File.WriteAllText(RatingsPath, JsonSerializer.Serialize(_ratings, JsonOpts), new UTF8Encoding(false));
    }

    public void SaveProgress(string userId, ProgressRecord rec)
    {
        lock (_lock)
        {
            if (!_history.TryGetValue(userId, out var map))
            {
                map = new Dictionary<string, ProgressRecord>();
                _history[userId] = map;
            }
            map[rec.SeriesId + "|" + rec.EpisodeLabel] = rec;
            SaveHistoryLocked();
        }
    }

    public List<ProgressRecord> GetHistory(string userId, int limit = 30)
    {
        lock (_lock)
        {
            if (!_history.TryGetValue(userId, out var map)) return new();
            return map.Values.OrderByDescending(r => r.UpdatedAt).Take(limit).ToList();
        }
    }

    public Dictionary<string, ProgressRecord> GetSeriesProgress(string userId, string seriesId)
    {
        lock (_lock)
        {
            if (!_history.TryGetValue(userId, out var map)) return new();
            return map.Where(kv => kv.Key.StartsWith(seriesId + "|", StringComparison.Ordinal))
                      .ToDictionary(kv => kv.Key[(seriesId.Length + 1)..], kv => kv.Value);
        }
    }

    public void ClearHistory(string userId)
    {
        lock (_lock)
        {
            _history.Remove(userId);
            SaveHistoryLocked();
        }
    }

    /// <summary>删除剧集或选集后，清理所有用户对应的播放历史（key 为 seriesId|episodeLabel）。</summary>
    public void PruneHistory(string seriesId, string? episodeLabel = null)
    {
        lock (_lock)
        {
            var changed = false;
            foreach (var map in _history.Values)
            {
                var keys = map.Where(kv =>
                    kv.Key.StartsWith(seriesId + "|", StringComparison.Ordinal) &&
                    (episodeLabel == null || kv.Value.EpisodeLabel == episodeLabel))
                    .Select(kv => kv.Key).ToList();
                foreach (var k in keys) { map.Remove(k); changed = true; }
            }
            if (changed) SaveHistoryLocked();
        }
    }

    // ---- 用户评分（按用户隔离，1~5 星；0 表示取消评分） ----
    public Dictionary<string, int> Ratings(string userId)
    {
        lock (_lock)
        {
            return _ratings.TryGetValue(userId, out var map)
                ? new Dictionary<string, int>(map)
                : new Dictionary<string, int>();
        }
    }

    public void SetRating(string userId, string seriesId, int stars)
    {
        if (string.IsNullOrWhiteSpace(seriesId)) return;
        lock (_lock)
        {
            if (!_ratings.TryGetValue(userId, out var map))
            {
                map = new Dictionary<string, int>();
                _ratings[userId] = map;
            }
            if (stars >= 1 && stars <= 5) map[seriesId] = stars;
            else map.Remove(seriesId);
            SaveRatingsLocked();
        }
    }

    /// <summary>删除剧集后清理所有用户的对应评分。</summary>
    public void PruneRatings(string seriesId)
    {
        lock (_lock)
        {
            var changed = false;
            foreach (var map in _ratings.Values)
                changed |= map.Remove(seriesId);
            if (changed) SaveRatingsLocked();
        }
    }

    // ---- TV 兼容版转码状态（管理员全局共享） ----
    public Dictionary<string, TranscodeItem> LoadTranscodes()
    {
        lock (_lock)
        {
            return new Dictionary<string, TranscodeItem>(_transcodes, StringComparer.Ordinal);
        }
    }

    public void SaveTranscodes(Dictionary<string, TranscodeItem> items)
    {
        lock (_lock)
        {
            _transcodes = new Dictionary<string, TranscodeItem>(items, StringComparer.Ordinal);
            var tmp = TranscodesPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_transcodes, JsonOpts), Encoding.UTF8);
            File.Move(tmp, TranscodesPath, overwrite: true);
        }
    }

    public byte[] Secret => _secret;

    public ServerConfig GetConfig()
    {
        lock (_lock) return new ServerConfig
        {
            Categories = _config.Categories
                .Select(c => new LibraryCategory { Id = c.Id, Name = c.Name, Path = c.Path, Mode = c.Mode }).ToList(),
            RangeMode = _config.RangeMode
        };
    }

    public void UpdateConfig(List<LibraryCategory> categories, string rangeMode)
    {
        lock (_lock)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var list = new List<LibraryCategory>();
            foreach (var c in categories)
            {
                var name = (c.Name ?? "").Trim();
                var path = (c.Path ?? "").Trim();
                if (name.Length == 0 || path.Length == 0) continue;
                if (!seen.Add(name)) continue;
                var id = string.IsNullOrWhiteSpace(c.Id) || list.Any(x => x.Id == c.Id)
                    ? Guid.NewGuid().ToString("N")[..8]
                    : c.Id;
                var mode = (c.Mode ?? "auto").Trim().ToLowerInvariant();
                if (mode is not ("series" or "videos")) mode = "auto";
                list.Add(new LibraryCategory { Id = id, Name = name, Path = path, Mode = mode });
            }
            _config.Categories = list;
            _config.MediaRoot = "";
            _config.RangeMode = rangeMode == "expand" ? "expand" : "single";
            SaveConfigLocked();
        }
    }

    public UserRecord? FindUser(string username)
    {
        lock (_lock)
            return _users.FirstOrDefault(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase));
    }

    public UserRecord? FindById(string id)
    {
        lock (_lock) return _users.FirstOrDefault(u => u.Id == id);
    }

    public List<UserRecord> ListUsers()
    {
        lock (_lock)
            return _users.Select(u => new UserRecord
            {
                Id = u.Id, Username = u.Username, IsAdmin = u.IsAdmin, CreatedAt = u.CreatedAt,
                Salt = "", PasswordHash = ""
            }).ToList();
    }

    public bool VerifyPassword(string username, string password)
    {
        var u = FindUser(username);
        return u != null && Auth.VerifyPassword(password, u.Salt, u.PasswordHash);
    }

    public (bool ok, string message) CreateUser(string username, string password, bool isAdmin)
    {
        if (string.IsNullOrWhiteSpace(username) || username.Length < 2)
            return (false, "用户名至少 2 个字符");
        if (string.IsNullOrEmpty(password) || password.Length < 4)
            return (false, "密码至少 4 个字符");
        lock (_lock)
        {
            if (_users.Any(u => string.Equals(u.Username, username, StringComparison.OrdinalIgnoreCase)))
                return (false, "用户名已存在");
            var (salt, hash) = Auth.HashPassword(password);
            _users.Add(new UserRecord { Username = username.Trim(), Salt = salt, PasswordHash = hash, IsAdmin = isAdmin });
            SaveUsersLocked();
            return (true, "用户已创建");
        }
    }

    public (bool ok, string message) DeleteUser(string id, string currentUserId)
    {
        if (id == currentUserId) return (false, "不能删除当前登录的账号");
        lock (_lock)
        {
            var u = _users.FirstOrDefault(x => x.Id == id);
            if (u == null) return (false, "用户不存在");
            if (u.IsAdmin && _users.Count(x => x.IsAdmin) <= 1) return (false, "至少保留一个管理员账号");
            _users.Remove(u);
            SaveUsersLocked();
            return (true, "用户已删除");
        }
    }

    public (bool ok, string message) ChangePassword(string id, string oldPassword, string newPassword)
    {
        if (string.IsNullOrEmpty(newPassword) || newPassword.Length < 4)
            return (false, "新密码至少 4 个字符");
        lock (_lock)
        {
            var u = _users.FirstOrDefault(x => x.Id == id);
            if (u == null) return (false, "用户不存在");
            if (!Auth.VerifyPassword(oldPassword, u.Salt, u.PasswordHash))
                return (false, "原密码不正确");
            var (salt, hash) = Auth.HashPassword(newPassword);
            u.Salt = salt;
            u.PasswordHash = hash;
            SaveUsersLocked();
            return (true, "密码已更新");
        }
    }
}

public static class Auth
{
    public static (string salt, string hash) HashPassword(string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var hash = Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(password), salt, 100_000, HashAlgorithmName.SHA256, 32);
        return (Convert.ToHexString(salt), Convert.ToHexString(hash));
    }

    public static bool VerifyPassword(string password, string saltHex, string hashHex)
    {
        try
        {
            var hash = Rfc2898DeriveBytes.Pbkdf2(
                Encoding.UTF8.GetBytes(password), Convert.FromHexString(saltHex),
                100_000, HashAlgorithmName.SHA256, 32);
            return CryptographicOperations.FixedTimeEquals(hash, Convert.FromHexString(hashHex));
        }
        catch { return false; }
    }

    private static string B64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[] FromB64Url(string s)
    {
        s = s.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4) { case 2: s += "=="; break; case 3: s += "="; break; }
        return Convert.FromBase64String(s);
    }

    public static string IssueToken(Store store, UserRecord user, int days = 30)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var header = B64Url(Encoding.UTF8.GetBytes("{\"alg\":\"HS256\",\"typ\":\"JWT\"}"));
        var payloadJson = JsonSerializer.Serialize(new
        {
            uid = user.Id,
            sub = user.Username,
            iat = now,
            exp = now + days * 86400
        });
        var payload = B64Url(Encoding.UTF8.GetBytes(payloadJson));
        var signingInput = header + "." + payload;
        using var hmac = new HMACSHA256(store.Secret);
        var sig = B64Url(hmac.ComputeHash(Encoding.UTF8.GetBytes(signingInput)));
        return signingInput + "." + sig;
    }

    public static UserRecord? ValidateToken(Store store, string? token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        var parts = token.Split('.');
        if (parts.Length != 3) return null;
        try
        {
            using var hmac = new HMACSHA256(store.Secret);
            var expected = hmac.ComputeHash(Encoding.UTF8.GetBytes(parts[0] + "." + parts[1]));
            if (!CryptographicOperations.FixedTimeEquals(expected, FromB64Url(parts[2])))
                return null;
            using var doc = JsonDocument.Parse(FromB64Url(parts[1]));
            var root = doc.RootElement;
            var exp = root.GetProperty("exp").GetInt64();
            if (exp < DateTimeOffset.UtcNow.ToUnixTimeSeconds()) return null;
            var uid = root.GetProperty("uid").GetString();
            return uid == null ? null : store.FindById(uid);
        }
        catch { return null; }
    }
}
