using System.Drawing.Drawing2D;

namespace AmdCoTuner;

/// <summary>把背景图以 Cover 方式（等比缩放 + 居中裁剪）铺满整个控件的 Panel。</summary>
public class CoverPanel : Panel
{
    private Image? _coverImage;

    public Image? CoverImage
    {
        get => _coverImage;
        set { _coverImage = value; Invalidate(); }
    }

    public CoverPanel()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        DrawCover(e.Graphics, _coverImage, BackColor, ClientRectangle);
    }

    internal static void DrawCover(Graphics g, Image? img, Color back, Rectangle rect)
    {
        if (img == null || img.Width <= 0 || img.Height <= 0)
        {
            using var b = new SolidBrush(back);
            g.FillRectangle(b, rect);
            return;
        }

        using (var b = new SolidBrush(back))
            g.FillRectangle(b, rect);

        // Cover：等比缩放铺满，超出部分居中裁剪
        double scale = Math.Max(rect.Width / (double)img.Width, rect.Height / (double)img.Height);
        int w = (int)Math.Round(img.Width * scale);
        int h = (int)Math.Round(img.Height * scale);
        int x = rect.X + (rect.Width - w) / 2;
        int y = rect.Y + (rect.Height - h) / 2;
        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        g.DrawImage(img, x, y, w, h);
    }
}

/// <summary>Cover 背景 + 流式布局（用于大多数标签页）。</summary>
public class CoverFlowLayoutPanel : FlowLayoutPanel
{
    private Image? _coverImage;

    public Image? CoverImage
    {
        get => _coverImage;
        set { _coverImage = value; Invalidate(); }
    }

    public CoverFlowLayoutPanel()
    {
        DoubleBuffered = true;
        SetStyle(ControlStyles.ResizeRedraw | ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint, true);
    }

    protected override void OnPaintBackground(PaintEventArgs e)
    {
        CoverPanel.DrawCover(e.Graphics, _coverImage, BackColor, ClientRectangle);
    }
}
