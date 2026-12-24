using System.Drawing;
using System.Windows.Forms;

namespace RemoteFlow;

public sealed class MainForm : Form
{
    private readonly AppConfig _config;
    private readonly HostManager _hostManager;
    private readonly Panel _header = new();
    private readonly Panel _content = new();
    private readonly HostPanel _hostPanel;
    private readonly ViewerPanel _viewerPanel;
    private readonly Button _btnTabHost;
    private readonly Button _btnTabViewer;

    private bool _fullscreen;
    private Rectangle _preBounds;
    private FormWindowState _preWindowState;

    public MainForm(AppConfig config)
    {
        _config = config;
        _hostManager = new HostManager(config);
        Diag.Log("MainForm: hostManager created");

        Text = "RemoteFlow 远程控制";
        Font = Theme.Font(9.5f);
        AutoScaleDimensions = new SizeF(96F, 96F);
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Theme.Background;
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(1120, 740);
        MinimumSize = new Size(1000, 680);
        DoubleBuffered = true;

        // ---------- 顶部标题栏 ----------
        _header.Dock = DockStyle.Top;
        _header.Height = 66;
        _header.BackColor = Theme.Header;

        var title = new Label
        {
            Text = "RemoteFlow",
            AutoSize = true,
            Font = Theme.Font(16f, FontStyle.Bold),
            ForeColor = Color.White,
            BackColor = Color.Transparent,
            Location = new Point(24, 13)
        };
        var subtitle = new Label
        {
            Text = "远程控制  ·  Windows 版",
            AutoSize = true,
            Font = Theme.Font(9.5f),
            ForeColor = Color.FromArgb(148, 163, 184),
            BackColor = Color.Transparent,
            Location = new Point(178, 23)
        };

        _btnTabHost = MakeNavButton("本机被控");
        _btnTabHost.Location = new Point(ClientSize.Width - 292, 15);
        _btnTabHost.Click += (_, _) => ShowTab(true);

        _btnTabViewer = MakeNavButton("控制远程设备");
        _btnTabViewer.Location = new Point(ClientSize.Width - 148, 15);
        _btnTabViewer.Click += (_, _) => ShowTab(false);

        _header.Controls.Add(title);
        _header.Controls.Add(subtitle);
        _header.Controls.Add(_btnTabHost);
        _header.Controls.Add(_btnTabViewer);
        Diag.Log("MainForm: header done");

        // ---------- 内容区 ----------
        _content.Dock = DockStyle.Fill;
        _content.BackColor = Theme.Background;

        _hostPanel = new HostPanel(config, _hostManager) { Dock = DockStyle.Fill };
        Diag.Log("MainForm: HostPanel created");
        _viewerPanel = new ViewerPanel(config, ToggleFullscreen) { Dock = DockStyle.Fill, Visible = false };
        Diag.Log("MainForm: ViewerPanel created");
        _content.Controls.Add(_hostPanel);
        _content.Controls.Add(_viewerPanel);

        Controls.Add(_content);
        Controls.Add(_header);

        ShowTab(true);
        Diag.Log("MainForm: ShowTab done");

        Load += (_, _) =>
        {
            // 运行时创建的窗体不会按设计器方式自动缩放：这里按系统 DPI 手动执行一次等比缩放（144 DPI → 1.5 倍）
            if (DeviceDpi > 0 && Math.Abs(DeviceDpi - 96) > 2)
            {
                AutoScaleDimensions = new SizeF(96F, 96F);
                PerformAutoScale();
            }
            Diag.Log($"MainForm: Load dpi={DeviceDpi} autoScaleMode={AutoScaleMode} dims={AutoScaleDimensions} client={ClientSize}");
            _hostManager.Start();
        };
        FormClosing += (_, _) =>
        {
            _viewerPanel.DisconnectIfBusy();
            _hostManager.Dispose();
        };
    }

    private static Button MakeNavButton(string text)
    {
        var b = new Button
        {
            Text = text,
            Width = 132,
            Height = 36,
            FlatStyle = FlatStyle.Flat,
            BackColor = Color.FromArgb(51, 65, 85),
            ForeColor = Color.White,
            Font = Theme.Font(9.5f),
            Cursor = Cursors.Hand,
            Anchor = AnchorStyles.Top | AnchorStyles.Right,
            TabStop = false
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = Color.FromArgb(71, 85, 105);
        return b;
    }

    private void ShowTab(bool hostTab)
    {
        if (_fullscreen) ExitFullscreen();
        _hostPanel.Visible = hostTab;
        _viewerPanel.Visible = !hostTab;
        _btnTabHost.BackColor = hostTab ? Theme.Primary : Color.FromArgb(51, 65, 85);
        _btnTabViewer.BackColor = hostTab ? Color.FromArgb(51, 65, 85) : Theme.Primary;
    }

    private void ToggleFullscreen()
    {
        if (!_viewerPanel.Visible) return;
        if (_fullscreen) ExitFullscreen();
        else EnterFullscreen();
    }

    private void EnterFullscreen()
    {
        if (_fullscreen) return;
        _fullscreen = true;
        _preBounds = Bounds;
        _preWindowState = WindowState;
        _header.Visible = false;
        _viewerPanel.SetFullscreen(true);
        FormBorderStyle = FormBorderStyle.None;
        WindowState = FormWindowState.Maximized;
    }

    private void ExitFullscreen()
    {
        if (!_fullscreen) return;
        _fullscreen = false;
        FormBorderStyle = FormBorderStyle.Sizable;
        WindowState = FormWindowState.Normal;
        if (_preWindowState == FormWindowState.Maximized)
        {
            WindowState = FormWindowState.Maximized;
        }
        else
        {
            Bounds = _preBounds;
        }
        _header.Visible = true;
        _viewerPanel.SetFullscreen(false);
    }
}