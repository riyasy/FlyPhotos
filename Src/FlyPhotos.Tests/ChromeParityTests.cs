using System.Diagnostics;
using System.Text;
using System.Text.Json;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Tests.Display.Harness;
using Microsoft.Graphics.Canvas;
using Microsoft.Win32;

namespace FlyPhotos.Tests;

/// <summary>
/// Fly's HQ next to Chrome's: Chrome (headless, its own throwaway profile) draws each corpus image onto an sRGB canvas,
/// and the mean colour of a 32-column grid is compared with Fly's HQ, colour management off and on. Needs
/// FLY_CM_CORPUS (the color_management folder) and Chrome; the report goes to %TEMP%\fly_chrome_parity.
/// </summary>
[TestClass]
public sealed class ChromeParityTests
{
    private const int Cols = 32;
    private static readonly string Work = Path.Combine(Path.GetTempPath(), "fly_chrome_parity");

    // Reads every image, then writes its grid means into the page before Chrome dumps the DOM.
    private const string Page = """
        <pre id=out></pre><script>
        const files = decodeURIComponent(location.hash.slice(1)).split('|');
        for (const f of files) { const i = document.createElement('img'); i.src = 'file:///' + f; document.body.appendChild(i); }
        onload = () => { const res = {}; for (const img of document.images) {
          const w = img.naturalWidth, h = img.naturalHeight, cols = COLS, rows = Math.max(1, Math.round(cols * h / w));
          const c = document.createElement('canvas'); c.width = w; c.height = h;
          const x = c.getContext('2d', { colorSpace: 'srgb', willReadFrequently: true }); x.drawImage(img, 0, 0);
          const d = x.getImageData(0, 0, w, h).data, g = new Float64Array(cols * rows * 3), n = new Float64Array(cols * rows);
          for (let y = 0; y < h; y++) { const r = Math.min(rows - 1, Math.floor(y * rows / h));
            for (let xx = 0; xx < w; xx++) { const k = r * cols + Math.min(cols - 1, Math.floor(xx * cols / w)), p = (y * w + xx) * 4;
              const a = d[p + 3] / 255; // premultiplied, as Fly's bitmaps are
              g[k * 3] += d[p] * a; g[k * 3 + 1] += d[p + 1] * a; g[k * 3 + 2] += d[p + 2] * a; n[k]++; } }
          for (let k = 0; k < n.length; k++) for (let ch = 0; ch < 3; ch++) g[k * 3 + ch] /= n[k];
          res[decodeURI(img.src)] = { w, h, g: Array.from(g) }; }
          out.textContent = JSON.stringify(res); };
        </script>
        """;

    [TestMethod]
    public async Task Fly_matches_chrome_with_colour_management_on()
    {
        var corpus = Environment.GetEnvironmentVariable("FLY_CM_CORPUS");
        var chrome = Registry.GetValue(@"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\chrome.exe", "", null) as string;
        if (corpus == null || chrome == null) Assert.Inconclusive("FLY_CM_CORPUS not set or Chrome not installed");

        var files = Directory.GetFiles(Path.Combine(corpus, "patches"))
            .Concat(Directory.GetFiles(Path.Combine(corpus, "photos"), "*mp_*").Where(f => !Path.GetFileName(f).StartsWith("48mp")))
            .Append(Path.Combine(corpus, @"photos\real_ultrahdr-p3.jpg"))
            .Where(f => Path.GetExtension(f) is ".jpg" or ".png" or ".webp" or ".avif" or ".gif")
            .Where(f => !Path.GetFileName(f).StartsWith("mis-")) // another format inside
            .ToList();
        var reference = ChromeGrids(chrome, files);

        var report = new StringBuilder($"{"file",-26} {"off mean",8} {"off max",7} {"on mean",8} {"on max",7}  expect\n");
        var failures = new List<string>();
        using var ctrl = new CanvasRenderTarget(TestGpu.Device, 1, 1, 96);
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            var chromeGrid = reference[file.Replace('\\', '/')];
            var (offMean, offMax) = Diff(await FlyGrid(ctrl, file, false, chromeGrid.W, chromeGrid.H), chromeGrid.G);
            var (onMean, onMax) = Diff(await FlyGrid(ctrl, file, true, chromeGrid.W, chromeGrid.H), chromeGrid.G);
            // Chrome ignores EXIF colour spaces. CMYK: WIC's CMM vs skcms. AVIF: libheif and Chrome decode up to 3 levels
            // apart (chroma edges, extreme greens), which a wide-gamut conversion magnifies on the synthetic patches.
            var (meanTol, maxTol) = name.StartsWith("cmyk") ? (3, 6) : name.EndsWith(".avif") ? (3, 13) : (1.5, 6);
            string expect = name.StartsWith("adobe-exif") ? "Chrome ignores EXIF R03"
                : onMean <= meanTol && onMax <= maxTol ? "match" : "MISMATCH";
            if (expect == "MISMATCH") failures.Add(name);
            report.AppendLine($"{name,-26} {offMean,8:F2} {offMax,7:F1} {onMean,8:F2} {onMax,7:F1}  {expect}");
        }
        File.WriteAllText(Path.Combine(Work, "report.txt"), report.ToString());
        Assert.AreEqual(0, failures.Count, $"Fly differs from Chrome with colour management on:\n{report}");
    }

    // Fly's HQ, as the app decodes it, averaged over the same grid as Chrome's.
    private static async Task<double[]> FlyGrid(CanvasRenderTarget ctrl, string file, bool colorManaged, int w, int h)
    {
        AppConfig.Settings = new AppSettings { ColorManagement = colorManaged };
        var item = (await ImagePipeline.LoadHqAsync(ctrl, file)).Item;
        try
        {
            var size = item!.Bitmap.SizeInPixels;
            Assert.AreEqual((w, h), ((int)size.Width, (int)size.Height), $"{file}: size");
            var px = item.Bitmap.GetPixelBytes();
            int red = item.Bitmap.Format == Windows.Graphics.DirectX.DirectXPixelFormat.R8G8B8A8UIntNormalized ? 0 : 2, blue = 2 - red;
            int rows = Math.Max(1, (int)Math.Round(Cols * (double)h / w));
            var g = new double[Cols * rows * 3];
            var n = new double[Cols * rows];
            for (int y = 0; y < h; y++)
            {
                int r = Math.Min(rows - 1, y * rows / h);
                for (int x = 0; x < w; x++)
                {
                    int k = r * Cols + Math.Min(Cols - 1, x * Cols / w), p = (y * w + x) * 4;
                    g[k * 3] += px[p + red]; g[k * 3 + 1] += px[p + 1]; g[k * 3 + 2] += px[p + blue]; n[k]++;
                }
            }
            for (int k = 0; k < n.Length; k++) for (int c = 0; c < 3; c++) g[k * 3 + c] /= n[k];
            return g;
        }
        finally
        {
            item?.Release();
        }
    }

    // Mean and largest per-cell difference (the worst channel), in 8-bit levels.
    private static (double Mean, double Max) Diff(double[] a, double[] b)
    {
        double sum = 0, max = 0;
        for (int k = 0; k < a.Length; k += 3)
        {
            double d = Math.Max(Math.Abs(a[k] - b[k]), Math.Max(Math.Abs(a[k + 1] - b[k + 1]), Math.Abs(a[k + 2] - b[k + 2])));
            sum += d; max = Math.Max(max, d);
        }
        return (sum / (a.Length / 3), max);
    }

    private sealed record Grid(int W, int H, double[] G);

    private static Dictionary<string, Grid> ChromeGrids(string chrome, List<string> files)
    {
        Directory.CreateDirectory(Work);
        var page = Path.Combine(Work, "grid.html");
        File.WriteAllText(page, Page.Replace("COLS", Cols.ToString()));
        var url = new Uri(page).AbsoluteUri + "#" + Uri.EscapeDataString(string.Join('|', files.Select(f => f.Replace('\\', '/'))));
        var psi = new ProcessStartInfo(chrome)
        {
            RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true,
            ArgumentList = { "--headless=new", "--allow-file-access-from-files", "--force-color-profile=srgb",
                $"--user-data-dir={Path.Combine(Work, "profile")}", "--dump-dom", url }
        };
        using var p = Process.Start(psi)!;
        var dom = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        int start = dom.IndexOf("<pre id=\"out\">", StringComparison.Ordinal) + 14, end = dom.IndexOf("</pre>", start, StringComparison.Ordinal);
        using var doc = JsonDocument.Parse(System.Net.WebUtility.HtmlDecode(dom[start..end]));
        return doc.RootElement.EnumerateObject().ToDictionary(
            e => e.Name.Replace("file:///", ""),
            e => new Grid(e.Value.GetProperty("w").GetInt32(), e.Value.GetProperty("h").GetInt32(),
                e.Value.GetProperty("g").EnumerateArray().Select(v => v.GetDouble()).ToArray()));
    }
}
