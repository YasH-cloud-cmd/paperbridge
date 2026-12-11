using System;

namespace PaperBridge;

internal sealed record PrintGeometry(int DpiX, int DpiY, int Width, int Height,
    int OffsetX, int OffsetY, int PrintableWidth, int PrintableHeight)
{
    public (int X, int Y) Map(double leftMm, double topMm) =>
        ((int)Math.Round(leftMm * DpiX / 25.4) - OffsetX, (int)Math.Round(topMm * DpiY / 25.4) - OffsetY);

    public void CheckForm(double widthMm, double heightMm)
    {
        if (DpiX <= 0 || DpiY <= 0 || PrintableWidth <= 0 || PrintableHeight <= 0 ||
            OffsetX < 0 || OffsetY < 0 || (long)OffsetX + PrintableWidth > Width || (long)OffsetY + PrintableHeight > Height ||
            Math.Abs(Width * 25.4 / DpiX - widthMm) > 1 || Math.Abs(Height * 25.4 / DpiY - heightMm) > 1)
            throw new InvalidOperationException("The device context reports a different paper form, orientation, or invalid printable bounds.");
    }
}
