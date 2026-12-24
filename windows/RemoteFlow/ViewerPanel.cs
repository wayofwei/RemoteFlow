using System.Collections.Concurrent;
using System.Drawing;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows.Forms;

namespace RemoteFlow;

/// <summary>"控制远程设备"页：连接栏 + 远程画面 + 底部工具栏。</summary>
public sealed class ViewerPanel : UserControl
{
    private readonly AppConfig _config;
    private readonly Action _toggleFullscreen;

    private readonly Panel _topBar = new();
    private readonly Panel _bottomBar = new();
    private readonly TextBox _txtTarget;
    private readonly TextBox _txtPassword;
    private readonly TextBox _txtRelay;
    private readonly TextBox _txtSend;
    private readonly Button _btnConnect;
    private readonly Button _btnDisconnect;
    private readonly Button _btnSend;
    private readonly Button _btnFull;
    private readonly Label _infoLabel;
    private readonly RemoteView _remoteView = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };

    private volatile TcpClient? _client;
    private volatile FrameStream? _fs;
    private CancellationTokenSource? _cts;

    // 协议 v2：控制端→被控端方向的会话密钥，以及输入事件发送队列（UI 线程只入队，后台线程负责加密与写 socket）
    private volatile byte[]? _sendKey;
    private BlockingCollection<OutFrame>? _outQueue;

    private readonly struct OutFrame
    {
        public readonly byte Type;
        public readonly byte[] Payload;
        public OutFrame(byte type, byte[] payload) { Type = type; Payload = payload; }
    }

    private volatile bool _connected;
    private volatile bool _connecting;
    private int _fpsCount;
    private volatile int _rtt = -1;
    private volatile int _frameW;
    private volatile int _frameH;
    private volatile string _deviceName = "";
    private string _statusText = "未连接";
    private bool _statusIsError;

    public bool IsFullscreen { get; private set; }

    public ViewerPanel(AppConfig config, Action toggleFullscreen)
    {
        _config = config;
        _toggleFullscreen = toggleFullscreen;
        BackColor = Theme.Background;
        DoubleBuffered = true;

        // ---------- 顶部连接栏 ----------
        _topBar.Dock = DockStyle.Top;
        _topBar.Height = 86;
        _topBar.BackColor = Theme.Card;

        var capTarget = Theme.Label("连接码 / 地址", 9.5f, Theme.Muted);
        capTarget.Location = new Point(16, 22);
        _txtTarget = Theme.TextBox("6位连接码 或 IP:端口", 10f);
        _txtTarget.Location = new Point(116, 16);
        _txtTarget.Width = 190;

        var capPwd = Theme.Label("密码", 9.5f, Theme.Muted);
        capPwd.Location = new Point(324, 22);
        _txtPassword = Theme.TextBox("密码", 10f);
        _txtPassword.Location = new Point(366, 16);
        _txtPassword.Width = 100;
        _txtPassword.MaxLength = 32;

        _btnConnect = Theme.Button("连接", true, 88, 34);
        _btnConnect.Location = new Point(480, 15);
        _btnConnect.Click += (_, _) => BeginConnect();

        _btnDisconnect = Theme.Button("断开", false, 80, 34);
        _btnDisconnect.Location = new Point(576, 15);
        _btnDisconnect.Enabled = false;
        _btnDisconnect.Click += (_, _) => DisconnectByUser();

        var capRelay = Theme.Label("中继服务器", 9.5f, Theme.Muted);
        capRelay.Location = new Point(680, 22);
        _txtRelay = Theme.TextBox("IP:端口", 9.5f);
        _txtRelay.Location = new Point(756, 16);
        _txtRelay.Width = 150;
        _txtRelay.Text = $"{config.RelayHost}:{config.RelayPort}";
        _txtRelay.Leave += OnRelayLeave;

        var hint = Theme.Label("提示：目标填 6 位连接码走中继；填 IP:端口 走局域网直连（例如 192.168.1.5:9900）。连接后点击画面即可用鼠标/键盘控制，F11 全屏。", 8.5f, Theme.Muted);
        hint.Location = new Point(18, 58);

        _txtTarget.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                _txtPassword.Focus();
            }
        };
        _txtPassword.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                BeginConnect();
            }
        };

        _topBar.Controls.AddRange(new Control[]
        {
            capTarget, _txtTarget, capPwd, _txtPassword, _btnConnect, _btnDisconnect,
            capRelay, _txtRelay, hint
        });

        // ---------- 底部工具栏 ----------
        _bottomBar.Dock = DockStyle.Bottom;
        _bottomBar.Height = 48;
        _bottomBar.BackColor = Color.FromArgb(226, 232, 240);

        var layout = new TableLayoutPanel
        {
            Dock = DockStyle.Fill,
            ColumnCount = 2,
            RowCount = 1,
            Margin = new Padding(0),
            Padding = new Padding(0)
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        _infoLabel = new Label
        {
            AutoSize = false,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleLeft,
            Font = Theme.Font(9.5f),
            ForeColor = Theme.Muted,
            Text = _statusText,
            Padding = new Padding(14, 0, 0, 0),
            Margin = new Padding(0)
        };

        var rightFlow = new FlowLayoutPanel
        {
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink,
            WrapContents = false,
            FlowDirection = FlowDirection.LeftToRight,
            Anchor = AnchorStyles.Right,
            Margin = new Padding(0),
            Padding = new Padding(0, 7, 12, 0)
        };

        _txtSend = Theme.TextBox("输入要发送的文字", 9.5f);
        _txtSend.Width = 140;
        _txtSend.Margin = new Padding(0, 1, 6, 0);
        _txtSend.KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Enter)
            {
                e.SuppressKeyPress = true;
                SendText();
            }
        };

        _btnSend = Theme.Button("发送文本", false, 84, 32);
        _btnSend.Margin = new Padding(0, 0, 8, 0);
        _btnSend.Click += (_, _) => SendText();

        _btnFull = Theme.Button("全屏 F11", false, 88, 32);
        _btnFull.Margin = new Padding(0);
        _btnFull.Click += (_, _) => _toggleFullscreen();

        rightFlow.Controls.Add(_txtSend);
        rightFlow.Controls.Add(_btnSend);
        rightFlow.Controls.Add(_btnFull);

        layout.Controls.Add(_infoLabel, 0, 0);
        layout.Controls.Add(rightFlow, 1, 0);
        _bottomBar.Controls.Add(layout);

        // ---------- 远程画面 ----------
        _remoteView.Dock = DockStyle.Fill;
        // 鼠标/键盘事件在 UI 线程触发：这里只入队（不阻塞界面），由后台发送线程加密后写 socket
        _remoteView.SendFrame = EnqueueOut;
        _remoteView.OnF11 = () => _toggleFullscreen();

        Controls.Add(_remoteView);
        Controls.Add(_bottomBar);
        Controls.Add(_topBar);

        _timer.Tick += OnTick;
        _timer.Start();
        Diag.Log("ViewerPanel: constructed");
    }

    // ================= 连接 =================
    private void BeginConnect()
    {
        if (_connecting || _connected) return;

        string target = _txtTarget.Text.Trim();
        string pwd = _txtPassword.Text.Trim();
        string relayText = _txtRelay.Text.Trim();

        if (target.Length == 0)
        {
            SetStatus("请输入连接码或 IP:端口", true);
            return;
        }
        if (pwd.Length == 0)
        {
            SetStatus("请输入连接密码", true);
            return;
        }

        try
        {
            var (rh, rp) = ParseHostPort(relayText, 9800);
            _config.RelayHost = rh;
            _config.RelayPort = rp;
            _config.Save();
        }
        catch (Exception ex)
        {
            SetStatus("中继地址格式错误：" + ex.Message, true);
            return;
        }

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        _connecting = true;
        _connected = false;
        _statusIsError = false;
        _statusText = "正在连接…";
        _rtt = -1;
        Interlocked.Exchange(ref _fpsCount, 0);
        _frameW = 0;
        _frameH = 0;
        _deviceName = "";
        _remoteView.Active = false;
        _remoteView.ClearFrame("正在连接…");
        UpdateButtons();
        _infoLabel.ForeColor = Theme.Muted;
        _infoLabel.Text = _statusText;

        var thread = new Thread(() => SessionThread(target, pwd, relayText, ct))
        {
            IsBackground = true,
            Name = "RemoteFlow-Viewer"
        };
        thread.Start();
    }

    private void SessionThread(string target, string password, string relayText, CancellationToken ct)
    {
        TcpClient? client = null;
        string error = "";
        bool authPhase = true;
        try
        {
            if (IsSixDigitCode(target))
            {
                var (rh, rp) = ParseHostPort(relayText, 9800);
                client = NetUtil.ConnectTcp(rh, rp, 6000);
                NetUtil.RelayConnect(client, target);
            }
            else
            {
                var (h, p) = ParseHostPort(target, 9900);
                client = NetUtil.ConnectTcp(h, p == 0 ? 9900 : p, 6000);
            }

            ct.ThrowIfCancellationRequested();
            _client = client;

            var fs = new FrameStream(client.GetStream());
            _fs = fs;

            // ---------- 协议 v2 握手：挑战应答（密码不上线），之后全链路 AES-256-GCM 加密 ----------
            client.ReceiveTimeout = 10000;
            byte[] viewerNonce = FrameCrypto.RandomBytes(16);
            fs.WriteFrame(MsgType.Auth, Payload.AuthHello(FrameCrypto.B64(viewerNonce)));

            // 1) 等被控端下发 CHALLENGE（中间可能夹杂旧会话残留的帧，跳过）
            byte[] salt = Array.Empty<byte>();
            byte[] hostNonce = Array.Empty<byte>();
            while (!ct.IsCancellationRequested)
            {
                Frame? f = fs.ReadFrame();
                if (f == null) throw new IOException("远端已断开连接");
                if (f.Type != MsgType.Challenge) continue;
                using var doc = JsonDocument.Parse(Payload.JsonString(f.Payload));
                salt = FrameCrypto.FromB64(JsonUtil.GetStr(doc.RootElement, "salt"));
                hostNonce = FrameCrypto.FromB64(JsonUtil.GetStr(doc.RootElement, "nonce"));
                break;
            }
            ct.ThrowIfCancellationRequested();
            if (salt.Length < 8 || hostNonce.Length < 8)
                throw new IOException("对端握手数据异常（请确认控制端与被控端版本一致）");

            // 2) 用密码 + 随机盐派生主密钥，算出暗号发回去
            byte[] master = FrameCrypto.DeriveMasterKey(password, salt);
            fs.WriteFrame(MsgType.Auth, Payload.AuthProof(FrameCrypto.B64(FrameCrypto.Proof(master, "viewer", viewerNonce, hostNonce))));

            // 3) 等 AUTH_RESULT，并校验被控端回执的暗号（确认对方也知道密码，防中间人伪造）
            bool authed = false;
            FrameCrypto.SessionKeys? keys = null;
            while (!ct.IsCancellationRequested)
            {
                Frame? f = fs.ReadFrame();
                if (f == null) throw new IOException("远端已断开连接");
                if (f.Type != MsgType.AuthResult) continue;

                using var doc = JsonDocument.Parse(Payload.JsonString(f.Payload));
                var root = doc.RootElement;
                if (!JsonUtil.GetBool(root, "ok"))
                {
                    string reason = JsonUtil.GetStr(root, "reason");
                    throw new InvalidOperationException(reason.Length > 0 ? reason : "鉴权失败");
                }
                byte[] expectedHostProof = FrameCrypto.Proof(master, "host", viewerNonce, hostNonce);
                if (!FrameCrypto.Verify(expectedHostProof, FrameCrypto.FromB64(JsonUtil.GetStr(root, "proof"))))
                    throw new InvalidOperationException("被控端身份校验失败（密码不一致或连接被篡改）");

                keys = FrameCrypto.DeriveSessionKeys(master);
                _frameW = JsonUtil.GetInt(root, "width");
                _frameH = JsonUtil.GetInt(root, "height");
                _deviceName = JsonUtil.GetStr(root, "name");
                authed = true;
                break;
            }
            if (!authed || keys == null) throw new IOException("未收到鉴权结果");
            client.ReceiveTimeout = 0;
            authPhase = false;

            ct.ThrowIfCancellationRequested();
            _sendKey = keys.ViewerToHost;
            StartOutbound(fs, keys.ViewerToHost, ct);
            _connected = true;
            _connecting = false;
            _statusText = "";
            _statusIsError = false;
            PostToUi(OnReady);

            StartHeartbeat(fs, keys.ViewerToHost, ct);

            // 4) 收帧循环：每一帧都先 AES-GCM 解密校验，再交给界面逻辑
            while (!ct.IsCancellationRequested)
            {
                Frame? f = fs.ReadFrame();
                if (f == null)
                {
                    error = "远端已断开连接";
                    break;
                }
                byte[]? plain = FrameCrypto.Open(keys.HostToViewer, f.Type, f.Payload);
                if (plain == null)
                {
                    error = "接收数据校验失败（可能被篡改）";
                    break;
                }
                HandleFrame(new Frame { Type = f.Type, Payload = plain });
            }
        }
        catch (OperationCanceledException)
        {
            // 用户主动断开
        }
        catch (Exception ex) when (ex is IOException or SocketException or TimeoutException or InvalidOperationException
                                       or EndOfStreamException or ObjectDisposedException or JsonException)
        {
            if (!ct.IsCancellationRequested) error = ex.Message;
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested) error = "连接异常：" + ex.Message;
        }
        finally
        {
            try { client?.Close(); } catch { }
            _client = null;
            _fs = null;
            _sendKey = null;
            var queue = _outQueue;
            _outQueue = null;
            try { queue?.CompleteAdding(); } catch { }
            _connected = false;
            _connecting = false;

            bool cancelled = ct.IsCancellationRequested;
            if (cancelled)
            {
                _statusText = "已断开连接";
                _statusIsError = false;
            }
            else if (authPhase && error.Length > 0)
            {
                _statusText = "连接失败：" + error;
                _statusIsError = true;
            }
            else if (error.Length > 0)
            {
                _statusText = "连接已断开：" + error;
                _statusIsError = true;
            }
            else
            {
                _statusText = "已断开连接";
                _statusIsError = false;
            }
            PostToUi(OnClosed);
        }
    }

    private void StartHeartbeat(FrameStream fs, byte[] sendKey, CancellationToken ct)
    {
        var t = new Thread(() =>
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    byte[] plain = Payload.Ping(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    fs.WriteFrame(MsgType.Ping, FrameCrypto.Seal(sendKey, MsgType.Ping, plain));
                    if (ct.WaitHandle.WaitOne(3000)) break;
                }
            }
            catch
            {
                // 连接关闭后退出
            }
        })
        {
            IsBackground = true,
            Name = "RemoteFlow-Heartbeat"
        };
        t.Start();
    }

    /// <summary>输入事件入队（UI 线程调用，不阻塞）；后台线程负责加密并写 socket。</summary>
    private void EnqueueOut(byte type, byte[] payload)
    {
        var q = _outQueue;
        if (q == null || !_connected || _sendKey == null) return;
        try
        {
            // 队列积压（网络很差）时丢弃最旧事件，保证界面始终流畅、最新输入尽快送达
            while (q.Count >= 512) { if (!q.TryTake(out _)) break; }
            q.Add(new OutFrame(type, payload));
        }
        catch
        {
            // 队列已关闭（正在断开）
        }
    }

    private void StartOutbound(FrameStream fs, byte[] sendKey, CancellationToken ct)
    {
        var q = new BlockingCollection<OutFrame>(1024);
        _outQueue = q;
        var t = new Thread(() =>
        {
            try
            {
                foreach (var item in q.GetConsumingEnumerable(ct))
                {
                    try
                    {
                        fs.WriteFrame(item.Type, FrameCrypto.Seal(sendKey, item.Type, item.Payload));
                    }
                    catch
                    {
                        break; // socket 已断开
                    }
                }
            }
            catch
            {
                // 取消时退出
            }
        })
        {
            IsBackground = true,
            Name = "RemoteFlow-Out"
        };
        t.Start();
    }

    private void HandleFrame(Frame f)
    {
        switch (f.Type)
        {
            case MsgType.VideoFrame:
                if (!Payload.TryParseVideo(f.Payload, out int w, out int h, out byte codec, out int off) || codec != 1)
                    return;

                Bitmap bmp;
                try
                {
                    using var ms = new MemoryStream(f.Payload, off, f.Payload.Length - off, writable: false);
                    using var img = Image.FromStream(ms, useEmbeddedColorManagement: false, validateImageData: true);
                    bmp = new Bitmap(img);
                }
                catch
                {
                    return;
                }

                _frameW = w;
                _frameH = h;
                Interlocked.Increment(ref _fpsCount);

                var toShow = bmp;
                try
                {
                    if (IsHandleCreated && !IsDisposed)
                    {
                        BeginInvoke(new Action(() =>
                        {
                            if (_connected) _remoteView.SetFrame(toShow);
                            else toShow.Dispose();
                        }));
                    }
                    else
                    {
                        toShow.Dispose();
                    }
                }
                catch
                {
                    toShow.Dispose();
                }
                break;

            case MsgType.ScreenInfo:
                try
                {
                    using var doc = JsonDocument.Parse(Payload.JsonString(f.Payload));
                    int w2 = JsonUtil.GetInt(doc.RootElement, "width");
                    int h2 = JsonUtil.GetInt(doc.RootElement, "height");
                    if (w2 > 0 && h2 > 0)
                    {
                        _frameW = w2;
                        _frameH = h2;
                    }
                }
                catch
                {
                    // 忽略
                }
                break;

            case MsgType.Pong:
                if (Payload.TryReadInt64(f.Payload, out long ts))
                    _rtt = (int)Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - ts);
                break;
        }
    }

    private void OnReady()
    {
        _remoteView.Active = true;
        UpdateButtons();
        _remoteView.Focus();
    }

    private void OnClosed()
    {
        _remoteView.Active = false;
        _remoteView.ClearFrame(_statusText);
        UpdateButtons();
        _infoLabel.ForeColor = _statusIsError ? Theme.Danger : Theme.Muted;
        _infoLabel.Text = _statusText;
    }

    private void DisconnectByUser()
    {
        if (!_connecting && !_connected) return;
        _statusText = "已断开连接";
        _statusIsError = false;
        try { _cts?.Cancel(); } catch { }
        try { _client?.Close(); } catch { }
        _connected = false;
        _connecting = false;
        _remoteView.Active = false;
        _remoteView.ClearFrame("已断开连接");
        UpdateButtons();
        _infoLabel.ForeColor = Theme.Muted;
        _infoLabel.Text = _statusText;
    }

    private void SendText()
    {
        string text = _txtSend.Text;
        if (!_connected || text.Length == 0) return;
        EnqueueOut(MsgType.TextInput, Payload.TextInput(text));
        _txtSend.Clear();
        _remoteView.Focus();
    }

    private void UpdateButtons()
    {
        bool busy = _connecting || _connected;
        _btnConnect.Enabled = !busy;
        _btnDisconnect.Enabled = busy;
        _txtTarget.Enabled = !busy;
        _txtPassword.Enabled = !busy;
        _txtRelay.Enabled = !busy;
    }

    private void SetStatus(string text, bool error)
    {
        _statusText = text;
        _statusIsError = error;
        _infoLabel.ForeColor = error ? Theme.Danger : Theme.Muted;
        _infoLabel.Text = text;
    }

    private void OnRelayLeave(object? sender, EventArgs e)
    {
        try
        {
            var (rh, rp) = ParseHostPort(_txtRelay.Text, 9800);
            _config.RelayHost = rh;
            _config.RelayPort = rp;
            _config.Save();
            _txtRelay.Text = $"{rh}:{rp}";
        }
        catch
        {
            // 输入不完整时保持原样，连接时再校验
        }
    }

    private void OnTick(object? sender, EventArgs e)
    {
        int count = Interlocked.Exchange(ref _fpsCount, 0);
        if (_connected)
        {
            int fps = count * 2;
            string fpsText = fps > 0 ? $"{fps} fps" : "画面静止";
            string rtt = _rtt >= 0 ? _rtt + " ms" : "—";
            string name = _deviceName.Length > 0 ? _deviceName + " · " : "";
            string res = _frameW > 0 && _frameH > 0 ? $"{_frameW}×{_frameH}" : "等待画面";
            _infoLabel.ForeColor = Theme.Text;
            _infoLabel.Text = $"已连接  ·  {name}{res}  ·  {fpsText}  ·  延迟 {rtt}";
        }
        else if (_connecting)
        {
            _infoLabel.ForeColor = Theme.Muted;
            _infoLabel.Text = "正在连接…";
        }
        else
        {
            _infoLabel.ForeColor = _statusIsError ? Theme.Danger : Theme.Muted;
            _infoLabel.Text = _statusText;
        }
    }

    // ================= 全屏 =================
    public void SetFullscreen(bool on)
    {
        IsFullscreen = on;
        _topBar.Visible = !on;
        _bottomBar.Visible = !on;
        _btnFull.Text = on ? "退出全屏 F11" : "全屏 F11";
    }

    public bool IsBusy => _connecting || _connected;

    public void DisconnectIfBusy() => DisconnectByUser();

    private void PostToUi(Action action)
    {
        try
        {
            if (IsHandleCreated && !IsDisposed) BeginInvoke(action);
        }
        catch
        {
            // 控件已销毁
        }
    }

    // ================= 解析工具 =================
    private static bool IsSixDigitCode(string s)
    {
        if (s.Length != 6) return false;
        foreach (char c in s)
            if (c < '0' || c > '9') return false;
        return true;
    }

    private static (string host, int port) ParseHostPort(string s, int defaultPort)
    {
        s = (s ?? "").Trim();
        if (s.Length == 0) throw new FormatException("地址为空");
        int idx = s.LastIndexOf(':');
        if (idx < 0) return (s, defaultPort);
        string host = s[..idx].Trim();
        string portStr = s[(idx + 1)..].Trim();
        if (host.Length == 0) throw new FormatException("主机为空");
        if (!int.TryParse(portStr, out int port) || port <= 0 || port > 65535)
            throw new FormatException("端口无效");
        return (host, port);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Stop();
            _timer.Dispose();
            try { _cts?.Cancel(); } catch { }
            try { _client?.Close(); } catch { }
            _cts?.Dispose();
        }
        base.Dispose(disposing);
    }
}