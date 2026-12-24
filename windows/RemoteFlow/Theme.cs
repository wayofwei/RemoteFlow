using System.Drawing;
using System.Windows.Forms;

namespace RemoteFlow;

/// <summary>界面配色与控件工厂，统一视觉风格。</summary>
public static class Theme
{
    public static readonly Color Background = Color.FromArgb(243, 245, 249);
    public static readonly Color Card = Color.White;
    public static readonly Color Primary = Color.FromArgb(37, 99, 235);
    public static readonly Color PrimaryHover = Color.FromArgb(29, 78, 216);
    public static readonly Color Text = Color.FromArgb(15, 23, 42);
    public static readonly Color Muted = Color.FromArgb(100, 116, 139);
    public static readonly Color Border = Color.FromArgb(226, 232, 240);
    public static readonly Color Success = Color.FromArgb(22, 163, 74);
    public static readonly Color Warning = Color.FromArgb(217, 119, 6);
    public static readonly Color Danger = Color.FromArgb(220, 38, 38);
    public static readonly Color Header = Color.FromArgb(15, 23, 42);

    public const string FontName = "Microsoft YaHei UI";

    public static Font Font(float size, FontStyle style = FontStyle.Regular) => new(FontName, size, style);
    public static Font Mono(float size, FontStyle style = FontStyle.Regular) => new("Consolas", size, style);

    public static Label Label(string text, float size = 9.5f, Color? color = null, FontStyle style = FontStyle.Regular)
        => new()
        {
            Text = text,
            AutoSize = true,
            Font = Font(size, style),
            ForeColor = color ?? Text,
            BackColor = Color.Transparent
        };

    public static Button Button(string text, bool primary = false, int width = 96, int height = 36, float fontSize = 9.5f)
    {
        var b = new Button
        {
            Text = text,
            Width = width,
            Height = height,
            FlatStyle = FlatStyle.Flat,
            Font = Font(fontSize, FontStyle.Regular),
            Cursor = Cursors.Hand,
            BackColor = primary ? Primary : Color.FromArgb(226, 232, 240),
            ForeColor = primary ? Color.White : Text,
            TabStop = false
        };
        b.FlatAppearance.BorderSize = 0;
        b.FlatAppearance.MouseOverBackColor = primary ? PrimaryHover : Color.FromArgb(203, 213, 225);
        b.FlatAppearance.MouseDownBackColor = primary ? Color.FromArgb(30, 64, 175) : Color.FromArgb(148, 163, 184);
        return b;
    }

    public static TextBox TextBox(string placeholder = "", float fontSize = 9.5f)
        => new()
        {
            PlaceholderText = placeholder,
            Font = Font(fontSize),
            BorderStyle = BorderStyle.FixedSingle,
            BackColor = Color.White,
            ForeColor = Text
        };

    public static Panel CardPanel() => new()
    {
        BackColor = Card,
        Padding = new Padding(0)
    };
}