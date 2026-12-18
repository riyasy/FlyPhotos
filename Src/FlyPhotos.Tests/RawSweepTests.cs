using System.Diagnostics;
using System.Text;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Infra.Interop;
using FlyPhotos.Tests.Display.Harness;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Tests;

/// <summary>
/// Opt-in: LibRaw and Rawler HQ, Decode RAW off and on, for every RAW under FLY_RAW_SWEEP_DIR, written to the CSV at
/// FLY_RAW_SWEEP_CSV with a Flags column where the two disagree. Colour management is off, so both show the
/// decoders' own pixels; the Space columns name the colour space the colour step would take them as.
/// </summary>
[TestClass]
public sealed class RawSweepTests
{
    private const int LargestJpeg = 1 << 20;

    private static readonly HashSet<string> RawExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".3fr", ".ari", ".arw", ".bay", ".cap", ".cr2", ".cr3", ".crm", ".crw", ".dcr", ".dcs", ".dng", ".drf",
        ".eip", ".erf", ".fff", ".iiq", ".k25", ".kdc", ".mef", ".mos", ".mrw", ".nef", ".nrw", ".orf", ".ori",
        ".pef", ".ptx", ".pxn", ".qtk", ".raf", ".raw", ".rw2", ".rwl", ".sr2", ".srf", ".srw"
    };

    private sealed record Result(string Kind, int W, int H, int Rot, long Ms, (int R, int G, int B)? Mean, string Space)
    {
        public bool Ok => W > 0;
        public (int W, int H) Oriented => Rot is 90 or 270 ? (H, W) : (W, H);
        public string Size => Ok ? $"{W}x{H}" : "";
        public string MeanText => Mean is { } m ? $"{m.R}/{m.G}/{m.B}" : "";
    }

    [TestMethod]
    public async Task Sweep()
    {
        string? dir = Environment.GetEnvironmentVariable("FLY_RAW_SWEEP_DIR");
        string? csv = Environment.GetEnvironmentVariable("FLY_RAW_SWEEP_CSV");
        if (dir is null || csv is null) Assert.Inconclusive("FLY_RAW_SWEEP_DIR / FLY_RAW_SWEEP_CSV not set");

        var files = Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .Where(f => RawExtensions.Contains(Path.GetExtension(f)))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToArray();

        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        using var writer = new StreamWriter(csv, false, new UTF8Encoding(false));
        writer.WriteLine("Folder,File,MB," +
                         "LibRawOff_Kind,LibRawOff_Size,LibRawOff_Rot,LibRawOff_Ms,LibRawOff_Mean,LibRawOff_Space," +
                         "RawlerOff_Kind,RawlerOff_Size,RawlerOff_Rot,RawlerOff_Ms,RawlerOff_Mean,RawlerOff_Space," +
                         "LibRawOn_Size,LibRawOn_Rot,LibRawOn_Ms,LibRawOn_Mean," +
                         "RawlerOn_Size,RawlerOn_Rot,RawlerOn_Ms,RawlerOn_Mean,Flags");

        int done = 0;
        foreach (var path in files)
        {
            AppConfig.Settings = new AppSettings { DecodeRawData = false, ColorManagement = Environment.GetEnvironmentVariable("FLY_RAW_SWEEP_CM") == "1" };
            var lOff = await Run(DecodeStep.LibRawHq, ctrl, path, LibRawOffKind(path, out var lSpace), lSpace);
            var rOff = await Run(DecodeStep.Rawler, ctrl, path, RawlerOffKind(ctrl, path, out var rSpace), rSpace);
            AppConfig.Settings = new AppSettings { DecodeRawData = true, ColorManagement = Environment.GetEnvironmentVariable("FLY_RAW_SWEEP_CM") == "1" };
            var lOn = await Run(DecodeStep.LibRawHq, ctrl, path, "develop", "sRGB");
            var rOn = await Run(DecodeStep.Rawler, ctrl, path, "render", "sRGB");

            var flags = new List<string>();
            Compare("OFF", lOff, rOff, flags, colourLimit: 30);
            if (lOff.Ok && rOff.Ok && lOff.Kind != rOff.Kind) flags.Add($"OFF_KIND({lOff.Kind}/{rOff.Kind})");
            if (lOff.Ok && rOff.Ok && BaseSpace(lOff.Space) != BaseSpace(rOff.Space))
                flags.Add($"OFF_SPACE({lOff.Space}/{rOff.Space})");
            Compare("ON", lOn, rOn, flags, colourLimit: 45);

            var dirName = Path.GetFileName(Path.GetDirectoryName(path)) ?? "";
            writer.WriteLine(string.Join(",", new[]
            {
                dirName, Path.GetFileName(path), (new FileInfo(path).Length / 1048576.0).ToString("0.0"),
                lOff.Kind, lOff.Size, lOff.Rot.ToString(), lOff.Ms.ToString(), lOff.MeanText, lOff.Space,
                rOff.Kind, rOff.Size, rOff.Rot.ToString(), rOff.Ms.ToString(), rOff.MeanText, rOff.Space,
                lOn.Size, lOn.Rot.ToString(), lOn.Ms.ToString(), lOn.MeanText,
                rOn.Size, rOn.Rot.ToString(), rOn.Ms.ToString(), rOn.MeanText, string.Join(" ", flags)
            }.Select(Quote)));
            writer.Flush();
            Console.WriteLine($"{++done}/{files.Length} {dirName}\\{Path.GetFileName(path)} {string.Join(" ", flags)}");
        }
    }

    // Size within 2% (crops differ), same orientation, mean colour within the limit; FAIL when only one decodes.
    private static void Compare(string mode, Result l, Result r, List<string> flags, int colourLimit)
    {
        if (!l.Ok || !r.Ok)
        {
            if (l.Ok != r.Ok) flags.Add($"{mode}_FAIL({(l.Ok ? "Rawler" : "LibRaw")}:{(l.Ok ? r.Kind : l.Kind)})");
            else flags.Add($"{mode}_BOTH_FAIL");
            return;
        }
        var (lw, lh) = l.Oriented;
        var (rw, rh) = r.Oriented;
        if (lw > lh != rw > rh && lw != lh && rw != rh) flags.Add($"{mode}_ORIENTATION({lw}x{lh}/{rw}x{rh})");
        else if (Math.Abs(lw - rw) > Math.Max(lw, rw) * 0.02 || Math.Abs(lh - rh) > Math.Max(lh, rh) * 0.02)
            flags.Add($"{mode}_SIZE({lw}x{lh}/{rw}x{rh})");
        if (l.Mean is { } a && r.Mean is { } b)
        {
            int d = Math.Max(Math.Abs(a.R - b.R), Math.Max(Math.Abs(a.G - b.G), Math.Abs(a.B - b.B)));
            if (d > colourLimit) flags.Add($"{mode}_COLOUR({d})");
        }
    }

    private static async Task<Result> Run(DecodeStep step, CanvasRenderTarget ctrl, string path, string kind, string space)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            var hq = (StaticHqDisplayItem?)await ImageReader.Run(step, ctrl, new ImageFile(path));
            long ms = sw.ElapsedMilliseconds;
            if (hq == null) return new Result("null", 0, 0, 0, ms, null, "");
            try
            {
                var s = hq.Bitmap.SizeInPixels;
                return new Result(kind, (int)s.Width, (int)s.Height, hq.Rotation, ms, Mean(hq.Bitmap), space);
            }
            finally
            {
                hq.Release();
            }
        }
        catch (Exception ex)
        {
            return new Result("error:" + ex.GetType().Name, 0, 0, 0, sw.ElapsedMilliseconds, null, "");
        }
    }

    // What LibRaw's decode-off HQ shows, and the colour space the colour step takes it as.
    private static string LibRawOffKind(string path, out string space)
    {
        try
        {
            using (var jpeg = NativeRawWrapper.Embedded(path, LargestJpeg))
            {
                if (jpeg != null)
                {
                    using var stream = jpeg.Open();
                    var (icc, adobe) = NativeWic.FromImage(stream.Stream);
                    space = icc != null ? IccName(icc) : adobe ? "AdobeRGB(exif)" : RawSpace(path);
                    return "embedded";
                }
            }
            space = "sRGB";
            return path.EndsWith(".cr3", StringComparison.OrdinalIgnoreCase) && CanonHevc.Read(path, true) != null
                ? "hevc" : "half-develop";
        }
        catch (Exception ex)
        {
            space = "";
            return "probe-error:" + ex.GetType().Name;
        }
    }

    // What Rawler's decode-off HQ shows. Rawler's preview is decoded pixels, so only the RAW's own tag gives its space.
    private static string RawlerOffKind(CanvasRenderTarget ctrl, string path, out string space)
    {
        try
        {
            var preview = RawlerWrapper.GetEmbeddedPreview(ctrl, path);
            if (preview != null)
            {
                preview.Release();
                space = RawSpace(path);
                return "embedded";
            }
            space = "sRGB";
            return path.EndsWith(".cr3", StringComparison.OrdinalIgnoreCase) && CanonHevc.Read(path, true) != null
                ? "hevc" : "render";
        }
        catch (Exception ex)
        {
            space = "";
            return "probe-error:" + ex.GetType().Name;
        }
    }

    private static string RawSpace(string path) => NativeWic.RawSaysAdobeRgb(path) ? "AdobeRGB(raw)" : "sRGB(raw)";

    private static string IccName(byte[] icc)
    {
        var s = RgbSpace.FromIcc(icc);
        return s == RgbSpace.AdobeRgb ? "AdobeRGB(icc)" : s == RgbSpace.Srgb ? "sRGB(icc)" : "other(icc)";
    }

    private static string BaseSpace(string space) => space.Split('(')[0];

    // Mean colour of the image, drawn down to 32x32.
    private static (int, int, int) Mean(CanvasBitmap bitmap)
    {
        using var small = new CanvasRenderTarget(bitmap.Device, 32, 32, 96);
        using (var ds = small.CreateDrawingSession())
            ds.DrawImage(bitmap, new Windows.Foundation.Rect(0, 0, 32, 32), bitmap.Bounds, 1,
                CanvasImageInterpolation.HighQualityCubic);
        var px = small.GetPixelBytes();
        long b = 0, g = 0, r = 0;
        for (int i = 0; i < px.Length; i += 4) { b += px[i]; g += px[i + 1]; r += px[i + 2]; }
        int n = px.Length / 4;
        return ((int)(r / n), (int)(g / n), (int)(b / n));
    }

    private static string Quote(string s) => s.Contains(',') || s.Contains('"') ? $"\"{s.Replace("\"", "\"\"")}\"" : s;
}
