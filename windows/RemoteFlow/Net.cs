using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace RemoteFlow;

/// <summary>TCP 连接、中继文本行握手与 JSON 小工具</summary>
public static class NetUtil
{
    public static TcpClient ConnectTcp(string host, int port, int timeoutMs = 6000)
    {
        var client = new TcpClient { NoDelay = true };
        try
        {
            var task = client.ConnectAsync(host, port);
            if (!task.Wait(timeoutMs))
                throw new TimeoutException("连接超时");
            if (task.IsFaulted)
                throw task.Exception?.GetBaseException() ?? new SocketException();
            client.ReceiveTimeout = 0;
            client.SendTimeout = 8000;
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    /// <summary>逐字节读取一行（避免缓冲吞掉后续二进制帧），返回不含换行符的文本；对端关闭返回 null。</summary>
    public static string? ReadLine(Stream stream, int maxLen = 4096)
    {
        var sb = new StringBuilder();
        while (sb.Length <= maxLen)
        {
            int b = stream.ReadByte();
            if (b < 0) return sb.Length == 0 ? null : sb.ToString();
            if (b == '\n') return sb.ToString().TrimEnd('\r');
            sb.Append((char)b);
        }
        throw new InvalidDataException("握手行过长");
    }

    public static void WriteLineJson(Stream stream, object obj)
    {
        string json = JsonSerializer.Serialize(obj);
        var bytes = Encoding.UTF8.GetBytes(json + "\n");
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush();
    }

    /// <summary>被控端：向中继注册，返回分配的 6 位连接码。</summary>
    public static string RelayRegister(TcpClient client)
    {
        var stream = client.GetStream();
        WriteLineJson(stream, new { type = "register", role = "host" });
        string? line = ReadLine(stream) ?? throw new IOException("中继未响应");
        using var doc = JsonDocument.Parse(line);
        string type = JsonUtil.GetStr(doc.RootElement, "type");
        if (type != "registered") throw new IOException(JsonUtil.GetStr(doc.RootElement, "message").Length > 0
            ? JsonUtil.GetStr(doc.RootElement, "message") : "中继注册失败");
        string code = JsonUtil.GetStr(doc.RootElement, "code");
        if (code.Length == 0) throw new IOException("中继未返回连接码");
        return code;
    }

    /// <summary>控制端：凭连接码请中继配对，失败抛出带原因的异常。</summary>
    public static void RelayConnect(TcpClient client, string code)
    {
        var stream = client.GetStream();
        WriteLineJson(stream, new { type = "connect", code });
        string? line = ReadLine(stream) ?? throw new IOException("中继未响应");
        using var doc = JsonDocument.Parse(line);
        string type = JsonUtil.GetStr(doc.RootElement, "type");
        if (type != "connected")
        {
            string msg = JsonUtil.GetStr(doc.RootElement, "message");
            throw new IOException(msg.Length > 0 ? msg : "中继配对失败");
        }
    }

    public static string GetLocalIPv4()
    {
        string fallback = "";
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up) continue;
                if (ni.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    string ip = ua.Address.ToString();
                    if (ip.StartsWith("169.254.")) continue;
                    if (ip.StartsWith("192.168.") || ip.StartsWith("10.") || ip.StartsWith("172."))
                        return ip;
                    if (fallback.Length == 0) fallback = ip;
                }
            }
        }
        catch
        {
            // 忽略
        }
        return fallback.Length > 0 ? fallback : "127.0.0.1";
    }
}

public static class JsonUtil
{
    public static string GetStr(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return "";
        return v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : v.ToString();
    }

    public static bool GetBool(JsonElement e, string name)
    {
        if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(name, out var v)) return false;
        return v.ValueKind == JsonValueKind.True || (v.ValueKind == JsonValueKind.String && bool.TryParse(v.GetString(), out bool b) && b);
    }

    public static int GetInt(JsonElement e, string name, int def = 0)
    {
        if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v))
        {
            if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out int i)) return i;
            if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out int j)) return j;
        }
        return def;
    }
}