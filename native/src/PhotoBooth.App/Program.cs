using System.Text;
using Avalonia;
using Microsoft.Data.Sqlite;
using PhotoBooth.Core;
using PhotoBooth.Windows;

namespace PhotoBooth.App;

internal static class Program
{
    private const long MaxCrashLogBytes = 256 * 1024;
    private static int _fatalHandled;

    [STAThread]
    public static void Main(string[] args)
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.IsTerminating && e.ExceptionObject is Exception ex)
            {
                HandleFatalException(ex);
            }
        };

        try
        {
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            HandleFatalException(ex);
            Environment.ExitCode = 1;
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .With(new SkiaOptions
            {
                // 容纳全库 64px RGB565 图集页（2 万张 ≈ 160MB）+ 首屏 384px 高清纹理+Mipmap，确保狂拖与首屏零纹理颠簸
                MaxGpuResourceSizeBytes = 512L * 1024 * 1024
            })
            .LogToTrace();

    private static void HandleFatalException(Exception ex)
    {
        if (Interlocked.Exchange(ref _fatalHandled, 1) != 0) return;

        var logPath = TryWriteCrashLog(ex);
        var message = BuildFatalErrorMessage(ex, logPath);
        try
        {
            Console.Error.WriteLine(message);
            Console.Error.WriteLine(ex);
        }
        catch { }

        WinShellService.ShowErrorMessageBox("PhotoBooth 启动失败", message);
    }

    internal static string BuildFatalErrorMessage(Exception ex, string? logPath)
    {
        var logLine = string.IsNullOrEmpty(logPath)
            ? "崩溃日志：（写入失败）"
            : $"崩溃日志：{logPath}";

        if (IsDataAccessBlocked(ex))
        {
            var dataDir = Constants.GetDefaultUserDataDir();
            return
                $"无法访问或写入应用数据目录，导致 PhotoBooth 启动失败：\n{dataDir}\n\n" +
                "常见原因：\n" +
                "1. 当前目录或程序文件受权限/完整性级别限制（如处于沙箱或低完整性目录），无法写入用户数据目录；\n" +
                "2. 安全软件拦截了程序创建数据库文件（如 photobooth.db-wal）；\n" +
                "3. 数据库文件正被其他程序占用，或当前账户缺少写入权限。\n\n" +
                "建议排查：\n" +
                "• 确认程序不在低完整性或受限目录中运行，或检查安全软件拦截日志；\n" +
                "• 关闭可能占用 photobooth.db 的其他进程后重试。\n\n" +
                $"错误详情：{ex.Message}\n" +
                logLine;
        }

        return
            "PhotoBooth 运行时遇到未预期的致命错误，程序即将退出。\n\n" +
            $"错误详情：{ex.GetType().Name}: {ex.Message}\n" +
            logLine;
    }

    internal static bool IsDataAccessBlocked(Exception ex)
    {
        for (var cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is UnauthorizedAccessException) return true;
            if (cur is SqliteException sq && sq.SqliteErrorCode == 14) return true;
        }
        return false;
    }

    private static string? TryWriteCrashLog(Exception ex)
    {
        var candidates = new List<string>();
        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!string.IsNullOrWhiteSpace(localAppData))
            {
                candidates.Add(Path.Combine(localAppData, "photobooth", "crash.log"));
            }
        }
        catch { }

        try
        {
            candidates.Add(Path.Combine(Path.GetTempPath(), "photobooth-crash.log"));
        }
        catch { }

        try
        {
            if (!string.IsNullOrWhiteSpace(AppContext.BaseDirectory))
            {
                candidates.Add(Path.Combine(AppContext.BaseDirectory, "photobooth-crash.log"));
            }
        }
        catch { }

        var payload = FormatCrashLogEntry(ex);
        foreach (var path in candidates)
        {
            try
            {
                var dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                if (File.Exists(path) && new FileInfo(path).Length > MaxCrashLogBytes)
                {
                    File.WriteAllText(path, payload, Encoding.UTF8);
                }
                else
                {
                    File.AppendAllText(path, payload, Encoding.UTF8);
                }
                return path;
            }
            catch
            {
                // 当前候选目录不可写时自动回退到下一个路径
            }
        }
        return null;
    }

    private static string FormatCrashLogEntry(Exception ex)
    {
        var sb = new StringBuilder();
        sb.AppendLine("========================================");
        sb.AppendLine($"Time: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"Process: {Environment.ProcessPath ?? "unknown"}");
        sb.AppendLine($"Version: {typeof(Program).Assembly.GetName().Version}");
        sb.AppendLine($"DataDir: {Constants.GetDefaultUserDataDir()}");
        if (ex is SqliteException sq)
        {
            sb.AppendLine($"SQLite: Code={sq.SqliteErrorCode}, Extended={sq.SqliteExtendedErrorCode}");
        }
        sb.AppendLine(ex.ToString());
        sb.AppendLine();
        return sb.ToString();
    }
}
