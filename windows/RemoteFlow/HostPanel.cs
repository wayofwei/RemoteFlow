using System.Drawing;
using System.Windows.Forms;

namespace RemoteFlow;

/// <summary>"本机被控"页：显示连接码/密码、中继与直连状态、运行日志。</summary>
public sealed class HostPanel : UserControl
{
    private readonly AppConfig _config;
    private readonly HostManager _host;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };

    private readonly Panel _cardInfo = Theme.CardPanel();
    private readonly Panel _cardStatus = Theme.CardPanel();
    private readonly Panel _cardLog = Theme.CardPanel();

    private readonly Label _codeLabel;
    private readonly TextBox _pwdBox;
    private readonly Button _btnCopy;
    private readonly Button _btnRefresh;
    private readonly Button _btnToggle;
    private readonly Label _lblRelay;
    private readonly Label _lblDirect;
    private readonly Label _lblSession;
    private readonly TextBox _logBox;

    private string _lastCode = "\0";
    private string _lastRelay = "\0";
    private string _lastDirect = "\0";
    private string _lastSession = "\0";
    private bool _lastRunning;
    private DateTime _copyResetAt = DateTime.MinValue;

    public HostPanel(AppConfig config, HostManager host)
    {
        _config = config;
        _host = host;
        BackColor = Theme.Background;
        DoubleBuffered = true;

        var title = Theme.Label("本机被控", 16f, Theme.Text, FontStyle.Bold);
        title.Location = new Point(28, 20);
        var sub = Theme.Label("把本机共享给其他设备。对方输入下方连接码和密码即可控制本机。", 9.5f, Theme.Muted);
        sub.Location = new Point(30, 58);
        Controls.Add(title);
        Controls.Add(sub);

        // ---------- 连接信息卡片 ----------
        var lblCodeCap = Theme.Label("连接码", 9.5f, Theme.Muted);
        lblCodeCap.Location = new Point(26, 14);
        _codeLabel = new Label
        {
            Text = "------",
            AutoSize = true,
            Font = Theme.Mono(46f, FontStyle.Bold),
            ForeColor = Theme.Muted,
            Location = new Point(22, 32)
        };
        _btnCopy = Theme.Button("复制", false, 64, 32);
        _btnCopy.Location = new Point(258, 62);
        _btnCopy.Click += OnCopyClick;

        var hintCode = Theme.Label("连接码由中继服务器分配，每次上线可能变化", 8.5f, Theme.Muted);
        hintCode.Location = new Point(26, 148);

        var lblPwdCap = Theme.Label("连接密码", 9.5f, Theme.Muted);
        lblPwdCap.Location = new Point(470, 14);
        _pwdBox = new TextBox
        {
            Font = Theme.Mono(22f, FontStyle.Bold),
            Location = new Point(470, 36),
            Size = new Size(140, 48),
            MaxLength = 12,
            TextAlign = HorizontalAlignment.Center,
            BorderStyle = BorderStyle.FixedSingle
        };
        _pwdBox.Text = config.Password;
        _pwdBox.KeyPress += (_, e) =>
        {
            if (!char.IsControl(e.KeyChar) && !char.IsDigit(e.KeyChar)) e.Handled = true;
        };
        _pwdBox.TextChanged += OnPasswordChanged;
        _pwdBox.Leave += OnPasswordLeave;
        var btnNewPwd = Theme.Button("换一个", false, 84, 38);
        btnNewPwd.Location = new Point(622, 40);
        btnNewPwd.Click += (_, _) => SetNewRandomPassword();

        var hintPwd1 = Theme.Label("控制端需同时输入连接码和密码", 8.5f, Theme.Muted);
        hintPwd1.Location = new Point(470, 102);
        var hintPwd2 = Theme.Label("密码保存在本机配置文件，可自行修改（6~12 位字母或数字）", 8.5f, Theme.Muted);
        hintPwd2.Location = new Point(470, 126);

        _cardInfo.Controls.AddRange(new Control[]
        {
            lblCodeCap, _codeLabel, _btnCopy, hintCode,
            lblPwdCap, _pwdBox, btnNewPwd, hintPwd1, hintPwd2
        });

        // ---------- 状态卡片 ----------
        var capRelay = Theme.Label("中继状态", 9.5f, Theme.Muted);
        capRelay.Location = new Point(26, 16);
        _lblRelay = Theme.Label("未启动", 9.5f, Theme.Text, FontStyle.Bold);
        _lblRelay.Location = new Point(118, 16);
        _lblRelay.MaximumSize = new Size(700, 0);

        var capDirect = Theme.Label("局域网直连", 9.5f, Theme.Muted);
        capDirect.Location = new Point(26, 46);
        _lblDirect = Theme.Label("未监听", 9.5f, Theme.Text);
        _lblDirect.Location = new Point(118, 46);

        var capSession = Theme.Label("当前会话", 9.5f, Theme.Muted);
        capSession.Location = new Point(26, 76);
        _lblSession = Theme.Label("未启动", 9.5f, Theme.Text);
        _lblSession.Location = new Point(118, 76);

        _btnRefresh = Theme.Button("刷新连接码", false, 112, 34);
        _btnRefresh.Click += (_, _) => _host.RefreshCode();
        _btnToggle = Theme.Button("停止共享", false, 104, 34);
        _btnToggle.Click += OnToggleClick;

        _cardStatus.Controls.AddRange(new Control[]
        {
            capRelay, _lblRelay, capDirect, _lblDirect, capSession, _lblSession,
            _btnRefresh, _btnToggle
        });

        // ---------- 日志卡片 ----------
        _cardLog.Padding = new Padding(16, 8, 16, 12);
        _logBox = new TextBox
        {
            Multiline = true,
            ReadOnly = true,
            BorderStyle = BorderStyle.None,
            Dock = DockStyle.Fill,
            BackColor = Color.FromArgb(248, 250, 252),
            ForeColor = Color.FromArgb(51, 65, 85),
            Font = Theme.Mono(9f),
            ScrollBars = ScrollBars.Vertical,
            WordWrap = false
        };
        var logTitle = Theme.Label("运行日志", 10f, Theme.Text, FontStyle.Bold);
        logTitle.Dock = DockStyle.Top;
        logTitle.Height = 26;
        logTitle.TextAlign = ContentAlignment.MiddleLeft;
        _cardLog.Controls.Add(_logBox);
        _cardLog.Controls.Add(logTitle);

        Controls.Add(_cardInfo);
        Controls.Add(_cardStatus);
        Controls.Add(_cardLog);

        _timer.Tick += OnTick;
        _timer.Start();
        Diag.Log("HostPanel: constructed");
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        // 构造函数中添加子控件时会提前触发布局，此时按钮字段可能尚未创建
        if (_btnToggle == null || _btnRefresh == null) return;

        // 按当前 DPI 缩放（运行时窗体在 Load 时手动执行过 PerformAutoScale，这里与之保持一致）
        float s = DeviceDpi > 0 ? DeviceDpi / 96f : 1f;
        int pad = (int)Math.Round(28 * s);
        int w = Math.Max((int)Math.Round(560 * s), ClientSize.Width - pad * 2);
        _cardInfo.SetBounds(pad, (int)Math.Round(92 * s), w, (int)Math.Round(188 * s));
        _cardStatus.SetBounds(pad, (int)Math.Round(296 * s), w, (int)Math.Round(150 * s));
        _cardLog.SetBounds(pad, (int)Math.Round(462 * s), w,
            Math.Max((int)Math.Round(100 * s), ClientSize.Height - (int)Math.Round(462 * s) - (int)Math.Round(24 * s)));

        // 状态卡片右侧按钮靠右
        int rx = _cardStatus.Width - (int)Math.Round(26 * s);
        int by = (int)Math.Round(98 * s);
        _btnToggle.Location = new Point(rx - _btnToggle.Width, by);
        _btnRefresh.Location = new Point(_btnToggle.Left - (int)Math.Round(10 * s) - _btnRefresh.Width, by);
    }

    private void OnCopyClick(object? sender, EventArgs e)
    {
        if (!_host.RelayOnline || _host.Code.Length == 0) return;
        try
        {
            Clipboard.SetText(_host.Code);
            _btnCopy.Text = "已复制";
            _copyResetAt = DateTime.UtcNow.AddSeconds(1.5);
        }
        catch
        {
            // 剪贴板被占用时忽略
        }
    }

    private void OnToggleClick(object? sender, EventArgs e)
    {
        if (_host.IsRunning) _host.Stop();
        else _host.Start();
    }

    /// <summary>密码只允许 6~12 位 ASCII 字母或数字（PBKDF2 跨平台编码一致，且避免输入法全角字符）。</summary>
    private static bool IsValidPassword(string s)
    {
        if (s.Length is < 6 or > 12) return false;
        foreach (char c in s)
        {
            if (!((c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z'))) return false;
        }
        return true;
    }

    private void OnPasswordChanged(object? sender, EventArgs e)
    {
        string pwd = _pwdBox.Text.Trim();
        if (IsValidPassword(pwd))
        {
            _host.Password = pwd;
            _config.Save();
        }
    }

    private void OnPasswordLeave(object? sender, EventArgs e)
    {
        if (!IsValidPassword(_pwdBox.Text.Trim()))
            SetNewRandomPassword();
    }

    private void SetNewRandomPassword()
    {
        string pwd = AppConfig.RandomPassword();
        _pwdBox.Text = pwd;
        _host.Password = pwd;
        _config.Save();
    }

    private void OnTick(object? sender, EventArgs e)
    {
        if (_copyResetAt != DateTime.MinValue && DateTime.UtcNow >= _copyResetAt)
        {
            _copyResetAt = DateTime.MinValue;
            _btnCopy.Text = "复制";
        }

        // 连接码
        bool hasCode = _host.RelayOnline && _host.Code.Length > 0;
        string codeDisplay = hasCode ? _host.Code : "------";
        if (codeDisplay != _lastCode)
        {
            _lastCode = codeDisplay;
            _codeLabel.Text = codeDisplay;
            _codeLabel.ForeColor = hasCode ? Theme.Primary : Theme.Muted;
        }

        // 中继状态
        string relay = _host.RelayStatus;
        if (relay != _lastRelay)
        {
            _lastRelay = relay;
            _lblRelay.Text = relay;
            _lblRelay.ForeColor = _host.RelayOnline ? Theme.Success : Theme.Warning;
        }

        // 直连
        string direct = _host.DirectStatus.Length > 0
            ? "局域网直连地址：" + _host.DirectStatus + "（同一局域网可直接填 IP:端口 连接）"
            : "未监听";
        if (direct != _lastDirect)
        {
            _lastDirect = direct;
            _lblDirect.Text = direct;
            _lblDirect.ForeColor = _host.DirectStatus.Length > 0 ? Theme.Text : Theme.Muted;
        }

        // 会话
        string session = _host.SessionStatus;
        if (session != _lastSession)
        {
            _lastSession = session;
            _lblSession.Text = session;
            _lblSession.ForeColor = _host.HasViewer ? Theme.Success : Theme.Text;
        }

        bool running = _host.IsRunning;
        if (running != _lastRunning)
        {
            _lastRunning = running;
            _btnToggle.Text = running ? "停止共享" : "开始共享";
            _btnRefresh.Enabled = running;
            _pwdBox.Enabled = true;
        }

        // 日志
        bool appended = false;
        while (_host.TryDequeueLog(out string line))
        {
            if (_logBox.TextLength > 60000)
                _logBox.Text = _logBox.Text[^30000..];
            _logBox.AppendText(line + Environment.NewLine);
            appended = true;
        }
        if (appended)
        {
            _logBox.SelectionStart = _logBox.TextLength;
            _logBox.ScrollToCaret();
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Stop();
            _timer.Dispose();
        }
        base.Dispose(disposing);
    }
}