using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Windows.Forms;

namespace RemoteFlow;

/// <summary>
/// 被控端核心：维持中继注册 + 局域网直连监听；处理鉴权、画面推流线程、输入注入。
/// 所有状态字段供 UI 计时器轮询，不直接从后台线程触碰控件。
/// </summary>
public sealed class HostManager : IDisposable
{
    private sealed class ActiveSession
    {
        public readonly object Token;
        public readonly string Channel;
        public readonly TcpClient Client;
        public readonly FrameStream Fs;
        public readonly CancellationTokenSource Cts = new();
        /// <summary>被控端→控制端方向的会话密钥（AES-256-GCM），推流线程用它加密每一帧。</summary>
        public volatile byte[]? SendKey;

        public ActiveSession(object token, string channel, TcpClient client, FrameStream fs)
        {
            Token = token;
            Channel = channel;
            Client = client;
            Fs = fs;
        }
    }

    /// <summary>一次待完成的挑战应答（同一连接同一时刻只保留最新一个）。</summary>
    private sealed class PendingAuth
    {
        public required byte[] ViewerNonce;
        public required byte[] Salt;
        public required byte[] HostNonce;
    }

    private const int MaxAuthFailures = 5;
    private const int AuthLockoutMs = 30_000;

    private readonly AppConfig _config;
    private readonly ConcurrentQueue<string> _logs = new();
    private readonly object _gate = new();
    private int _failCount;
    private long _authLockUntil;

    private CancellationTokenSource _cts = new();
    private TcpClient? _relayClient;
    private TcpListener? _directListener;
    private volatile ActiveSession? _active;
    private bool _running;

    // ---- UI 轮询的状态 ----
    public volatile string RelayStatus = "未启动";
    public volatile bool RelayOnline;
    public volatile string Code = "";
    public volatile string DirectStatus = "";
    public volatile string SessionStatus = "未启动";
    public volatile bool HasViewer;

    public HostManager(AppConfig config)
    {
        _config = config;
    }

    public string DeviceName => _config.DeviceName;
    public string RelayTarget => $"{_config.RelayHost}:{_config.RelayPort}";
    public bool IsRunning => _running;

    public string Password
    {
        get => _config.Password;
        set => _config.Password = value;
    }

    public bool TryDequeueLog(out string line) => _logs.TryDequeue(out line!);

    private void Log(string message)
    {
        _logs.Enqueue($"[{DateTime.Now:HH:mm:ss}] {message}");
        // 防止长时间运行日志无限增长
        while (_logs.Count > 500) _logs.TryDequeue(out _);
    }

    // ================= 启动 / 停止 =================
    public void Start()
    {
        lock (_gate)
        {
            if (_running) return;
            _running = true;
            _cts = new CancellationTokenSource();
        }
        var ct = _cts.Token;
        DirectStatus = "";
        RelayStatus = "正在连接中继…";
        SessionStatus = "等待控制端连接";
        HasViewer = false;
        _ = Task.Run(() => RelayLoopAsync(ct), ct);
        _ = Task.Run(() => DirectAcceptLoopAsync(ct), ct);
        Log("被控服务已启动");
        Diag.Log($"HostManager: Start, relay={_config.RelayHost}:{_config.RelayPort}, direct={_config.DirectPort}");
    }

    public void Stop()
    {
        CancellationTokenSource cts;
        TcpClient? relay;
        TcpListener? listener;
        lock (_gate)
        {
            if (!_running) return;
            _running = false;
            cts = _cts;
            relay = _relayClient;
            _relayClient = null;
            listener = _directListener;
            _directListener = null;
        }
        try { cts.Cancel(); } catch { }
        try { relay?.Close(); } catch { }
        try { listener?.Stop(); } catch { }

        var active = _active;
        if (active != null) EndSession(active.Token, "共享已停止", closeSocket: true);
        Interlocked.Exchange(ref _failCount, 0);
        Interlocked.Exchange(ref _authLockUntil, 0);

        RelayOnline = false;
        Code = "";
        RelayStatus = "共享已停止";
        DirectStatus = "";
        SessionStatus = "共享已停止";
        HasViewer = false;
        Log("被控服务已停止");
    }

    /// <summary>让中继重新分配一个连接码（断开当前中继连接，循环会自动重连）。</summary>
    public void RefreshCode()
    {
        TcpClient? relay;
        lock (_gate)
        {
            relay = _relayClient;
            _relayClient = null;
        }
        try { relay?.Close(); } catch { }
        if (_running) Log("正在刷新连接码…");
    }

    public void Dispose() => Stop();

    // ================= 中继长连接 =================
    private async Task RelayLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient? client = null;
            try
            {
                RelayStatus = "正在连接中继…";
                RelayOnline = false;
                Code = "";

                string host = _config.RelayHost;
                int port = _config.RelayPort;
                client = await Task.Run(() => NetUtil.ConnectTcp(host, port, 5000), ct);
                string code = NetUtil.RelayRegister(client);

                lock (_gate)
                {
                    if (ct.IsCancellationRequested)
                    {
                        client.Dispose();
                        break;
                    }
                    _relayClient = client;
                }

                Code = code;
                RelayOnline = true;
                RelayStatus = $"已连接中继 {RelayTarget}";
                SessionStatus = "等待控制端输入连接码";
                Log($"已连接中继 {RelayTarget}，本机连接码：{code}");
                Diag.Log($"HostManager: relay registered, code={code}");

                // 阻塞在此连接的生命周期内：可能依次服务多个控制端
                ServeConnection(client, "中继", ct);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    Log($"中继连接失败：{ex.Message}");
                    Diag.Log("HostManager: relay error: " + ex);
                }
            }
            finally
            {
                lock (_gate)
                {
                    if (ReferenceEquals(_relayClient, client)) _relayClient = null;
                }
                try { client?.Dispose(); } catch { }

                var active = _active;
                if (active != null && active.Channel == "中继")
                    EndSession(active.Token, "等待控制端连接", closeSocket: true);

                if (!ct.IsCancellationRequested)
                {
                    RelayOnline = false;
                    Code = "";
                    RelayStatus = "中继未连接，3 秒后重试";
                }
            }

            if (ct.IsCancellationRequested) break;
            try { await Task.Delay(3000, ct); } catch (OperationCanceledException) { break; }
        }
    }

    // ================= 局域网直连监听 =================
    private async Task DirectAcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpListener? listener = null;
            try
            {
                listener = new TcpListener(IPAddress.Any, _config.DirectPort);
                listener.Start();
                lock (_gate) { _directListener = listener; }
                DirectStatus = $"{NetUtil.GetLocalIPv4()}:{_config.DirectPort}";
                Log($"局域网直连监听 {DirectStatus}");

                while (!ct.IsCancellationRequested)
                {
                    TcpClient client = await listener.AcceptTcpClientAsync(ct);
                    client.NoDelay = true;
                    var accepted = client;
                    Log($"直连控制端接入：{accepted.Client.RemoteEndPoint}");
                    _ = Task.Run(() => ServeConnection(accepted, "直连", ct), ct);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    Log($"直连监听失败：{ex.Message}");
                    try { await Task.Delay(3000, ct); } catch (OperationCanceledException) { break; }
                }
            }
            finally
            {
                try { listener?.Stop(); } catch { }
                lock (_gate)
                {
                    if (ReferenceEquals(_directListener, listener)) _directListener = null;
                }
                if (!ct.IsCancellationRequested) DirectStatus = "";
            }
        }
    }

    // ================= 单条被控连接（中继或直连通用） =================
    private void ServeConnection(TcpClient client, string channel, CancellationToken ct)
    {
        FrameStream fs;
        try
        {
            fs = new FrameStream(client.GetStream());
        }
        catch
        {
            try { client.Close(); } catch { }
            return;
        }

        var token = new object();
        var socket = client.Client;
        ActiveSession? session = null;
        PendingAuth? pending = null;
        FrameCrypto.SessionKeys? keys = null;   // 鉴权通过后，本连接双向都用它加解密
        long lastViewerActivity = Environment.TickCount64;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                bool readable;
                try
                {
                    readable = socket.Poll(500_000, SelectMode.SelectRead);
                }
                catch
                {
                    break;
                }

                if (!readable)
                {
                    // 超时轮询：检查活动会话的心跳
                    var active = _active;
                    if (active != null && ReferenceEquals(active.Token, token) &&
                        Environment.TickCount64 - lastViewerActivity > 10000)
                    {
                        Log($"{channel}控制端心跳超时，结束会话");
                        EndSession(token, "等待控制端连接", closeSocket: true);
                        break;
                    }
                    continue;
                }

                Frame? frame;
                try
                {
                    frame = fs.ReadFrame();
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or EndOfStreamException or InvalidDataException)
                {
                    break;
                }
                if (frame == null) break;

                lastViewerActivity = Environment.TickCount64;

                // 鉴权通过后双向全部是 AES-GCM 密文。唯一的例外：又收到明文的 AUTH「打招呼」帧，
                // 说明中继在同一条管道上配对了一位新的控制端（旧控制端已断开）→ 结束旧会话重新握手。
                // 攻击者伪造 hello 最多只能打断会话（原本就能断网），拿不到密码，也解不开、改不了任何密文。
                if (keys != null)
                {
                    if (frame.Type == MsgType.Auth)
                    {
                        if (!IsAuthHello(frame.Payload)) break;
                        if (session != null)
                        {
                            EndSession(token, "等待控制端连接", closeSocket: false);
                            session = null;
                        }
                        keys = null;
                        pending = null;
                    }
                    else
                    {
                        byte[]? plain = FrameCrypto.Open(keys.ViewerToHost, frame.Type, frame.Payload);
                        if (plain == null)
                        {
                            Log($"{channel}收到无法校验的数据，已断开（可能被篡改）");
                            Diag.Log($"HostManager: decrypt failed, channel={channel}, type=0x{frame.Type:X2}");
                            break;
                        }
                        frame = new Frame { Type = frame.Type, Payload = plain };
                    }
                }

                bool keepGoing = true;
                try
                {
                    switch (frame.Type)
                    {
                        case MsgType.Auth:
                            keepGoing = HandleAuthV2(frame, fs, client, channel, token, ref session, ref pending, ref keys);
                            break;

                        case MsgType.Ping:
                            if (keys != null)
                                fs.WriteFrame(MsgType.Pong, FrameCrypto.Seal(keys.HostToViewer, MsgType.Pong, frame.Payload));
                            break;

                        case MsgType.Pong:
                            break;

                        default:
                            var active = _active;
                            if (session != null && keys != null && active != null && ReferenceEquals(active.Token, token))
                                HandleInput(frame);
                            break;
                    }
                }
                catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    Log($"处理控制端消息异常：{ex.Message}");
                }

                if (!keepGoing) break;
            }
        }
        finally
        {
            EndSession(token, "等待控制端连接", closeSocket: true);
            try { client.Close(); } catch { }
        }
    }

    /// <summary>
    /// 协议 v2 握手：
    ///   控制端 → AUTH{v:2, nonce}            打招呼
    ///   被控端 → CHALLENGE{v:2, salt, nonce} 下发随机盐 + 随机数（每次握手都重新随机）
    ///   控制端 → AUTH{v:2, proof}            用密码派生密钥算出的暗号，证明知道密码（密码本身不上线）
    ///   被控端 → AUTH_RESULT{ok, …, proof}   暗号验证通过后回自己的暗号，让控制端也确认被控端身份
    /// 之后所有帧（PING/PONG、视频、输入）都用 AES-256-GCM 加密。
    /// </summary>
    private bool HandleAuthV2(Frame frame, FrameStream fs, TcpClient client, string channel,
        object token, ref ActiveSession? session, ref PendingAuth? pending, ref FrameCrypto.SessionKeys? keys)
    {
        string nonceB64 = "";
        string proofB64 = "";
        try
        {
            using var doc = JsonDocument.Parse(Payload.JsonString(frame.Payload));
            nonceB64 = JsonUtil.GetStr(doc.RootElement, "nonce");
            proofB64 = JsonUtil.GetStr(doc.RootElement, "proof");
        }
        catch
        {
            // 格式错误按鉴权失败处理
        }

        // ---- 第 1 步：hello → 下发 CHALLENGE ----
        if (proofB64.Length == 0 && nonceB64.Length > 0)
        {
            if (session != null)
            {
                // 同一连接上来了新的控制端：先结束旧会话（不关闭底层连接）
                EndSession(token, "等待控制端连接", closeSocket: false);
                session = null;
            }
            var viewerNonce = FrameCrypto.FromB64(nonceB64);
            if (viewerNonce.Length is < 8 or > 64)
            {
                fs.WriteFrame(MsgType.AuthResult, Payload.AuthResult(false, "协议错误"));
                return false;
            }
            pending = new PendingAuth
            {
                ViewerNonce = viewerNonce,
                Salt = FrameCrypto.RandomBytes(FrameCrypto.SaltSize),
                HostNonce = FrameCrypto.RandomBytes(16)
            };
            fs.WriteFrame(MsgType.Challenge, Payload.Challenge(FrameCrypto.B64(pending.Salt), FrameCrypto.B64(pending.HostNonce)));
            return true;
        }

        // ---- 第 3 步：验证 proof ----
        if (proofB64.Length == 0)
        {
            fs.WriteFrame(MsgType.AuthResult, Payload.AuthResult(false, "协议错误"));
            return false;
        }

        if (Environment.TickCount64 < Interlocked.Read(ref _authLockUntil))
        {
            fs.WriteFrame(MsgType.AuthResult, Payload.AuthResult(false, "尝试过于频繁，请稍后再试"));
            return false;
        }

        var p = pending;
        pending = null;
        if (p == null)
        {
            fs.WriteFrame(MsgType.AuthResult, Payload.AuthResult(false, "协议错误"));
            return false;
        }

        byte[] master = FrameCrypto.DeriveMasterKey(_config.Password, p.Salt);
        byte[] expectedProof = FrameCrypto.Proof(master, "viewer", p.ViewerNonce, p.HostNonce);
        if (!FrameCrypto.Verify(expectedProof, FrameCrypto.FromB64(proofB64)))
        {
            int fails = Interlocked.Increment(ref _failCount);
            bool locked = fails >= MaxAuthFailures;
            if (locked)
            {
                Interlocked.Exchange(ref _authLockUntil, Environment.TickCount64 + AuthLockoutMs);
                Interlocked.Exchange(ref _failCount, 0);
                Log($"密码连续错误 {fails} 次，{AuthLockoutMs / 1000} 秒内暂停鉴权：{SafeEndpoint(client)}");
            }
            fs.WriteFrame(MsgType.AuthResult, Payload.AuthResult(false, "密码错误"));
            Log($"{channel}控制端密码错误（第 {fails} 次）：{SafeEndpoint(client)}");
            Thread.Sleep(Math.Min(1000, 200 * fails));
            return !locked;
        }

        // 密码正确：同一时刻只允许一个控制端
        var vs = SystemInformation.VirtualScreen;
        ActiveSession? created = null;
        lock (_gate)
        {
            if (_active == null)
            {
                created = new ActiveSession(token, channel, client, fs);
                _active = created;
            }
        }
        if (created == null)
        {
            fs.WriteFrame(MsgType.AuthResult, Payload.AuthResult(false, "该设备已有控制端正在连接"));
            Log($"{channel}控制端被拒绝：已有控制端连接");
            return true;
        }

        var sessionKeys = FrameCrypto.DeriveSessionKeys(master);
        created.SendKey = sessionKeys.HostToViewer;
        byte[] hostProof = FrameCrypto.Proof(master, "host", p.ViewerNonce, p.HostNonce);

        Interlocked.Exchange(ref _failCount, 0);
        Interlocked.Exchange(ref _authLockUntil, 0);

        session = created;
        keys = sessionKeys;
        // AUTH_RESULT(true) 是握手阶段的最后一帧明文；先发它再启动加密推流，保证控制端收到的第一帧就是结果
        fs.WriteFrame(MsgType.AuthResult, Payload.AuthResult(true, "", vs.Width, vs.Height, _config.DeviceName, FrameCrypto.B64(hostProof)));
        HasViewer = true;
        SessionStatus = $"控制端已连接（{channel} · {SafeEndpoint(client)}）";
        Log($"控制端已接入（{channel}，端到端加密已启用）：{SafeEndpoint(client)}");
        InputInjector.ResetState();

        StartStreamer(created);
        return true;
    }

    private static bool IsAuthHello(byte[] payload)
    {
        try
        {
            using var doc = JsonDocument.Parse(Payload.JsonString(payload));
            return JsonUtil.GetStr(doc.RootElement, "nonce").Length > 0 && JsonUtil.GetStr(doc.RootElement, "proof").Length == 0;
        }
        catch
        {
            return false;
        }
    }

    private static string SafeEndpoint(TcpClient client)
    {
        try { return client.Client.RemoteEndPoint?.ToString() ?? "?"; }
        catch { return "?"; }
    }

    // ================= 画面推流线程 =================
    private void StartStreamer(ActiveSession session)
    {
        var ct = session.Cts.Token;
        var thread = new Thread(() =>
        {
            int fps = Math.Clamp(_config.Fps, 1, 30);
            int frameInterval = Math.Max(20, 1000 / fps);
            try
            {
                using var capturer = new ScreenCapturer();
                while (!ct.IsCancellationRequested)
                {
                    long start = Environment.TickCount64;

                    byte[]? jpeg = capturer.CaptureJpeg(_config.MaxWidth, _config.Quality, 1500, out int w, out int h);
                    var sendKey = session.SendKey;
                    if (jpeg != null && sendKey != null)
                    {
                        // 每帧独立 AES-256-GCM 加密（nonce 随机），中继无法解密或伪造画面
                        session.Fs.WriteFrame(MsgType.VideoFrame, FrameCrypto.Seal(sendKey, MsgType.VideoFrame, Payload.VideoFrame(w, h, jpeg)));
                    }

                    int elapsed = (int)(Environment.TickCount64 - start);
                    int wait = frameInterval - elapsed;
                    if (wait > 0 && ct.WaitHandle.WaitOne(wait)) break;
                }
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    Log($"画面发送中断：{ex.Message}");
                    EndSession(session.Token, "等待控制端连接", closeSocket: true);
                }
            }
        })
        {
            IsBackground = true,
            Name = "RemoteFlow-Stream"
        };
        thread.Start();
    }

    private void EndSession(object token, string nextStatus, bool closeSocket)
    {
        ActiveSession? s = null;
        lock (_gate)
        {
            if (_active != null && ReferenceEquals(_active.Token, token))
            {
                s = _active;
                _active = null;
            }
        }
        if (s == null) return;

        s.SendKey = null;
        try { s.Cts.Cancel(); } catch { }
        if (closeSocket)
        {
            try { s.Client.Close(); } catch { }
        }

        HasViewer = false;
        if (_running) SessionStatus = nextStatus;
        Log("控制端会话已结束");
        InputInjector.ResetState();
    }

    // ================= 输入事件 =================
    private void HandleInput(Frame frame)
    {
        var p = frame.Payload;
        switch (frame.Type)
        {
            case MsgType.MouseMove:
                if (p.Length >= 4) InputInjector.MouseMove(ReadU16(p, 0), ReadU16(p, 2));
                break;

            case MsgType.MouseButton:
                if (p.Length >= 6)
                    InputInjector.MouseButton(p[0], p[1] != 0, ReadU16(p, 2), ReadU16(p, 4));
                break;

            case MsgType.MouseWheel:
                if (p.Length >= 6)
                    InputInjector.MouseWheel(ReadI16(p, 0), ReadU16(p, 2), ReadU16(p, 4));
                break;

            case MsgType.KeyEvent:
                if (p.Length >= 5)
                {
                    ushort vk = ReadU16(p, 0);
                    ushort scan = ReadU16(p, 2);
                    byte flags = p[4];
                    InputInjector.Key(vk, scan, (flags & 1) != 0, (flags & 2) != 0);
                }
                break;

            case MsgType.Touch:
                if (p.Length >= 5)
                    InputInjector.Touch(p[0], ReadU16(p, 1), ReadU16(p, 3));
                break;

            case MsgType.TextInput:
                InputInjector.Text(Encoding.UTF8.GetString(p));
                break;

            case MsgType.NavAction:
            case MsgType.ScreenInfo:
            case MsgType.Control:
                break;
        }
    }

    private static ushort ReadU16(byte[] b, int offset) =>
        (ushort)((b[offset] << 8) | b[offset + 1]);

    private static short ReadI16(byte[] b, int offset) =>
        (short)((b[offset] << 8) | b[offset + 1]);
}