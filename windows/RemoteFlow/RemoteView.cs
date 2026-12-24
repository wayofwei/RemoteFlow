using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace RemoteFlow;

/// <summary>
/// 远程画面显示与输入捕获控件。
/// 画面等比缩放居中；鼠标/键盘/滚轮转换为协议事件通过 SendFrame 发出。
/// </summary>
public sealed class RemoteView : Control
{
    private Bitmap? _frame;
    private string _hint = "输入连接码和密码，点击「连接」开始远程控制";

    /// <summary>是否处于已连接状态（由 ViewerPanel 设置），未连接时不发送输入。</summary>
    public bool Active;

    /// <summary>发送协议帧：(帧类型, 负载)。</summary>
    public Action<byte, byte[]>? SendFrame;

    /// <summary>按 F11 时触发（由外层切换全屏）。</summary>
    public Action? OnF11;

    private const int WM_ERASEBKGND = 0x0014;

    public RemoteView()
    {
        SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint |
                 ControlStyles.AllPaintingInWmPaint | ControlStyles.Opaque |
                 ControlStyles.Selectable, true);
        UpdateStyles();
        TabStop = true;
        BackColor = Color.FromArgb(11, 18, 32);
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_ERASEBKGND)
        {
            m.Result = IntPtr.Zero;
            return;
        }
        base.WndProc(ref m);
    }

    public bool HasFrame => _frame != null;

    /// <summary>在 UI 线程调用：替换当前帧并释放旧帧。</summary>
    public void SetFrame(Bitmap bmp)
    {
        var old = _frame;
        _frame = bmp;
        _hint = "";
        old?.Dispose();
        Invalidate();
    }

    /// <summary>在 UI 线程调用：清空画面并显示提示文字。</summary>
    public void ClearFrame(string hint)
    {
        var old = _frame;
        _frame = null;
        _hint = hint;
        old?.Dispose();
        Invalidate();
    }

    private Rectangle GetDrawRect()
    {
        if (_frame == null) return Rectangle.Empty;
        var cr = ClientRectangle;
        if (cr.Width <= 0 || cr.Height <= 0) return Rectangle.Empty;
        double scale = Math.Min((double)cr.Width / _frame.Width, (double)cr.Height / _frame.Height);
        int w = Math.Max(1, (int)Math.Round(_frame.Width * scale));
        int h = Math.Max(1, (int)Math.Round(_frame.Height * scale));
        int x = cr.X + (cr.Width - w) / 2;
        int y = cr.Y + (cr.Height - h) / 2;
        return new Rectangle(x, y, w, h);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);

        if (_frame != null)
        {
            var dst = GetDrawRect();
            if (dst.Width <= 0 || dst.Height <= 0) return;
            g.InterpolationMode = dst.Width < _frame.Width
                ? InterpolationMode.HighQualityBilinear
                : InterpolationMode.Bilinear;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            try
            {
                g.DrawImage(_frame, dst, 0, 0, _frame.Width, _frame.Height, GraphicsUnit.Pixel);
            }
            catch
            {
                // 帧切换瞬间的极端情况，忽略本次绘制
            }
            return;
        }

        if (!string.IsNullOrEmpty(_hint))
        {
            using var font = Theme.Font(11f);
            using var brush = new SolidBrush(Color.FromArgb(148, 163, 184));
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            g.DrawString(_hint, font, brush, ClientRectangle, sf);
        }
    }

    // ---------- 坐标映射 ----------
    private bool TryMap(Point p, out ushort nx, out ushort ny, bool clamp)
    {
        nx = ny = 0;
        var r = GetDrawRect();
        if (r.Width <= 0 || r.Height <= 0) return false;
        double fx = (p.X - r.X) / (double)r.Width;
        double fy = (p.Y - r.Y) / (double)r.Height;
        if (!clamp && (fx < 0 || fx > 1 || fy < 0 || fy > 1)) return false;
        fx = Math.Clamp(fx, 0, 1);
        fy = Math.Clamp(fy, 0, 1);
        nx = (ushort)Math.Round(fx * 65535);
        ny = (ushort)Math.Round(fy * 65535);
        return true;
    }

    // ---------- 鼠标 ----------
    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (!Active || _frame == null) return;
        if (TryMap(e.Location, out ushort nx, out ushort ny, clamp: true))
            SendFrame?.Invoke(MsgType.MouseMove, Payload.MouseMove(nx, ny));
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (!Active) return;
        Focus();
        if (_frame == null) return;
        if (TryMap(e.Location, out ushort nx, out ushort ny, clamp: true))
        {
            byte button = e.Button == MouseButtons.Right ? (byte)2 : e.Button == MouseButtons.Middle ? (byte)1 : (byte)0;
            SendFrame?.Invoke(MsgType.MouseButton, Payload.MouseButton(button, true, nx, ny));
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (!Active) return;
        if (_frame == null) return;
        if (TryMap(e.Location, out ushort nx, out ushort ny, clamp: true))
        {
            byte button = e.Button == MouseButtons.Right ? (byte)2 : e.Button == MouseButtons.Middle ? (byte)1 : (byte)0;
            SendFrame?.Invoke(MsgType.MouseButton, Payload.MouseButton(button, false, nx, ny));
        }
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        if (!Active || _frame == null) return;
        short delta = (short)(e.Delta / 120);
        if (delta == 0) delta = (short)Math.Sign(e.Delta);
        if (delta != 0 && TryMap(e.Location, out ushort nx, out ushort ny, clamp: true))
            SendFrame?.Invoke(MsgType.MouseWheel, Payload.MouseWheel(delta, nx, ny));
    }

    // ---------- 键盘 ----------
    protected override bool IsInputKey(Keys keyData) => true;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.F11)
        {
            OnF11?.Invoke();
            e.Handled = true;
            return;
        }
        if (Active)
            SendKey(e, down: true);
        base.OnKeyDown(e);
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.F11)
        {
            e.Handled = true;
            return;
        }
        if (Active)
            SendKey(e, down: false);
        base.OnKeyUp(e);
    }

    private void SendKey(KeyEventArgs e, bool down)
    {
        ushort vk = (ushort)e.KeyValue;
        ushort scan = (ushort)MapVirtualKey(vk, 0);
        bool extended = IsExtendedKey(vk);
        SendFrame?.Invoke(MsgType.KeyEvent, Payload.KeyEvent(vk, scan, down, extended));
    }

    private static bool IsExtendedKey(ushort vk)
    {
        switch (vk)
        {
            case 0x21: // PageUp
            case 0x22: // PageDown
            case 0x23: // End
            case 0x24: // Home
            case 0x25: // Left
            case 0x26: // Up
            case 0x27: // Right
            case 0x28: // Down
            case 0x2C: // PrintScreen
            case 0x2D: // Insert
            case 0x2E: // Delete
            case 0x5B: // LWin
            case 0x5C: // RWin
            case 0x5D: // Apps
            case 0x6F: // Numpad /
            case 0x90: // NumLock
            case 0xA3: // RControl
            case 0xA5: // RMenu (Alt)
                return true;
            default:
                return false;
        }
    }

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);
}