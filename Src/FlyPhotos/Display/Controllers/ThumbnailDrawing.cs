using System;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using FlyPhotos.Display.Canvas;
using Windows.Foundation;

namespace FlyPhotos.Display.Controllers;

/// <summary>Draws the shared centre crop for thumbnail tiles and their loading graphic.</summary>
internal static class ThumbnailDrawing
{
    /// <summary>Fills a rounded square with the rotated bitmap; rebinds and transforms the caller's brush.</summary>
    public static void Draw(CanvasDrawingSession session, CanvasImageBrush brush, CanvasBitmap bitmap,
        Rect destination, float radius, int rotation)
    {
        var size = bitmap.Size;
        float scale = (float)(destination.Width / Math.Min(size.Width, size.Height));
        brush.Image = bitmap;
        brush.Transform = Matrix3x2.CreateTranslation((float)(-size.Width / 2), (float)(-size.Height / 2))
                          * Matrix3x2.CreateScale(scale)
                          * View.RotationMatrix(rotation)
                          * Matrix3x2.CreateTranslation((float)(destination.X + destination.Width / 2),
                              (float)(destination.Y + destination.Height / 2));
        session.FillRoundedRectangle(destination, radius, radius, brush);
    }
}
