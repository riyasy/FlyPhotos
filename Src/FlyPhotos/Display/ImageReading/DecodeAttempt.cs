#nullable enable
using System;
using System.Threading;
using System.Threading.Tasks;
using FlyPhotos.Core.Model;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Services;
using Microsoft.Graphics.Canvas;
using NLog;

namespace FlyPhotos.Display.ImageReading;

/// <summary>
/// One pass over a file, decoding it as one format: what is known so far, and how a single decoder step is run.
/// <para>
/// A file starts as the format its name says, or the one the light preview pass found. When its header shows a format
/// with other decoders, <see cref="MustRetry"/> is set: the pass stops, its result is ignored, and a second pass
/// decodes the file as that format.
/// </para>
/// </summary>
/// <param name="ctrl">The Win2D resource creator the bitmaps are made on.</param>
/// <param name="file">The open file; the caller disposes it.</param>
/// <param name="identity">The format to decode it as.</param>
/// <param name="plan">The decoders to try; null takes them from <see cref="FormatRegistry"/>.</param>
/// <param name="probe">What an earlier pass learned about the size.</param>
/// <param name="headerChecked">The header was already read, so <paramref name="identity"/> is final.</param>
/// <param name="onStep">Called with the name of each decoder as it is run.</param>
/// <param name="ct">Cancels the decoders that support it.</param>
internal sealed class DecodeAttempt(
    ICanvasResourceCreatorWithDpi ctrl, ImageFile file, ImageIdentity identity, FormatPlan? plan = null,
    ImageProbe probe = default, bool headerChecked = false, Action<string>? onStep = null, CancellationToken ct = default)
{
    /// <summary>Bytes read by the header check; covers every signature <see cref="ImageFormats.Detect"/> knows.</summary>
    private const int HeaderSniffSize = 64;

    /// <summary>Logs failed decoders and wrong extensions.</summary>
    private static readonly Logger Logger = LogManager.GetCurrentClassLogger();

    /// <summary>The format the header showed, when it needs other decoders; null otherwise.</summary>
    private ImageIdentity? _wrongFormat;

    /// <summary>A decoder that reads only its own format has failed: the first hint of a wrong extension.</summary>
    private bool _strictDecoderFailed;

    /// <summary>The file being decoded.</summary>
    public ImageFile File => file;

    /// <summary>The format it is decoded as; the header check may correct it.</summary>
    public ImageIdentity Identity { get; private set; } = identity;

    /// <summary>The decoders for <see cref="Identity"/>.</summary>
    public FormatPlan Plan { get; private set; } = plan ?? PlanFor(identity);

    /// <summary>The size and header data learned so far.</summary>
    public ImageProbe Probe { get; set; } = probe;

    /// <summary>The header is read at most once per file; after that, <see cref="Identity"/> is final.</summary>
    public bool HeaderChecked { get; private set; } = headerChecked;

    /// <summary>This is the second pass, over the format the header showed.</summary>
    public bool IsRetry { get; private init; }

    /// <summary>The header showed a format with other decoders: stop, the result of this pass is ignored.</summary>
    public bool MustRetry => _wrongFormat != null;

    /// <summary>The caller cancelled the load.</summary>
    public bool IsCancelled => ct.IsCancellationRequested;

    /// <summary>The size is known, and the image needs tiles.</summary>
    public bool IsKnownOversized =>
        CanTile && Probe.Size is { IsValid: true } size && size.IsOversized(ctrl.Device.MaximumBitmapSizeInPixels);

    /// <summary>The format has decoders for tiles.</summary>
    public bool CanTile => Plan.Tiled.Length > 0;

    /// <summary>The second pass, over the format the header showed.</summary>
    public DecodeAttempt RetryAsDetectedFormat()
    {
        file.ResetCachedDecoders();
        return new DecodeAttempt(ctrl, file, _wrongFormat!.Value, headerChecked: true, onStep: onStep, ct: ct) { IsRetry = true };
    }

    // --- Is the file what its name says? ---

    /// <summary>
    /// Checks the header before a decoder that accepts any format, as it would hide a wrong extension.
    /// True when the pass must stop (<see cref="MustRetry"/>).
    /// </summary>
    public async Task<bool> MustRetryBeforeAsync(bool acceptsAnyFormat, Func<FormatPlan, FormatPlan, bool> sameSteps)
    {
        // Camera RAW is trusted until one of its own decoders has failed.
        if (acceptsAnyFormat && (Identity.Format != ImageFormat.Raw || _strictDecoderFailed))
            await DetectOtherFormatAsync(sameSteps);
        return MustRetry;
    }

    /// <summary>
    /// Checks the header after a failed step, unless the size is known: then the file was readable.
    /// True when the pass must stop (<see cref="MustRetry"/>).
    /// </summary>
    public async Task<bool> MustRetryAfterFailureAsync(Func<FormatPlan, FormatPlan, bool> sameSteps)
    {
        if (!Probe.HasValidSize) await DetectOtherFormatAsync(sameSteps);
        return MustRetry;
    }

    /// <summary>
    /// Reads the header, once. True when it shows another format than the name: the pass goes on as that format
    /// when <paramref name="sameSteps"/> says it has the same decoders, else <see cref="MustRetry"/> is set.
    /// </summary>
    public async Task<bool> DetectOtherFormatAsync(Func<FormatPlan, FormatPlan, bool> sameSteps)
    {
        if (HeaderChecked) return false;
        HeaderChecked = true;

        if (await ReadFormatFromHeaderAsync() is not { } actual || actual == Identity.Format) return false;
        Logger.Info("{0} holds {1} data; decoding it as {1}", file.Path, actual);

        var detected = Identity.WithDetectedFormat(actual);
        var detectedPlan = PlanFor(detected);
        if (sameSteps(Plan, detectedPlan))
            (Identity, Plan) = (detected, detectedPlan);
        else
            _wrongFormat = detected;
        return true;
    }

    /// <summary>The format the header shows; null when it is not recognised or not readable.</summary>
    private async Task<ImageFormat?> ReadFormatFromHeaderAsync()
    {
        try
        {
            return ImageFormats.Detect(await file.ReadHeaderBytesAsync(HeaderSniffSize));
        }
        catch (Exception ex)
        {
            Logger.Warn(ex, "Could not read the header of {0}", file.Path);
            return null;
        }
    }

    // --- Size probes ---

    /// <summary>Learns the size (and header data) that decides the cost of <paramref name="step"/>; false when it can't.</summary>
    public async Task<bool> ProbeHeaderForAsync(PreviewDecoder step)
    {
        (bool ok, Probe) = await ImageHeaderProbe.EnsureForStepAsync(step.HeaderProbe, file, Probe);
        if (!ok) NoteFailure(step.AcceptsAnyFormat);
        return ok;
    }

    /// <summary>Whether the image needs tiles; reads the size when it isn't known yet.</summary>
    public async Task<bool> IsOversizedAsync()
    {
        if (!CanTile) return false;
        (bool oversized, Probe) = await ImageHeaderProbe.IsOversizedAsync(
            file, Identity.Format, Probe, ctrl.Device.MaximumBitmapSizeInPixels);
        return oversized;
    }

    // --- Running one step ---

    /// <summary>Runs one preview decoder. No item means there is no thumbnail, or that the decoder threw.</summary>
    public async Task<(PreviewDisplayItem? Item, bool Threw)> RunPreviewAsync(PreviewDecoder step)
    {
        onStep?.Invoke(step.Name);
        try
        {
            var result = await step.Execute(ctrl, file, ct);
            Probe = Probe.WithSize(result.DiscoveredSize);
            return (result.Item, false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Logger.Error(ex, "{0} failed for {1}", step.Name, file.Path);
            NoteFailure(step.AcceptsAnyFormat);
            return (null, true);
        }
    }

    /// <summary>Runs one full-image decoder; one that throws counts as not having handled the file.</summary>
    public async Task<HqStepResult> RunHqAsync(HqDecoder step)
    {
        onStep?.Invoke(step.Name);
        try
        {
            var result = await step.Execute(ctrl, file, ct);
            Probe = Probe.WithSize(result.OversizedSize);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Logger.Error(ex, "{0} failed for {1}", step.Name, file.Path);
            NoteFailure(step.AcceptsAnyFormat);
            return HqStepResult.NotHandled();
        }
    }

    /// <summary>Remembers that a decoder failed, unless it accepts any format.</summary>
    private void NoteFailure(bool acceptsAnyFormat) => _strictDecoderFailed |= !acceptsAnyFormat;

    /// <summary>The decoders for <paramref name="identity"/> under the current settings and installed codecs.</summary>
    private static FormatPlan PlanFor(ImageIdentity identity) =>
        FormatRegistry.For(identity,
            new ReadOptions(AppConfig.Settings.OpenExitZoom, AppConfig.Settings.RawDecoderOrder),
            CodecDiscovery.Support);
}
