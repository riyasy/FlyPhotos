#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Threading;
using FlyPhotos.Core;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.Canvas;
using FlyPhotos.Display.ImageRendering;
using FlyPhotos.Display.State;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.UI.Views;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace FlyPhotos.Display.Controllers;

/// <summary>
/// The thumbnail strip on the UI thread: decides what the row shows and where it slides; <see cref="ThumbnailTiles"/>
/// draws the tiles and Composition moves the row.
/// </summary>
internal sealed class ThumbNailController : IThumbnailController
{
    private const string RowOffset = "Offset.X";
    private const string DestinationValue = "Destination";
    private const string BounceValue = "Bounce";
    private const string BounceScale = "BounceScale";
    private const int SlideSamples = 24;
    // A step's lifetime: its ring slot is free to reuse after this.
    private static readonly TimeSpan SlideDuration = TimeSpan.FromMilliseconds(600);
    private const int ArrivalBatchMs = 150;
    private static readonly string[] StepValues = Enumerable.Range(0, SlideSamples).Select(i => $"Step{i}").ToArray();
    private static readonly string[] StepScales = StepValues.Select(value => value + "Scale").ToArray();
    // Each step contributes its own decay so a repeat can retarget without restarting the row's motion.
    private static readonly string RowOffsetExpression =
        $"motion.{DestinationValue} + motion.{BounceValue} * motion.{BounceScale} + " +
        string.Join(" + ", StepValues.Select((value, i) => $"motion.{value} * motion.{StepScales[i]}"));

    private const float EdgeBounceBoxesPerSecond = 15f;

    public event Action<int>? ThumbnailClicked;

    private readonly FrameworkElement _host;
    private readonly FrameworkElement _visualHost;
    // A sibling of the moving visual host so the selection stays fixed while the tiles slide.
    private readonly Border _selection;
    private readonly Func<CanvasDevice?> _getDevice;
    private readonly Compositor _compositor;
    private readonly ContainerVisual _viewport;
    private readonly ThumbnailTiles _tiles;
    // The compositor's offset can't be read back, so this CPU copy serves hit-testing and tile reach.
    private readonly SpringAxis _spring = new();
    private readonly CompositionPropertySet _motion;
    private readonly ScalarKeyFrameAnimation _stepAnimation;
    private readonly ScalarKeyFrameAnimation _bounceAnimation;
    private readonly DispatcherTimer _settleTimer = new() { Interval = SlideDuration };
    private readonly DelayedWake _arrival;

    private Func<int, Photo?>? _getPhoto;
    private Func<NavState>? _getNav;
    // The selection follows the photo on screen, which trails navigation while a key is held.
    private Photo? _displayedPhoto;
    private XamlRoot? _xamlRoot;
    private int _refreshQueued;
    private bool _disposed;

    // Positions are valid for this key snapshot. Tiles are laid out from the origin and slide toward the destination.
    private IReadOnlyList<int>? _keys;
    private int _origin = -1;
    private int _destination = -1;
    private int _boxSize;
    // Physical pixels per DIP when the row was laid out; tile and resting offsets are rounded to its pixels.
    private float _pixelScale = 1;
    // The UI thread sets the visible reach; preview-arrival callbacks also read it.
    private int _visibleRadius;
    private long _motionSample;
    // Stopwatch ticks by ring slot, so retargeting can detect whether the next slot is still animating.
    private readonly long[] _stepStarted = new long[SlideSamples];
    private int _nextStep;
    private int TileSize => _boxSize - 2 * Constants.ThumbnailPadding;
    private float DestinationOffset => StripLayout.SnapToPixels((_origin - _destination) * (float)_boxSize, _pixelScale);

    /// <param name="getDevice">The photo canvas's device, which the previews were decoded on.</param>
    public ThumbNailController(FrameworkElement host, FrameworkElement visualHost, Border selection,
        Func<CanvasDevice?> getDevice)
    {
        _host = host;
        _visualHost = visualHost;
        _selection = selection;
        _getDevice = getDevice;
        _compositor = ElementCompositionPreview.GetElementVisual(host).Compositor;
        _viewport = _compositor.CreateContainerVisual();
        _viewport.Clip = _compositor.CreateInsetClip();
        _motion = _compositor.CreatePropertySet();
        _motion.InsertScalar(DestinationValue, 0);
        _motion.InsertScalar(BounceValue, 0);
        _motion.InsertScalar(BounceScale, 0);
        for (int i = 0; i < StepValues.Length; i++)
        {
            _motion.InsertScalar(StepValues[i], 0);
            _motion.InsertScalar(StepScales[i], 0);
        }

        _stepAnimation = CreateMotionAnimation(position: 1, velocity: 0);
        _bounceAnimation = CreateMotionAnimation(position: 0, velocity: EdgeBounceBoxesPerSecond);

        _tiles = new ThumbnailTiles(_compositor, host.DispatcherQueue);
        _tiles.DeviceLost += TilesDeviceLost;
        using var rowOffset = _compositor.CreateExpressionAnimation(RowOffsetExpression);
        rowOffset.SetReferenceParameter("motion", _motion);
        _tiles.Visual.StartAnimation(RowOffset, rowOffset);
        _viewport.Children.InsertAtTop(_tiles.Visual);
        ElementCompositionPreview.SetElementChildVisual(_visualHost, _viewport);

        _arrival = new DelayedWake(() => _host.DispatcherQueue.TryEnqueue(Refresh));
        _host.Loaded += HostLoaded;
        _host.SizeChanged += HostSizeChanged;
        _host.PointerPressed += HostPointerPressed;
        _settleTimer.Tick += SettleTimerTick;
        _host.Visibility = AppConfig.Settings.ShowThumbnails ? Visibility.Visible : Visibility.Collapsed;
        RefreshThumbnail();
    }

    public void SetPhotoSource(Func<int, Photo?> getPhoto, Func<NavState> getNav) =>
        (_getPhoto, _getNav) = (getPhoto, getNav);

    public void OnPhotoInstalled(Photo photo)
    {
        _displayedPhoto = photo;
        RequestThumbnailRedraw();
    }

    public void ShowHideThumbnailBasedOnSettings()
    {
        if (AppConfig.Settings.ShowThumbnails)
        {
            _host.Visibility = Visibility.Visible;
            RequestThumbnailRedraw();
            return;
        }

        _host.Visibility = Visibility.Collapsed;
        ResetPosition();
        _tiles.Release();
        _selection.Visibility = Visibility.Collapsed;
    }

    public void RefreshThumbnail()
    {
        int size = AppConfig.Settings.ThumbnailSize;
        if (_boxSize != size)
        {
            ResetPosition();
            _boxSize = size;
            _host.Height = size;
        }

        // The stroke is centred on the tile's edge, as the tile's own rounded corners are.
        float stroke = Constants.ThumbnailSelectionBorderThickness;
        _selection.Width = _selection.Height = TileSize + stroke;
        _selection.Margin = new Thickness(0, Constants.ThumbnailPadding - stroke / 2, 0, 0);
        _selection.BorderThickness = new Thickness(stroke);
        _selection.CornerRadius = new CornerRadius(Constants.ThumbnailCornerRadius + stroke / 2);
        _selection.BorderBrush = new SolidColorBrush(ColorConverter.FromHex(AppConfig.Settings.ThumbnailSelectionColor));
        RequestThumbnailRedraw();
    }

    private void HostLoaded(object sender, RoutedEventArgs e)
    {
        if (_xamlRoot != null) _xamlRoot.Changed -= XamlRootChanged;
        _xamlRoot = _host.XamlRoot;
        if (_xamlRoot != null) _xamlRoot.Changed += XamlRootChanged;
        RequestThumbnailRedraw();
    }

    // Also raised for a monitor scale change, which lays the row out again; an idle refresh is cheap.
    private void XamlRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => RequestThumbnailRedraw();

    private void HostSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ResetPosition();
        _viewport.Size = new Vector2((float)e.NewSize.Width, (float)e.NewSize.Height);
        RequestThumbnailRedraw();
    }

    public void RequestThumbnailRedraw()
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) != 0) return;
        _host.DispatcherQueue.TryEnqueue(() =>
        {
            Interlocked.Exchange(ref _refreshQueued, 0);
            Refresh();
        });
    }

    public void RedrawThumbNailsIfNeeded(int key)
    {
        if (!AppConfig.Settings.ShowThumbnails) return;
        // Against the range last drawn, which follows the installed photo, not the requested one.
        var keys = Volatile.Read(ref _keys);
        int centre = Volatile.Read(ref _destination);
        int reach = StripLayout.Reach(Volatile.Read(ref _visibleRadius), animate: true);
        if (keys == null || centre < 0 || centre >= keys.Count || KeyWindow.IndexOf(keys, key, centre, reach) < 0) return;
        _arrival.After(ArrivalBatchMs);
    }

    private void Refresh()
    {
        if (_disposed || !AppConfig.Settings.ShowThumbnails || _host.ActualWidth <= 0 || _getPhoto == null) return;
        var nav = _getNav?.Invoke();
        int currentPosition = nav?.FindPhotoPosition(_displayedPhoto, _getPhoto) ?? -1;
        // Only once a photo is up: the canvas has no device before that.
        var device = currentPosition < 0 ? null : _getDevice();
        if (nav == null || device == null)
        {
            _selection.Visibility = Visibility.Collapsed;
            _tiles.Visual.IsVisible = false;
            ResetPosition();
            return;
        }

        if (nav.Position != currentPosition)
            nav = nav with { Position = currentPosition };
        _visibleRadius = StripLayout.VisibleRadius(_host.ActualWidth, _boxSize);
        SampleMotion();
        bool animate = AppConfig.Settings.EnableThumbnailAnimation;
        float pixelScale = (float)(_host.XamlRoot?.RasterizationScale ?? 1);
        bool resetLayout = pixelScale != _pixelScale ||
                           StripLayout.NeedsReset(ReferenceEquals(_keys, nav.Keys), nav.Position, _origin, _destination,
                               _spring.Position, _boxSize, _visibleRadius);
        _pixelScale = pixelScale;
        if (resetLayout)
        {
            ResetPosition();
            _origin = _destination = nav.Position;
            Volatile.Write(ref _keys, nav.Keys);
        }

        float centreLeft = ((float)_host.ActualWidth - TileSize) / 2;
        _tiles.Update(device, nav, _getPhoto, _origin, _boxSize, centreLeft,
            StripLayout.Reach(_visibleRadius, animate), resetLayout, _pixelScale);
        // An opened photo often arrives as HQ only; a row of loading tiles until its preview loads is just noise.
        bool show = _tiles.HasDrawn;
        _selection.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        _tiles.Visual.IsVisible = show;

        if (!animate)
        {
            _destination = nav.Position;
            SettleMotion();
        }
        else if (_destination != nav.Position)
        {
            RetargetMotion(nav.Position);
        }
    }

    public void BounceAtEdge(NavDirection direction)
    {
        _host.DispatcherQueue.TryEnqueue(() =>
        {
            if (_disposed || !AppConfig.Settings.ShowThumbnails || !AppConfig.Settings.EnableThumbnailAnimation ||
                _origin < 0 || _getNav?.Invoke().Position != _destination) return;

            SampleMotion();
            if (!_spring.IsSettled(DestinationOffset, Constants.SpringPanSettleEpsilon, Constants.SpringPanVelocitySettle))
                return;

            float scale = direction == NavDirection.Next ? -_boxSize : _boxSize;
            _spring.Velocity = scale * EdgeBounceBoxesPerSecond;
            _motion.InsertScalar(BounceScale, scale);
            _motion.StartAnimation(BounceValue, _bounceAnimation);
            TrackMotion();
        });
    }

    private ScalarKeyFrameAnimation CreateMotionAnimation(float position, float velocity)
    {
        var animation = _compositor.CreateScalarKeyFrameAnimation();
        using var linear = _compositor.CreateLinearEasingFunction();
        animation.Duration = SlideDuration;
        var path = StripLayout.SpringPath(position, velocity, SlideDuration, SlideSamples);
        for (int i = 0; i < path.Length; i++)
            animation.InsertKeyFrame((float)i / SlideSamples, path[i], linear);
        return animation;
    }

    private void RetargetMotion(int position)
    {
        float previousOffset = DestinationOffset;
        _destination = position;
        float offset = DestinationOffset;
        long now = Stopwatch.GetTimestamp();

        if (_stepStarted[_nextStep] != 0 && Stopwatch.GetElapsedTime(_stepStarted[_nextStep], now) < SlideDuration)
        {
            // Preserve the sampled position and velocity when a live step needs to be recycled.
            StopMotionAnimations();
            previousOffset = _spring.Position;
            _motion.InsertScalar(BounceScale, _spring.Velocity / EdgeBounceBoxesPerSecond);
            _motion.StartAnimation(BounceValue, _bounceAnimation);
        }

        // Cancel the destination jump with a spring that decays to zero.
        _motion.InsertScalar(DestinationValue, offset);
        _motion.InsertScalar(StepScales[_nextStep], previousOffset - offset);
        _motion.StartAnimation(StepValues[_nextStep], _stepAnimation);
        _stepStarted[_nextStep] = now;
        _nextStep = (_nextStep + 1) % StepValues.Length;
        TrackMotion();
    }

    private void TrackMotion()
    {
        _motionSample = Stopwatch.GetTimestamp();
        _settleTimer.Stop();
        _settleTimer.Start();
    }

    // The UI thread approximates the compositor offset for tile coverage and hit-testing.
    private void SampleMotion()
    {
        if (!_settleTimer.IsEnabled) return;
        long now = Stopwatch.GetTimestamp();
        float elapsed = (float)Stopwatch.GetElapsedTime(_motionSample, now).TotalSeconds;
        _motionSample = now;
        if (elapsed >= 1f) _spring.Reset(DestinationOffset);
        else if (elapsed > 0f) _spring.Step(DestinationOffset, elapsed);
    }

    private void SettleTimerTick(object? sender, object e) => SettleMotion();

    private void SettleMotion()
    {
        if (_settleTimer.IsEnabled)
        {
            _settleTimer.Stop();
            StopMotionAnimations();
        }
        _spring.Reset(DestinationOffset);
        _motion.InsertScalar(DestinationValue, DestinationOffset);
    }

    private void StopMotionAnimations()
    {
        foreach (string value in StepValues)
        {
            _motion.StopAnimation(value);
            _motion.InsertScalar(value, 0);
        }
        _motion.StopAnimation(BounceValue);
        _motion.InsertScalar(BounceValue, 0);
        Array.Clear(_stepStarted);
        _nextStep = 0;
    }

    private void ResetPosition()
    {
        _keys = null;
        _origin = _destination = -1;
        SettleMotion();
    }

    private void HostPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pointer = e.GetCurrentPoint(_host);
        if (pointer.Properties.PointerUpdateKind is not Microsoft.UI.Input.PointerUpdateKind.LeftButtonPressed) return;
        var nav = _getNav?.Invoke();
        if (nav == null || nav.Position < 0 || _origin < 0 || !_tiles.HasDrawn || !ReferenceEquals(_keys, nav.Keys)) return;

        SampleMotion();
        int position = StripLayout.HitPosition(pointer.Position.X, _host.ActualWidth, _spring.Position, _boxSize, _origin);
        if (position >= 0 && position < nav.Keys.Count && position != nav.Position)
            ThumbnailClicked?.Invoke(position - nav.Position);
    }

    private void TilesDeviceLost()
    {
        if (_disposed) return;
        ResetPosition();
        _selection.Visibility = Visibility.Collapsed;
        RequestThumbnailRedraw();
    }

    public void Dispose()
    {
        _disposed = true;
        _arrival.Cancel();
        _settleTimer.Tick -= SettleTimerTick;
        _host.Loaded -= HostLoaded;
        if (_xamlRoot != null) _xamlRoot.Changed -= XamlRootChanged;
        _host.SizeChanged -= HostSizeChanged;
        _host.PointerPressed -= HostPointerPressed;
        _tiles.DeviceLost -= TilesDeviceLost;
        ResetPosition();
        _selection.Visibility = Visibility.Collapsed;
        ElementCompositionPreview.SetElementChildVisual(_visualHost, null);
        _tiles.Dispose();
        _stepAnimation.Dispose();
        _bounceAnimation.Dispose();
        _motion.Dispose();
        _viewport.Dispose();
        ThumbnailClicked = null;
    }
}
