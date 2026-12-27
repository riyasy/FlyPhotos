using System.Diagnostics;
using System.Reflection;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Services;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Tests;

/// <summary>
/// Opt-in image reader profiler, replacing the removed FlyProfilerWindow.
/// Both tests are inconclusive during normal suite runs until their environment variables are set:
/// - <see cref="ProfileFolder"/>: set <c>FLY_PROFILE_DIR</c> (optional: <c>FLY_PROFILE_OUT</c>,
///   <c>FLY_PROFILE_MODE</c>=both|hq|preview, <c>FLY_PROFILE_CHECK_LOCK</c>=1).
/// - <see cref="ProfileCsv"/>: set <c>FLY_PROFILE_CSV</c> (optional: <c>FLY_PROFILE_OUT</c>).
/// </summary>
[TestClass]
public sealed class ReaderProfilerTests
{
    public TestContext TestContext { get; set; } = null!;

    private readonly record struct ProbeResult(
        bool Success, long ElapsedMs, string FunctionUsed, bool Fallback, bool? Locked = null);

    // The full-image readers read the settings.
    [TestInitialize]
    public void UseDefaultSettings() => AppConfig.Settings = new AppSettings();

    [TestMethod]
    public async Task ProfileFolder()
    {
        string? folder = Environment.GetEnvironmentVariable("FLY_PROFILE_DIR");
        if (string.IsNullOrWhiteSpace(folder))
            Assert.Inconclusive("FLY_PROFILE_DIR not set");
        if (!Directory.Exists(folder))
            Assert.Fail($"FLY_PROFILE_DIR does not exist: {folder}");

        var files = Directory
            .GetFiles(folder, "*", new EnumerationOptions { IgnoreInaccessible = true })
            .Where(f => CodecDiscovery.SupportedExtensions.Contains(Path.GetExtension(f)))
            .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (files.Length == 0)
            Assert.Inconclusive($"No supported image files in {folder}");

        string mode = (Environment.GetEnvironmentVariable("FLY_PROFILE_MODE") ?? "both").Trim();
        bool runHq = mode.Equals("both", StringComparison.OrdinalIgnoreCase) ||
                     mode.Equals("hq", StringComparison.OrdinalIgnoreCase);
        bool runPreview = mode.Equals("both", StringComparison.OrdinalIgnoreCase) ||
                          mode.Equals("preview", StringComparison.OrdinalIgnoreCase);
        string? lockEnv = Environment.GetEnvironmentVariable("FLY_PROFILE_CHECK_LOCK");
        bool checkLock = string.Equals(lockEnv, "1", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(lockEnv, "true", StringComparison.OrdinalIgnoreCase);

        var outLines = new List<string>
        {
            "fileName,gethq status,time taken gethq (ms),gethq function used,gethq fallback,FileLocked," +
            "getpreview status,getpreview (ms),getpreview function used,getpreview fallback"
        };

        using var device = CreateDevice();
        using var canvas = new CanvasRenderTarget(device, 1, 1, 96);

        for (int i = 0; i < files.Length; i++)
        {
            var file = files[i];

            string hqStatus = "", hqMs = "", hqFunc = "", hqFallback = "", fileLocked = "";
            if (runHq)
            {
                var hq = await Probe(canvas, file, isPreview: false, checkLock);
                hqStatus = hq.Success.ToString();
                hqMs = hq.ElapsedMs.ToString();
                hqFunc = hq.FunctionUsed;
                hqFallback = hq.Fallback.ToString();
                fileLocked = hq.Locked?.ToString() ?? "";
            }

            string pvStatus = "", pvMs = "", pvFunc = "", pvFallback = "";
            if (runPreview)
            {
                var pv = await Probe(canvas, file, isPreview: true, checkLock: false);
                pvStatus = pv.Success.ToString();
                pvMs = pv.ElapsedMs.ToString();
                pvFunc = pv.FunctionUsed;
                pvFallback = pv.Fallback.ToString();
            }

            outLines.Add(string.Join(",",
                CsvEscape(file),
                hqStatus, hqMs, hqFunc, hqFallback, fileLocked,
                pvStatus, pvMs, pvFunc, pvFallback));
        }

        string outPath = Environment.GetEnvironmentVariable("FLY_PROFILE_OUT") is { Length: > 0 } customOut
            ? customOut
            : Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                DateTime.Now.ToString("yyyy-MM-ddTHH-mm-ss") + "_ProfileResult.csv");

        await File.WriteAllLinesAsync(outPath, outLines);
        TestContext.WriteLine($"Profiled {files.Length} files. Output: {outPath}");
    }

    [TestMethod]
    public async Task ProfileCsv()
    {
        string? inputPath = Environment.GetEnvironmentVariable("FLY_PROFILE_CSV");
        if (string.IsNullOrWhiteSpace(inputPath))
            Assert.Inconclusive("FLY_PROFILE_CSV not set");
        if (!File.Exists(inputPath))
            Assert.Fail($"FLY_PROFILE_CSV does not exist: {inputPath}");

        var lines = await File.ReadAllLinesAsync(inputPath);
        if (lines.Length < 2)
            Assert.Inconclusive("CSV has no data rows.");

        string outPath = Environment.GetEnvironmentVariable("FLY_PROFILE_OUT") is { Length: > 0 } customOut
            ? customOut
            : Path.Combine(
                Path.GetDirectoryName(inputPath) ?? ".",
                DateTime.Now.ToString("yyyyMMdd_HHmmss_") + Path.GetFileNameWithoutExtension(inputPath) + "_Result.csv");

        var headers = lines[0].Split(',').Select(h => h.Trim()).ToArray();
        var outLines = new List<string> { lines[0] };

        using var device = CreateDevice();
        using var canvas = new CanvasRenderTarget(device, 1, 1, 96);

        for (int i = 1; i < lines.Length; i++)
        {
            var line = lines[i];
            if (string.IsNullOrWhiteSpace(line)) continue;

            var parts = line.Split(',').Select(p => p.Trim()).ToArray();
            if (parts.Length < 1) continue;

            var imagePath = parts[0];
            var functionMap = new Dictionary<string, Func<Task<bool>>>
            {
                // Readers outside the decoder chains, kept for comparison runs.
                ["GifReader.GetFirstFrameFullSize"] = async () =>
                {
                    using var f = new ImageFile(imagePath);
                    (await GifReader.GetFirstFrameFullSize(canvas, f)).Release();
                    return true;
                },
                ["PngReader.GetFirstFrameFullSize"] = async () =>
                {
                    using var f = new ImageFile(imagePath);
                    (await PngReader.GetFirstFrameFullSize(canvas, f)).Release();
                    return true;
                },
                ["TiffReader.GetFirstFrameFullSize"] = async () =>
                {
                    using var f = new ImageFile(imagePath);
                    (await TiffReader.GetFirstFrameFullSize(canvas, f)).Release();
                    return true;
                },
                ["RawlerWrapper.GetEmbeddedPreview"] = () =>
                {
                    var item = RawlerWrapper.GetEmbeddedPreview(canvas, imagePath);
                    item?.Release();
                    return Task.FromResult(item != null);
                },
            };
            foreach (var decoder in typeof(Decoders).GetFields(BindingFlags.Public | BindingFlags.Static).Select(f => f.GetValue(null)))
            {
                // Two variants of one decoder share a name and a reader, so either will do.
                if (decoder is PreviewDecoder p)
                    functionMap[p.Name] = () => RunOne(imagePath, async file => (await p.Execute(canvas, file, default)).Item);
                else if (decoder is HqDecoder hq)
                    functionMap[hq.Name] = () => RunOne(imagePath, async file => (await hq.Execute(canvas, file, default)).Item);
            }

            var outRow = new string[headers.Length];
            outRow[0] = imagePath;

            for (int c = 1; c < headers.Length; c++)
            {
                var cellValue = c < parts.Length ? parts[c] : "";
                outRow[c] = functionMap.TryGetValue(headers[c], out var action)
                    ? await MeasureAsync(cellValue, action)
                    : "";
            }

            outLines.Add(string.Join(",", outRow));
        }

        await File.WriteAllLinesAsync(outPath, outLines);
        TestContext.WriteLine($"Processed {lines.Length - 1} rows. Output: {outPath}");
    }

    // Prefer a real hardware device so GPU upload timings match the app; fall back to WARP if unavailable.
    private static CanvasDevice CreateDevice()
    {
        try { return new CanvasDevice(); }
        catch { return new CanvasDevice(forceSoftwareRenderer: true); }
    }

    private static async Task<bool> RunOne(string path, Func<ImageFile, Task<DisplayItem?>> run)
    {
        using var file = new ImageFile(path);
        var item = await run(file);
        item?.Release();
        return item != null;
    }

    private static async Task<ProbeResult> Probe(
        ICanvasResourceCreatorWithDpi d, string path, bool isPreview, bool checkLock)
    {
        if (!File.Exists(path)) return new ProbeResult(false, 0, "FileNotFound", false);

        var attempts = 0;
        var lastReader = "";
        DisplayItem? item = null;
        var sw = Stopwatch.StartNew();
        try
        {
            using var file = new ImageFile(path);
            if (isPreview)
            {
                var (outcome, _) = await ImagePipeline.DecodePreviewWithTraceAsync(d, file, PreviewCost.Heavy, onAttempt: step =>
                {
                    attempts++;
                    lastReader = step;
                });
                item = outcome.Item;
                if (outcome.Kind == PreviewOutcomeKind.DeferredToHq) lastReader = "DeferredToHq";
            }
            else
            {
                var (outcome, _) = await ImagePipeline.DecodeHqWithTraceAsync(d, file, onAttempt: step =>
                {
                    attempts++;
                    lastReader = step;
                });
                item = outcome.Kind == HqOutcomeKind.Loaded ? outcome.Item : null;
            }
        }
        catch { /* Recorded as Success = false for timing output. */ }
        sw.Stop();

        // Checked while the item is still alive, after ImageFile's own stream is closed.
        bool? locked = checkLock && item != null ? IsFileLocked(path) : null;
        item?.Release();
        return new ProbeResult(item != null, sw.ElapsedMilliseconds, lastReader, attempts > 1, locked);
    }

    private static bool IsFileLocked(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (dir == null) return false;
        var renamed = Path.Combine(dir, "ren_" + Path.GetFileName(path));
        try
        {
            File.Move(path, renamed);
            File.Move(renamed, path);
            return false;
        }
        catch
        {
            try { if (File.Exists(renamed) && !File.Exists(path)) File.Move(renamed, path); } catch { /* best-effort restore */ }
            return true;
        }
    }

    private static async Task<string> MeasureAsync(string callFlag, Func<Task<bool>> action)
    {
        if (!string.Equals(callFlag, "Yes", StringComparison.OrdinalIgnoreCase))
            return "";

        var sw = Stopwatch.StartNew();
        bool success = false;
        try { success = await action(); }
        catch { /* Ignore failure for timing purposes. */ }
        sw.Stop();
        return success ? sw.ElapsedMilliseconds.ToString() : "Failed";
    }

    private static string CsvEscape(string value) =>
        value.Contains(',') || value.Contains('"')
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
}
