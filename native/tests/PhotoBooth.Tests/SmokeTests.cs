using Microsoft.Data.Sqlite;
using PhotoBooth.App;
using PhotoBooth.Core;
using Xunit;

namespace PhotoBooth.Tests;

public sealed class SmokeTests
{
    [Fact]
    public void SupportedImageExtensions_MatchLegacyWhitelist()
    {
        Assert.True(Constants.IsSupportedImage("IMG_0001.HEIC"));
        Assert.True(Constants.IsSupportedImage("photo.jpg"));
        Assert.True(Constants.IsSupportedImage("pic.avif"));
        Assert.False(Constants.IsSupportedImage("video.mp4"));
    }

    [Fact]
    public void FatalErrorMessage_IdentifiesDataAccessBlockAndIncludesLogPath()
    {
        var sqliteEx = new SqliteException("SQLite Error 14: 'unable to open database file'.", 14);
        Assert.True(Program.IsDataAccessBlocked(sqliteEx));
        var msg = Program.BuildFatalErrorMessage(sqliteEx, @"C:\Temp\crash.log");
        Assert.Contains("完整性级别", msg);
        Assert.Contains("安全软件", msg);
        Assert.Contains(@"C:\Temp\crash.log", msg);

        var wrapped = new InvalidOperationException("init failed", new UnauthorizedAccessException("denied"));
        Assert.True(Program.IsDataAccessBlocked(wrapped));

        var other = new InvalidOperationException("boom");
        Assert.False(Program.IsDataAccessBlocked(other));
        var otherMsg = Program.BuildFatalErrorMessage(other, null);
        Assert.Contains("InvalidOperationException: boom", otherMsg);
        Assert.Contains("写入失败", otherMsg);
    }
}
