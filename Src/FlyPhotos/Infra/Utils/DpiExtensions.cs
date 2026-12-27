#nullable enable
using Windows.Foundation;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Size = FlyPhotos.Core.Model.Size;

namespace FlyPhotos.Infra.Utils;

internal static class DpiExtensions
{
    public static Size GetSize(this CanvasAnimatedControl canvasControl)
    {
        // CanvasAnimatedControl.Size is already in DIPs; multiply by DPI scale for physical pixels.
        double scale  = canvasControl.Dpi / 96.0;
        double width  = canvasControl.Size.Width  * scale;
        double height = canvasControl.Size.Height * scale;
        return new Size(width, height);
    }

    public static Point AdjustForDpi(this Point logicalPoint, CanvasAnimatedControl canvasControl)
    {
        double scale = canvasControl.Dpi / 96.0;
        return new Point(logicalPoint.X * scale, logicalPoint.Y * scale);
    }

    public static double AdjustForDpi(this double val, CanvasAnimatedControl canvasControl)
    {
        double scale = canvasControl.Dpi / 96.0;
        return val * scale;
    }

    public static Size AdjustForDpi(this Windows.Foundation.Size foundationSize, CanvasAnimatedControl canvasControl)
    {
        double scale = canvasControl.Dpi / 96.0;
        return new Size(foundationSize.Width * scale, foundationSize.Height * scale);
    }
}