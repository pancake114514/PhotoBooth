using System.Security.Cryptography;
using System.Text;

namespace PhotoBooth.Core.Services;

public static class ThumbPaths
{
    /// <summary>
    /// 与 Electron 版 thumbFileName(filePath) 完全一致：SHA-1(UTF-8 绝对路径) + ".jpg"
    /// </summary>
    public static string ComputeThumbFileName(string filePath)
    {
        var bytes = Encoding.UTF8.GetBytes(filePath);
        var hash = SHA1.HashData(bytes);
        return Convert.ToHexStringLower(hash) + ".jpg";
    }

    public static string ComputePreviewFileName(string filePath)
    {
        var thumb = ComputeThumbFileName(filePath);
        return thumb[..^4] + "-pv.jpg";
    }
}
