using System.Text;

namespace RemoteFlow;

/// <summary>轻量运行诊断日志，写入 %APPDATA%\RemoteFlow\diagnostics.log（仅在启动/异常时少量写入）。</summary>
public static class Diag
{
    private static readonly object Gate = new();

    public static string LogPath => Path.Combine(AppConfig.ConfigDir, "diagnostics.log");

    public static void Log(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(AppConfig.ConfigDir);
                var fi = new FileInfo(LogPath);
                if (fi.Exists && fi.Length > 512 * 1024) fi.Delete();
                File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}", Encoding.UTF8);
            }
        }
        catch
        {
            // 日志失败不影响主流程
        }
    }
}