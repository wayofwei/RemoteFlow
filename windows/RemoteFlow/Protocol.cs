using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace RemoteFlow;

/// <summary>协议常量与帧负载编解码（与 docs/协议与架构.md 一致）</summary>
public static class MsgType
{
    public const byte Auth = 0x01;
    public const byte AuthResult = 0x02;
    public const byte Challenge = 0x03;
    public const byte VideoFrame = 0x10;
    public const byte ScreenInfo = 0x11;
    public const byte MouseMove = 0x20;
    public const byte MouseButton = 0x21;
    public const byte MouseWheel = 0x22;
    public const byte KeyEvent = 0x23;
    public const byte Touch = 0x24;
    public const byte TextInput = 0x25;
    public const byte NavAction = 0x26;
    public const byte Ping = 0x40;
    public const byte Pong = 0x41;
    public const byte Control = 0x42;
}

public sealed class Frame
{
    public byte Type;
    public byte[] Payload = Array.Empty<byte>();
}

/// <summary>阻塞式帧读写器，写操作线程安全。</summary>
public sealed class FrameStream
{
    public const int MaxPayload = 8 * 1024 * 1024;

    private readonly Stream _stream;
    private readonly object _writeLock = new();

    public FrameStream(Stream stream) => _stream = stream;

    /// <summary>读取一帧；对端正常关闭返回 null。读取超时/异常由调用方处理。</summary>
    public Frame? ReadFrame()
    {
        int first = _stream.ReadByte();
        if (first < 0) return null;

        byte[] lenBuf = new byte[4];
        ReadExactly(lenBuf, 4);
        uint len = BinaryPrimitives.ReadUInt32BigEndian(lenBuf);
        if (len > MaxPayload) throw new InvalidDataException("帧长度非法：" + len);

        var payload = new byte[len];
        if (len > 0) ReadExactly(payload, (int)len);
        return new Frame { Type = (byte)first, Payload = payload };
    }

    private void ReadExactly(byte[] buffer, int count)
    {
        int off = 0;
        while (off < count)
        {
            int n = _stream.Read(buffer, off, count - off);
            if (n <= 0) throw new EndOfStreamException();
            off += n;
        }
    }

    public void WriteFrame(byte type, ReadOnlySpan<byte> payload)
    {
        if (payload.Length > MaxPayload) throw new InvalidDataException("帧过大");
        Span<byte> header = stackalloc byte[5];
        header[0] = type;
        BinaryPrimitives.WriteUInt32BigEndian(header[1..], (uint)payload.Length);
        lock (_writeLock)
        {
            _stream.Write(header);
            if (!payload.IsEmpty) _stream.Write(payload);
            _stream.Flush();
        }
    }

    public void WriteFrame(byte type) => WriteFrame(type, ReadOnlySpan<byte>.Empty);

    public Socket? Socket => _stream is NetworkStream ns ? ns.Socket : null;
}

public static class Payload
{
    private static readonly JsonSerializerOptions JsonOpts = new() { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static byte[] Json(object obj) => Encoding.UTF8.GetBytes(JsonSerializer.Serialize(obj, JsonOpts));

    public static string JsonString(byte[] payload) => Encoding.UTF8.GetString(payload);

    // ---------- 鉴权（协议 v2：挑战应答，密码不上线） ----------
    public static byte[] AuthHello(string nonceB64) => Json(new { v = 2, nonce = nonceB64 });
    public static byte[] AuthProof(string proofB64) => Json(new { v = 2, proof = proofB64 });
    public static byte[] Challenge(string saltB64, string nonceB64) => Json(new { v = 2, salt = saltB64, nonce = nonceB64 });
    public static byte[] AuthResult(bool ok, string reason, int width = 0, int height = 0, string name = "", string proof = "")
        => Json(new { ok, reason, width, height, name, proof });
    public static byte[] ScreenInfo(int width, int height) => Json(new { width, height });

    // ---------- 视频 ----------
    public static byte[] VideoFrame(int width, int height, byte[] jpeg)
    {
        var buf = new byte[9 + jpeg.Length];
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(0, 4), width);
        BinaryPrimitives.WriteInt32BigEndian(buf.AsSpan(4, 4), height);
        buf[8] = 1; // codec: JPEG
        Buffer.BlockCopy(jpeg, 0, buf, 9, jpeg.Length);
        return buf;
    }

    public static bool TryParseVideo(byte[] payload, out int width, out int height, out byte codec, out int dataOffset)
    {
        width = height = dataOffset = 0;
        codec = 0;
        if (payload.Length < 9) return false;
        width = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(0, 4));
        height = BinaryPrimitives.ReadInt32BigEndian(payload.AsSpan(4, 4));
        codec = payload[8];
        dataOffset = 9;
        return width > 0 && height > 0;
    }

    // ---------- 鼠标/键盘/触摸 ----------
    public static byte[] MouseMove(ushort x, ushort y)
    {
        var b = new byte[4];
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(0, 2), x);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2, 2), y);
        return b;
    }

    public static byte[] MouseButton(byte button, bool down, ushort x, ushort y)
    {
        var b = new byte[6];
        b[0] = button;
        b[1] = (byte)(down ? 1 : 0);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2, 2), x);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(4, 2), y);
        return b;
    }

    public static byte[] MouseWheel(short delta, ushort x, ushort y)
    {
        var b = new byte[6];
        BinaryPrimitives.WriteInt16BigEndian(b.AsSpan(0, 2), delta);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2, 2), x);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(4, 2), y);
        return b;
    }

    public static byte[] KeyEvent(ushort vk, ushort scan, bool down, bool extended)
    {
        var b = new byte[5];
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(0, 2), vk);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(2, 2), scan);
        b[4] = (byte)((down ? 1 : 0) | (extended ? 2 : 0));
        return b;
    }

    public static byte[] Touch(byte action, ushort x, ushort y)
    {
        var b = new byte[5];
        b[0] = action;
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(1, 2), x);
        BinaryPrimitives.WriteUInt16BigEndian(b.AsSpan(3, 2), y);
        return b;
    }

    public static byte[] TextInput(string text) => Encoding.UTF8.GetBytes(text);

    public static byte[] NavAction(byte action) => new[] { action };

    public static byte[] Ping(long timestampMs)
    {
        var b = new byte[8];
        BinaryPrimitives.WriteInt64BigEndian(b, timestampMs);
        return b;
    }

    public static byte[] Pong(long timestampMs) => Ping(timestampMs);

    public static bool TryReadInt64(byte[] payload, out long value)
    {
        value = 0;
        if (payload.Length < 8) return false;
        value = BinaryPrimitives.ReadInt64BigEndian(payload);
        return true;
    }
}