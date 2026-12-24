using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;

namespace RemoteFlow;

/// <summary>抓取整个虚拟桌面（支持多显示器），缩放并编码为 JPEG，带简单的画面变化检测。</summary>
public sealed class ScreenCapturer : IDisposable
{
    private Bitmap? _shot;
    private Graphics? _shotG;
    private Bitmap? _scaled;
    private Graphics? _scaledG;
    private byte[] _raw = Array.Empty<byte>();
    private byte[] _prevSample = Array.Empty<byte>();
    private byte[] _curSample = Array.Empty<byte>();
    private int _sampleW, _sampleH;
    private readonly MemoryStream _jpegMs = new(256 * 1024);
    private readonly ImageCodecInfo _jpegCodec;
    private readonly EncoderParameters _encParams;
    private long _lastEmitTick;
    private int _lastQuality = -1;

    public int SourceWidth { get; private set; }
    public int SourceHeight { get; private set; }

    public ScreenCapturer()
    {
        _jpegCodec = Array.Find(ImageCodecInfo.GetImageEncoders(), e => e.MimeType == "image/jpeg")
                     ?? throw new InvalidOperationException("系统没有 JPEG 编码器");
        _encParams = new EncoderParameters(1);
        _encParams.Param[0] = new EncoderParameter(Encoder.Quality, 60L);
    }

    /// <summary>强制下一帧无论是否变化都发送（新控制端接入时调用）。</summary>
    public void Invalidate() => _lastEmitTick = 0;

    /// <summary>
    /// 抓取一帧。画面无变化且未到强制刷新间隔时返回 null。
    /// </summary>
    public byte[]? CaptureJpeg(int maxWidth, int quality, int forceIntervalMs, out int outWidth, out int outHeight)
    {
        outWidth = outHeight = 0;
        var vs = SystemInformation.VirtualScreen;
        if (vs.Width <= 0 || vs.Height <= 0) return null;

        EnsureShot(vs.Width, vs.Height);
        try
        {
            _shotG!.CopyFromScreen(vs.Left, vs.Top, 0, 0, vs.Size, CopyPixelOperation.SourceCopy);
        }
        catch
        {
            return null; // 锁屏/安全桌面等场景抓屏失败，跳过本帧
        }

        long now = Environment.TickCount64;
        bool force = _lastEmitTick == 0 || now - _lastEmitTick >= forceIntervalMs;
        bool changed = force || DetectChange(vs.Width, vs.Height);

        SourceWidth = vs.Width;
        SourceHeight = vs.Height;

        if (!changed) return null;

        Bitmap target;
        int w, h;
        if (vs.Width <= maxWidth)
        {
            target = _shot!;
            w = vs.Width;
            h = vs.Height;
        }
        else
        {
            w = Math.Max(2, maxWidth);
            h = Math.Max(2, (int)Math.Round(vs.Height * (double)w / vs.Width));
            EnsureScaled(w, h);
            _scaledG!.InterpolationMode = InterpolationMode.HighQualityBilinear;
            _scaledG.PixelOffsetMode = PixelOffsetMode.HighQuality;
            _scaledG.CompositingMode = CompositingMode.SourceCopy;
            _scaledG.DrawImage(_shot!, new Rectangle(0, 0, w, h), new Rectangle(0, 0, vs.Width, vs.Height), GraphicsUnit.Pixel);
            target = _scaled!;
        }

        if (_lastQuality != quality)
        {
            _encParams.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);
            _lastQuality = quality;
        }
        _jpegMs.SetLength(0);
        target.Save(_jpegMs, _jpegCodec, _encParams);
        _lastEmitTick = now;
        outWidth = w;
        outHeight = h;
        return _jpegMs.ToArray();
    }

    private bool DetectChange(int width, int height)
    {
        int stride = width * 4;
        if (_raw.Length < stride * height) _raw = new byte[stride * height];

        var rect = new Rectangle(0, 0, width, height);
        BitmapData? data = null;
        int rawStride = 0;
        try
        {
            data = _shot!.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
            rawStride = data.Stride;
            int total = rawStride * height;
            if (_raw.Length < total) _raw = new byte[total];
            Marshal.Copy(data.Scan0, _raw, 0, total);
        }
        finally
        {
            if (data != null) _shot!.UnlockBits(data);
        }

        const int step = 16;
        int sw = Math.Max(1, width / step);
        int sh = Math.Max(1, height / step);
        int need = sw * sh * 3;
        if (_curSample.Length != need)
        {
            _curSample = new byte[need];
            _prevSample = new byte[need];
            _sampleW = sw;
            _sampleH = sh;
            _lastSampleValid = false;
        }

        int dataStride2 = rawStride;
        int changed = 0;
        int idx = 0;
        for (int sy = 0; sy < sh; sy++)
        {
            int y = sy * step;
            if (y >= height) y = height - 1;
            int row = y * dataStride2;
            for (int sx = 0; sx < sw; sx++)
            {
                int x = sx * step;
                if (x >= width) x = width - 1;
                int o = row + x * 4;
                byte b = _raw[o], g = _raw[o + 1], r = _raw[o + 2];
                _curSample[idx] = b;
                _curSample[idx + 1] = g;
                _curSample[idx + 2] = r;
                if (_lastSampleValid)
                {
                    int db = Math.Abs(b - _prevSample[idx]);
                    int dg = Math.Abs(g - _prevSample[idx + 1]);
                    int dr = Math.Abs(r - _prevSample[idx + 2]);
                    if (db + dg + dr > 24) changed++;
                }
                idx += 3;
            }
        }

        bool hasPrev = _lastSampleValid;
        (_prevSample, _curSample) = (_curSample, _prevSample);
        _lastSampleValid = true;
        if (!hasPrev) return true;

        int totalSamples = sw * sh;
        // 超过 1% 的采样点变化才认为画面有变化，避免压缩噪声/光标闪烁导致不停发帧
        return changed > Math.Max(2, totalSamples / 100);
    }

    private bool _lastSampleValid;

    private void EnsureShot(int w, int h)
    {
        if (_shot != null && _shot.Width == w && _shot.Height == h) return;
        _shotG?.Dispose();
        _shot?.Dispose();
        _shot = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        _shotG = Graphics.FromImage(_shot);
        _prevSample = Array.Empty<byte>();
        _curSample = Array.Empty<byte>();
        _lastSampleValid = false;
        _lastEmitTick = 0;
    }

    private void EnsureScaled(int w, int h)
    {
        if (_scaled != null && _scaled.Width == w && _scaled.Height == h) return;
        _scaledG?.Dispose();
        _scaled?.Dispose();
        _scaled = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        _scaledG = Graphics.FromImage(_scaled);
    }

    public void Dispose()
    {
        _shotG?.Dispose();
        _shot?.Dispose();
        _scaledG?.Dispose();
        _scaled?.Dispose();
        _jpegMs.Dispose();
    }
}