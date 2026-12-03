using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using PurePaper.Native;

namespace PurePaper.Assets;

/// <summary>
/// 应用、窗口与系统托盘图标加载器：优先读取嵌入式多尺寸哈基米彩虹星猫图标，异常时自动回退矢量绘制。
/// </summary>
public static class IconGenerator
{
    private const string EmbeddedIconResource = "PurePaper.Assets.hakimi.ico";

    public static Icon CreateTrayIcon(int size = 32)
    {
        try
        {
            using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(EmbeddedIconResource);
            if (stream != null)
            {
                using var loaded = new Icon(stream, new System.Drawing.Size(size, size));
                return (Icon)loaded.Clone();
            }
        }
        catch
        {
            // 资源读取异常时回退内置矢量渲染
        }

        using var bmp = RenderShieldBitmap(size);
        IntPtr hIcon = bmp.GetHicon();
        using var temp = Icon.FromHandle(hIcon);
        var cloned = (Icon)temp.Clone();
        NativeMethods.DestroyIcon(hIcon);
        return cloned;
    }

    public static ImageSource CreateWindowIconSource(int size = 64)
    {
        try
        {
            using Stream? stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(EmbeddedIconResource);
            if (stream != null)
            {
                var decoder = BitmapDecoder.Create(
                    stream,
                    BitmapCreateOptions.PreservePixelFormat,
                    BitmapCacheOption.OnLoad);

                BitmapFrame? bestFrame = decoder.Frames
                    .OrderBy(f => Math.Abs(f.PixelWidth - size))
                    .FirstOrDefault();

                if (bestFrame != null)
                {
                    var cloned = (BitmapFrame)bestFrame.Clone();
                    cloned.Freeze();
                    return cloned;
                }
            }
        }
        catch
        {
            // 资源解码异常时回退内置矢量渲染
        }

        using var bmp = RenderShieldBitmap(size);
        IntPtr hBitmap = bmp.GetHbitmap();
        try
        {
            var src = Imaging.CreateBitmapSourceFromHBitmap(
                hBitmap,
                IntPtr.Zero,
                Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }
        finally
        {
            DeleteObject(hBitmap);
        }
    }

    [System.Runtime.InteropServices.DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    private static Bitmap RenderShieldBitmap(int size)
    {
        var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(System.Drawing.Color.Transparent);

        float pad = size * 0.08f;
        float w = size - pad * 2;
        float h = size - pad * 2;
        float cx = size / 2f;

        using var shieldPath = new GraphicsPath();
        shieldPath.StartFigure();
        shieldPath.AddLine(cx, pad, pad + w * 0.92f, pad + h * 0.16f);
        shieldPath.AddBezier(
            pad + w * 0.92f, pad + h * 0.16f,
            pad + w * 0.94f, pad + h * 0.62f,
            cx + w * 0.25f, pad + h * 0.88f,
            cx, pad + h);
        shieldPath.AddBezier(
            cx, pad + h,
            cx - w * 0.25f, pad + h * 0.88f,
            pad + w * 0.06f, pad + h * 0.62f,
            pad + w * 0.08f, pad + h * 0.16f);
        shieldPath.AddLine(pad + w * 0.08f, pad + h * 0.16f, cx, pad);
        shieldPath.CloseFigure();

        using var bgBrush = new System.Drawing.Drawing2D.LinearGradientBrush(
            new RectangleF(0, 0, size, size),
            System.Drawing.Color.FromArgb(255, 94, 181, 255),
            System.Drawing.Color.FromArgb(255, 255, 120, 184),
            45f);
        g.FillPath(bgBrush, shieldPath);

        using var borderPen = new System.Drawing.Pen(System.Drawing.Color.FromArgb(220, 236, 245, 255), Math.Max(1.2f, size * 0.05f));
        g.DrawPath(borderPen, shieldPath);

        float triSize = size * 0.30f;
        float offsetX = size * 0.03f;
        var triPoints = new[]
        {
            new PointF(cx - triSize * 0.38f + offsetX, cx - triSize * 0.56f),
            new PointF(cx + triSize * 0.62f + offsetX, cx),
            new PointF(cx - triSize * 0.38f + offsetX, cx + triSize * 0.56f)
        };
        using var whiteBrush = new SolidBrush(System.Drawing.Color.White);
        g.FillPolygon(whiteBrush, triPoints);

        return bmp;
    }
}
