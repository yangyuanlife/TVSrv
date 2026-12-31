using System.IO.Compression;
using System.Text;

namespace TVSrv;

/// <summary>
/// 剧名拼音首字母检索：基于 GB2312 汉字拼音序生成的内嵌索引（覆盖一级+二级共 6756 常用汉字），
/// 跨平台零外部依赖。支持中文原名直搜与拼音首字母子串搜（如「西游记」→ xyj）。
/// </summary>
public static class Pinyin
{
    private static readonly string TableGz =
        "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";

    private static readonly byte[] Table = LoadTable();

    private static byte[] LoadTable()
    {
        var gz = Convert.FromBase64String(TableGz);
        using var input = new MemoryStream(gz);
        using var gzip = new GZipStream(input, CompressionMode.Decompress);
        using var output = new MemoryStream(0xA006);
        gzip.CopyTo(output);
        return output.ToArray();
    }

    /// <summary>返回文本的拼音首字母串；未知汉字忽略，英文字母与数字保留小写。</summary>
    public static string Initials(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is >= '\u4E00' and <= '\u9FA5')
            {
                var v = Table[c - 0x4E00];
                if (v != (byte)'0') sb.Append((char)v);
            }
            else if (char.IsAsciiLetterOrDigit(c))
            {
                sb.Append(char.ToLowerInvariant(c));
            }
        }
        return sb.ToString();
    }

    /// <summary>剧名是否匹配关键词：原名包含，或拼音首字母包含。</summary>
    public static bool Matches(string? name, string? keyword)
    {
        if (string.IsNullOrWhiteSpace(keyword)) return true;
        if (string.IsNullOrEmpty(name)) return false;
        var q = keyword.Trim();
        if (name.Contains(q, StringComparison.OrdinalIgnoreCase)) return true;
        var qNorm = new string(q.Where(char.IsAsciiLetterOrDigit).ToArray()).ToLowerInvariant();
        return qNorm.Length > 0 && Initials(name).Contains(qNorm, StringComparison.Ordinal);
    }
}
