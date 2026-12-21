using System.Drawing.Drawing2D;

namespace AmdCoTuner;

/// <summary>可爱风 TabControl：圆角 tab 头 + 圆形小头像。</summary>
public sealed class CuteTabControl : TabControl
{
    private readonly Dictionary<int, Image> _icons = new();

    private static readonly Color Accent = Color.FromArgb(255, 138, 169);
    private static readonly Color AccentDark = Color.FromArgb(242, 110, 148);
    private static readonly Color TabBg = Color.FromArgb(255, 240, 245);
    private static readonly Color TextColor = Color.FromArgb(96, 62, 76);
    private static readonly Color TrackBg = Color.FromArgb(255, 245, 248);

    public CuteTabControl()
    {
        DrawMode = TabDrawMode.OwnerDrawFixed;
        SizeMode = TabSizeMode.Fixed;
        ItemSize = new Size(188, 60);
        Padding = new Point(6, 5);
        BackColor = TrackBg;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer, true);
    }

    /// <summary>为指定 tab 设置圆形小头像。</summary>
    public void SetTabIcon(int index, Image? icon)
    {
        if (icon != null) _icons[index] = icon;
        else _icons.Remove(index);
        Invalidate();
    }

    protected override void OnDrawItem(DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= TabCount) return;
        var tab = TabPages[e.Index];
        bool selected = e.Index == SelectedIndex;
        var r = GetTabRect(e.Index);

        var rect = new Rectangle(r.X + 2, r.Y + 5, r.Width - 4, r.Height - 10);
        using var path = RoundedRect(rect, 15);
        using (var brush = new SolidBrush(selected ? Accent : TabBg))
            e.Graphics.FillPath(brush, path);
        using (var pen = new Pen(selected ? AccentDark : Color.FromArgb(232, 205, 218), 1f))
            e.Graphics.DrawPath(pen, path);

        // 圆形小头像
        const int iconSize = 42;
        int iconX = r.X + 10;
        int iconY = r.Y + (r.Height - iconSize) / 2;
        if (_icons.TryGetValue(e.Index, out var img) && img != null)
        {
            using var clip = new GraphicsPath();
            clip.AddEllipse(iconX, iconY, iconSize, iconSize);
            var state = e.Graphics.Save();
            e.Graphics.SetClip(clip, CombineMode.Intersect);
            e.Graphics.DrawImage(img, iconX, iconY, iconSize, iconSize);
            e.Graphics.Restore(state);
        }

        // 文字
        var textColor = selected ? Color.White : TextColor;
        var textRect = new Rectangle(iconX + iconSize + 8, r.Y, r.Width - iconSize - 18, r.Height);
        TextRenderer.DrawText(e.Graphics, tab.Text, Font, textRect, textColor,
            TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
    }

    private static GraphicsPath RoundedRect(Rectangle r, int radius)
    {
        var path = new GraphicsPath();
        int d = radius * 2;
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }
}
