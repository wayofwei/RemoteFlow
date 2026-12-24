using System.Security.Cryptography;
using System.Text;

namespace RemoteFlow;

/// <summary>本机配置，保存在 %APPDATA%\RemoteFlow\config.ini</summary>
public sealed class AppConfig
{
    public string RelayHost { get; set; } = "127.0.0.1";
    public int RelayPort { get; set; } = 9800;
    public string Password { get; set; } = RandomPassword();
    public int DirectPort { get; set; } = 9900;
    public int MaxWidth { get; set; } = 1600;
    public int Quality { get; set; } = 60;
    public int Fps { get; set; } = 15;

    public string DeviceName { get; set; } = Environment.MachineName;

    public static string ConfigDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "RemoteFlow");

    public static string ConfigPath => Path.Combine(ConfigDir, "config.ini");

    public static string RandomPassword()
    {
        // 8 位数字，使用加密随机数（协议 v2 下密码不上线，8 位以上可抵御离线穷举）
        return RandomNumberGenerator.GetInt32(10000000, 100000000).ToString();
    }

    public static AppConfig Load()
    {
        var cfg = new AppConfig();
        try
        {
            if (!File.Exists(ConfigPath)) return cfg;
            foreach (var raw in File.ReadAllLines(ConfigPath, Encoding.UTF8))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith('#') || line.StartsWith(';')) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string k = line[..eq].Trim();
                string v = line[(eq + 1)..].Trim();
                switch (k.ToLowerInvariant())
                {
                    case "relayhost": if (v.Length > 0) cfg.RelayHost = v; break;
                    case "relayport": if (int.TryParse(v, out int rp) && rp is > 0 and < 65536) cfg.RelayPort = rp; break;
                    case "password": if (v.Length is >= 4 and <= 32) cfg.Password = v; break;
                    case "directport": if (int.TryParse(v, out int dp) && dp is > 0 and < 65536) cfg.DirectPort = dp; break;
                    case "maxwidth": if (int.TryParse(v, out int mw) && mw is >= 320 and <= 7680) cfg.MaxWidth = mw; break;
                    case "quality": if (int.TryParse(v, out int q) && q is >= 20 and <= 95) cfg.Quality = q; break;
                    case "fps": if (int.TryParse(v, out int f) && f is >= 1 and <= 30) cfg.Fps = f; break;
                }
            }
        }
        catch
        {
            // 配置损坏时使用默认值
        }
        return cfg;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(ConfigDir);
            var sb = new StringBuilder();
            sb.AppendLine("# RemoteFlow 配置文件");
            sb.AppendLine("RelayHost=" + RelayHost);
            sb.AppendLine("RelayPort=" + RelayPort);
            sb.AppendLine("Password=" + Password);
            sb.AppendLine("DirectPort=" + DirectPort);
            sb.AppendLine("MaxWidth=" + MaxWidth);
            sb.AppendLine("Quality=" + Quality);
            sb.AppendLine("Fps=" + Fps);
            File.WriteAllText(ConfigPath, sb.ToString(), Encoding.UTF8);
        }
        catch
        {
            // 保存失败不影响运行
        }
    }
}