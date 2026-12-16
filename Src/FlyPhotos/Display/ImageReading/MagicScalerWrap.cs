using System;
using System.IO;
using System.Runtime.Intrinsics;
using System.Threading;
using System.Threading.Tasks;
using FlyPhotos.Core.Model;
using FlyPhotos.Infra.Interop;
using Microsoft.Graphics.Canvas;
using PhotoSauce.MagicScaler;
using Windows.Graphics.DirectX;

namespace FlyPhotos.Display.ImageReading;

internal static class MagicScalerWrap
{
    static MagicScalerWrap()
    {
        CodecManager.Configure(codecs =>
        {
            codecs.Clear();
            codecs.UseWicCodecs(WicCodecPolicy.All);
        });
    }

    public static async Task<PreviewDisplayItem> GetResized(ICanvasResourceCreatorWithDpi ctrl, ImageFile file, int maxDimension = 800)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA) return await Task.Run(Action);
        return await Action();
        async Task<PreviewDisplayItem> Action()
        {
            // Locally by path without releasing the file: the small-image branch below reuses the shared
            // stream, and MagicScaler's own read handle doesn't block a delete for longer than the decode.
            byte[] bytes = await file.GetBytesIfNetworkAsync();
            var fileInfo = bytes != null ? ImageFileInfo.Load(bytes) : ImageFileInfo.Load(file.Path);
            int originalWidth = fileInfo.Frames[0].Width;
            int originalHeight = fileInfo.Frames[0].Height;
            var metadata = new ImageMetadata(originalWidth, originalHeight);
            var settings = new ProcessImageSettings { Width = maxDimension, Height = maxDimension, ResizeMode = CropScaleMode.Max, HybridMode = HybridScaleMode.Turbo };

            CanvasBitmap canvasBitmap;
            if (originalWidth <= maxDimension && originalHeight <= maxDimension)
            {
                // Small enough already: load it without resizing
                var stream = await file.GetStreamAsync();
                canvasBitmap = await CanvasBitmap.LoadAsync(ctrl, stream);
            }
            else
            {
                // Pulled here, not through WriteOutput: there a codec error is thrown inside a WIC callback,
                // which no catch can reach, and the process dies.
                using var pipeline = bytes != null
                    ? MagicImageProcessor.BuildPipeline(new MemoryStream(bytes, false), settings)
                    : MagicImageProcessor.BuildPipeline(file.Path, settings);
                var source = pipeline.PixelSource;
                int w = source.Width, h = source.Height;
                int bpp = source.Format == PixelFormats.Bgra32bpp ? 4 : source.Format == PixelFormats.Bgr24bpp ? 3
                    : source.Format == PixelFormats.Grey8bpp ? 1
                    : throw new NotSupportedException($"MagicScaler pixel format {source.Format}");
                var raw = new byte[w * h * bpp];
                source.CopyPixels(new System.Drawing.Rectangle(0, 0, w, h), w * bpp, raw);
                var pixels = ToPremultipliedBgra(raw, bpp);
                canvasBitmap = CanvasBitmap.CreateFromBytes(ctrl, pixels, w, h, DirectXPixelFormat.B8G8R8A8UIntNormalized);
            }

            return new PreviewDisplayItem(canvasBitmap, Origin.Disk, metadata);
        }
    }

    // MagicScaler hands out Grey8, Bgr24 or straight-alpha Bgra32; Win2D wants premultiplied BGRA.
    internal static unsafe byte[] ToPremultipliedBgra(byte[] src, int bpp)
    {
        int n = src.Length / bpp;
        if (bpp == 4)
        {
            fixed (byte* p = src) PixelUpload.Premultiply(p, n, 1, n * 4);
            return src;
        }
        var dst = new byte[n * 4];
        fixed (byte* ps = src, pd = dst)
        {
            int i = 0;
            if (bpp == 1)
            {
                // Expand 16 grey bytes -> 64 BGRA bytes (4 stores of 4 pixels) by duplicating each byte into B, G, R.
                if (Vector128.IsHardwareAccelerated && n >= 16)
                {
                    var alphaMask = Vector128.Create(0xFF000000u).AsByte();
                    var s0 = Vector128.Create((byte)0, 0, 0, 0, 1, 1, 1, 1, 2, 2, 2, 2, 3, 3, 3, 3);
                    var s1 = Vector128.Create((byte)4, 4, 4, 4, 5, 5, 5, 5, 6, 6, 6, 6, 7, 7, 7, 7);
                    var s2 = Vector128.Create((byte)8, 8, 8, 8, 9, 9, 9, 9, 10, 10, 10, 10, 11, 11, 11, 11);
                    var s3 = Vector128.Create((byte)12, 12, 12, 12, 13, 13, 13, 13, 14, 14, 14, 14, 15, 15, 15, 15);
                    for (int vecEnd = n - 15; i < vecEnd; i += 16)
                    {
                        var g = Vector128.Load(ps + i);
                        byte* d = pd + i * 4;
                        (Vector128.Shuffle(g, s0) | alphaMask).Store(d);
                        (Vector128.Shuffle(g, s1) | alphaMask).Store(d + 16);
                        (Vector128.Shuffle(g, s2) | alphaMask).Store(d + 32);
                        (Vector128.Shuffle(g, s3) | alphaMask).Store(d + 48);
                    }
                }
                for (; i < n; i++)
                {
                    byte g = ps[i];
                    byte* d = pd + i * 4;
                    d[0] = d[1] = d[2] = g;
                    d[3] = 255;
                }
            }
            else
            {
                // Expand 4 packed BGR pixels (12 bytes) -> 16 BGRA bytes by inserting an opaque alpha byte after each triple.
                if (Vector128.IsHardwareAccelerated && src.Length >= 16)
                {
                    var alphaMask = Vector128.Create(0xFF000000u).AsByte();
                    var expand = Vector128.Create((byte)0, 1, 2, 0, 3, 4, 5, 0, 6, 7, 8, 0, 9, 10, 11, 0);
                    // Load reads 16 bytes (12 used + 4 lookahead), so stop while 16 bytes remain in src.
                    for (int vecEnd = (src.Length - 16) / 3 + 1; i < vecEnd; i += 4)
                        (Vector128.Shuffle(Vector128.Load(ps + i * 3), expand) | alphaMask).Store(pd + i * 4);
                }
                for (; i < n; i++)
                {
                    byte* s = ps + i * 3, d = pd + i * 4;
                    d[0] = s[0];
                    d[1] = s[1];
                    d[2] = s[2];
                    d[3] = 255;
                }
            }
        }
        return dst;
    }
}