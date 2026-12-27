using System.Diagnostics;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Configuration;
using Microsoft.Graphics.Canvas;

namespace FlyPhotos.Tests;

/// <summary>
/// HQ load time, peak commit and leftover commit for one file through the real reader, on the GPU. Set
/// FLY_NATIVE_BENCH to "heif|avif|dds|raw|png|tiff|magick|large|largewic|largemagick;path" and FLY_NATIVE_BENCH_OUT to a TSV file.
/// Set FLY_NATIVE_BENCH_NO_GC=1 to leave collections to the runtime between loads. One file per process.
/// </summary>
[TestClass]
public sealed class NativeImageMemoryBenchTests
{
    [TestMethod]
    public async Task Bench()
    {
        string? spec = Environment.GetEnvironmentVariable("FLY_NATIVE_BENCH");
        string? outFile = Environment.GetEnvironmentVariable("FLY_NATIVE_BENCH_OUT");
        if (spec is null || outFile is null) Assert.Inconclusive("FLY_NATIVE_BENCH / FLY_NATIVE_BENCH_OUT not set");
        var (kind, path) = (spec.Split(';')[0], spec.Split(';')[1]);
        AppConfig.Settings = new AppSettings { DecodeRawData = true };

        using var device = new CanvasDevice();
        using var ctrl = new CanvasRenderTarget(device, 1, 1, 96);
        await Load(kind, path, ctrl); // warm-up
        Collect();
        long afterWarmUp = Commit().current;
        bool collect = Environment.GetEnvironmentVariable("FLY_NATIVE_BENCH_NO_GC") != "1";
        long allocated = GC.GetTotalAllocatedBytes(true);

        var times = new List<double>();
        for (int i = 0; i < 5; i++)
        {
            var sw = Stopwatch.StartNew();
            await Load(kind, path, ctrl);
            times.Add(sw.Elapsed.TotalMilliseconds);
            if (collect) Collect();
        }
        long perLoad = (GC.GetTotalAllocatedBytes(true) - allocated) / times.Count;
        var (current, peak) = Commit();
        times.Sort();
        File.AppendAllText(outFile, $"{kind}\t{Path.GetFileName(path)}\t{times[2]:F1} ms\tpeak {peak >> 20} MB" +
                                    $"\tleft after 5 loads {(current - afterWarmUp) >> 20} MB" +
                                    $"\tmanaged per load {perLoad:N0} bytes{Environment.NewLine}");
    }

    private static async Task Load(string kind, string path, CanvasRenderTarget ctrl)
    {
        using var file = new ImageFile(path);
        DisplayItem? item = kind switch
        {
            "heif" => (await NativeHeifReader.GetHq(ctrl, file)).Item,
            "avif" => (await NativeAvifReader.GetHq(ctrl, file)).Item,
            "png" => (await PngReader.GetHq(ctrl, file)).Item,
            "tiff" => (await TiffReader.GetHq(ctrl, file)).Item,
            "dds" => NativeDdsReader.GetHq(ctrl, path),
            "raw" => RawlerWrapper.GetHq(ctrl, path),
            "magick" => MagickNetWrap.GetHq(ctrl, path),
            "large" => LargeImageReader.DecodeHeif(ctrl, path, CancellationToken.None),
            "largewic" => await LargeImageReader.DecodeWic(ctrl, file, CancellationToken.None),
            "largemagick" => LargeImageReader.DecodeMagick(ctrl, path, CancellationToken.None),
            _ => throw new ArgumentException(kind),
        };
        Assert.IsNotNull(item?.Bitmap);
        item.Release();
    }

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    // Commit charge (psapi PagefileUsage / PeakPagefileUsage) under .NET's names.
    private static (long current, long peak) Commit()
    {
        using var p = Process.GetCurrentProcess();
        return (p.PagedMemorySize64, p.PeakPagedMemorySize64);
    }
}
