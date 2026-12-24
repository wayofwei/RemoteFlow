using System.Runtime.InteropServices;

namespace RemoteFlow;

/// <summary>把远程控制端发来的鼠标/键盘/触摸事件注入本机（SendInput）。</summary>
public static class InputInjector
{
    // ---------- Win32 结构体 ----------
    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public INPUTUNION u;
    }

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;

    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint MOUSEEVENTF_VIRTUALDESK = 0x4000;
    private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;

    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;
    private const uint KEYEVENTF_SCANCODE = 0x0008;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    private static int InputSize => Marshal.SizeOf<INPUT>();

    private static void Send(INPUT input)
    {
        var arr = new[] { input };
        SendInput(1, arr, InputSize);
    }

    private static INPUT MouseInput(uint flags, int dx = 0, int dy = 0, uint data = 0) => new()
    {
        type = INPUT_MOUSE,
        u = new INPUTUNION { mi = new MOUSEINPUT { dx = dx, dy = dy, mouseData = data, dwFlags = flags } }
    };

    private static INPUT KeyInput(ushort vk, ushort scan, uint flags) => new()
    {
        type = INPUT_KEYBOARD,
        u = new INPUTUNION { ki = new KEYBDINPUT { wVk = vk, wScan = scan, dwFlags = flags } }
    };

    private const uint AbsMove = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;

    // ---------- 鼠标 ----------
    public static void MouseMove(ushort nx, ushort ny)
    {
        Send(MouseInput(AbsMove, nx, ny));
    }

    public static void MouseButton(byte button, bool down, ushort nx, ushort ny)
    {
        uint flag;
        switch (button)
        {
            case 1: flag = down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP; break;
            case 2: flag = down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP; break;
            default: flag = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP; break;
        }
        Send(MouseInput(AbsMove | flag, nx, ny));
    }

    public static void MouseWheel(short delta, ushort nx, ushort ny)
    {
        if (delta == 0) return;
        uint data = unchecked((uint)(delta * 120));
        Send(MouseInput(AbsMove | MOUSEEVENTF_WHEEL, nx, ny, data));
    }

    // ---------- 键盘 ----------
    public static void Key(ushort vk, ushort scan, bool down, bool extended)
    {
        uint flags = 0;
        if (scan != 0)
        {
            flags |= KEYEVENTF_SCANCODE;
            if (extended) flags |= KEYEVENTF_EXTENDEDKEY;
            if (!down) flags |= KEYEVENTF_KEYUP;
            Send(KeyInput(0, scan, flags));
        }
        else
        {
            if (extended) flags |= KEYEVENTF_EXTENDEDKEY;
            if (!down) flags |= KEYEVENTF_KEYUP;
            Send(KeyInput(vk, 0, flags));
        }
    }

    /// <summary>逐字符 Unicode 输入，可输入中文（不经过本地输入法）。</summary>
    public static void Text(string text)
    {
        if (string.IsNullOrEmpty(text)) return;
        foreach (char ch in text)
        {
            if (ch == '\r') continue;
            ushort code = ch == '\n' ? (ushort)'\r' : ch;
            Send(KeyInput(0, code, KEYEVENTF_UNICODE));
            Send(KeyInput(0, code, KEYEVENTF_UNICODE | KEYEVENTF_KEYUP));
        }
    }

    // ---------- 触摸（手机控制本机时映射为鼠标左键/拖动） ----------
    private static readonly object TouchLock = new();
    private static bool _touchDown;
    private static ushort _lastX, _lastY;

    public static void Touch(byte action, ushort nx, ushort ny)
    {
        lock (TouchLock)
        {
            switch (action)
            {
                case 0: // down
                    if (_touchDown) MouseButton(0, false, _lastX, _lastY);
                    MouseButton(0, true, nx, ny);
                    _touchDown = true;
                    _lastX = nx;
                    _lastY = ny;
                    break;
                case 1: // move
                    if (_touchDown)
                    {
                        MouseMove(nx, ny);
                        _lastX = nx;
                        _lastY = ny;
                    }
                    break;
                case 2: // up
                    if (_touchDown)
                    {
                        MouseButton(0, false, nx, ny);
                        _touchDown = false;
                        _lastX = nx;
                        _lastY = ny;
                    }
                    break;
            }
        }
    }

    public static void ResetState()
    {
        lock (TouchLock)
        {
            if (_touchDown)
            {
                MouseButton(0, false, _lastX, _lastY);
                _touchDown = false;
            }
        }
    }
}