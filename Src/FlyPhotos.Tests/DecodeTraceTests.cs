using FlyPhotos.Core.Model;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Services;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Tests;

/// <summary>
/// Opt-in golden decode-path recorder for refactoring parity checks.
/// Set <c>FLY_TRACE_DIRS</c> (semicolon-separated directories) and <c>FLY_TRACE_OUT</c> (output TSV path).
/// Inconclusive during normal test runs when those environment variables are not set.
/// </summary>
[TestClass]
public sealed class DecodeTraceTests
{
    public TestContext TestContext { get; set; } = null!;

    [TestMethod]
    public async Task RecordDecodePaths()
    {
        string? dirsEnv = Environment.GetEnvironmentVariable("FLY_TRACE_DIRS");
        string? outPath = Environment.GetEnvironmentVariable("FLY_TRACE_OUT");
        if (string.IsNullOrWhiteSpace(dirsEnv) || string.IsNullOrWhiteSpace(outPath))
            Assert.Inconclusive("FLY_TRACE_DIRS / FLY_TRACE_OUT not set");

        AppConfig.Settings = new AppSettings();
        using var device = CreateDevice();
        using var canvas = new CanvasRenderTarget(device, 1, 1, 96);
        ImagePipeline.Initialize(canvas);

        var rows = new List<string> { "file\tmode\tformat\tsteps\toutcome" };
        var dirs = dirsEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir)) Assert.Fail($"Directory not found: {dir}");
            var label = Path.GetFileName(dir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            var files = Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories)
                .Where(f => CodecDiscovery.SupportedExtensions.Contains(Path.GetExtension(f)))
                .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            foreach (var path in files)
            {
                var rel = label + "/" + Path.GetRelativePath(dir, path).Replace('\\', '/');
                await TraceFileAsync(canvas, path, rel, rows);
            }
        }

        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        await File.WriteAllLinesAsync(outPath, rows);
        TestContext.WriteLine($"Wrote {rows.Count - 1} trace rows to {outPath}");
    }

    private static async Task TraceFileAsync(
        ICanvasResourceCreatorWithDpi canvas, string path, string rel, List<string> rows)
    {
        // 1. Preview Light (+ Heavy if handed off)
        PreviewHint heavyHint = default;
        bool needsHeavy = false;
        {
            var steps = new List<string>();
            using var file = new ImageFile(path);
            var (outcome, format) = await ImagePipeline.DecodePreviewWithTraceAsync(canvas, file, PreviewCost.Light,
                onAttempt: steps.Add);
            try
            {
                rows.Add($"{rel}\tPreviewLight\t{format}\t{string.Join("->", steps)}\t{DescribePreview(outcome)}");
                if (outcome.Kind == PreviewOutcomeKind.NeedsHeavy)
                {
                    needsHeavy = true;
                    heavyHint = outcome.Hint;
                }
            }
            finally { outcome.Item?.Release(); }
        }

        if (needsHeavy)
        {
            var steps = new List<string>();
            using var file = new ImageFile(path);
            var (outcome, format) = await ImagePipeline.DecodePreviewWithTraceAsync(canvas, file, PreviewCost.Heavy,
                hint: heavyHint, onAttempt: steps.Add);
            try
            {
                rows.Add($"{rel}\tPreviewHeavy\t{format}\t{string.Join("->", steps)}\t{DescribePreview(outcome)}");
            }
            finally { outcome.Item?.Release(); }
        }

        // 2. HQ (+ Large if oversized)
        {
            var steps = new List<string>();
            using var file = new ImageFile(path);
            var (hq, format) = await ImagePipeline.DecodeHqWithTraceAsync(canvas, file, onAttempt: steps.Add);
            string outcome;
            if (hq.Kind == HqOutcomeKind.Loaded && hq.Item != null)
            {
                outcome = DescribeItem(hq.Item);
                hq.Item.Release();
            }
            else
            {
                outcome = hq.IsOversized ? "Failed(Oversized)" : "Failed";
            }
            rows.Add($"{rel}\tHq\t{format}\t{string.Join("->", steps)}\t{outcome}");
        }

        // 3. FirstPreview (with OpenExitZoom off)
        {
            var first = await ImagePipeline.LoadFirstPhotoAsync(canvas, path);
            try
            {
                var desc = first.Kind == FirstLoadKind.DeferToTiledHq ? "DeferToTiledHq"
                    : first.Item != null ? DescribeItem(first.Item) : "ErrorScreen";
                rows.Add($"{rel}\tFirstPreview\t-\t-\t{desc}");
            }
            finally
            {
                if (first.Item is { Origin: not Origin.ErrorScreen }) first.Item.Release();
            }
        }
    }

    private static string DescribePreview(PreviewOutcome o) => o.Kind switch
    {
        PreviewOutcomeKind.Loaded => $"Loaded({o.Item?.Origin})",
        PreviewOutcomeKind.NeedsHeavy => $"NeedsHeavy(idx={o.Hint.StartIndex},size={FormatSize(o.Hint.Size)})",
        PreviewOutcomeKind.DeferredToHq => $"DeferredToHq({FormatSize(o.Size)})",
        _ => "Failed"
    };

    private static string DescribeItem(DisplayItem item) => item switch
    {
        { Origin: Origin.ErrorScreen } => "ErrorScreen",
        PreviewDisplayItem p => $"Preview({p.Origin})",
        AnimatedHqDisplayItem a => $"AnimatedHq({a.Format})",
        MultiPageHqDisplayItem m => $"MultiPageHq(pages={m.PageOrder.Length})",
        TiledHqDisplayItem t => $"TiledHq({t.Pyramid.FullWidth}x{t.Pyramid.FullHeight})",
        SvgHqDisplayItem => "SvgHq",
        PdfHqDisplayItem p => $"PdfHq(pages={p.PageCount})",
        StaticHqDisplayItem => "StaticHq",
        _ => item.GetType().Name
    };

    private static string FormatSize(ImageSize? s) => s is { IsValid: true } v ? $"{v.Width}x{v.Height}" : "none";

    private static CanvasDevice CreateDevice()
    {
        try { return new CanvasDevice(); }
        catch { return new CanvasDevice(forceSoftwareRenderer: true); }
    }
}
