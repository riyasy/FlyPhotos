using System;
using System.Collections.Generic;
using Windows.Foundation;
using FlyPhotos.Infra.Configuration;
using FlyPhotos.Infra.Interop;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;

namespace FlyPhotos.UI.Behaviors;

/// <summary>
/// Manages the opacity of a collection of UI elements, fading them in or out
/// based on the pointer's position relative to a designated tracking element.
/// It features a delayed initial fade-out at startup and responds dynamically
/// to pointer movements and application settings.
/// </summary>
public partial class OpacityFader : IDisposable
{
    /// <summary>
    /// Extra height (in DIPs) added above the hot zone element, so the controls fade in
    /// slightly before the pointer reaches them.
    /// </summary>
    private const double HotZoneBuffer = 20;

    /// <summary>
    /// A list of Composition Visuals corresponding to the UI elements whose opacity will be animated.
    /// </summary>
    private readonly List<Visual> _visuals;

    /// <summary>
    /// The Compositor instance used for creating and managing animations.
    /// </summary>
    private readonly Compositor _compositor;

    /// <summary>
    /// The default duration for opacity fade animations.
    /// </summary>
    private readonly TimeSpan _defaultDuration;

    /// <summary>
    /// The FrameworkElement that the OpacityFader monitors for pointer events
    /// to determine whether to fade elements.
    /// </summary>
    private readonly FrameworkElement _trackingElement;

    /// <summary>
    /// The element whose height defines the "hot zone" at the bottom of the tracking element.
    /// </summary>
    private readonly FrameworkElement _hotZoneElement;

    /// <summary>
    /// A flag indicating whether the managed UI elements are currently in a faded (lower opacity) state.
    /// </summary>
    private bool _isFaded;

    private bool _disposed;

    /// <summary>
    /// A DispatcherTimer used to introduce a delay before applying the initial fade state
    /// after the application starts or the tracking element loads.
    /// </summary>
    private readonly DispatcherTimer _initialFadeTimer;


    /// <summary>
    /// Initializes a new instance of the <see cref="OpacityFader"/> class.
    /// </summary>
    /// <param name="elementsToFade">
    /// An enumerable collection of <see cref="FrameworkElement"/> objects whose opacity will be animated.
    /// These elements are converted to Composition Visuals for animation.
    /// </param>
    /// <param name="trackingElement">
    /// The <see cref="FrameworkElement"/> to monitor for pointer movements. This element defines
    /// the coordinate space and boundaries for the "hot zone" that triggers fading.
    /// </param>
    /// <param name="hotZoneElement">
    /// The bottom-aligned <see cref="FrameworkElement"/> whose height defines how tall the hot zone is.
    /// </param>
    /// <param name="enabled">Whether pointer tracking and fading are active immediately on construction.</param>
    /// <param name="fadeDuration">
    /// An optional <see cref="TimeSpan"/> specifying the duration of the opacity fade animation.
    /// If null, a default duration of 500 milliseconds is used.
    /// </param>
    public OpacityFader(IEnumerable<FrameworkElement> elementsToFade, FrameworkElement trackingElement, FrameworkElement hotZoneElement, bool enabled, TimeSpan? fadeDuration = null)
    {
        ArgumentNullException.ThrowIfNull(elementsToFade);
        ArgumentNullException.ThrowIfNull(trackingElement);
        ArgumentNullException.ThrowIfNull(hotZoneElement);

        _visuals = [];
        foreach (var element in elementsToFade)
        {
            if (element != null)
                _visuals.Add(ElementCompositionPreview.GetElementVisual(element));
        }

        if (_visuals.Count == 0)
            throw new ArgumentException("No valid FrameworkElements provided to fade.");

        _compositor = _visuals[0].Compositor;
        _trackingElement = trackingElement;
        _hotZoneElement = hotZoneElement;
        _defaultDuration = fadeDuration ?? TimeSpan.FromMilliseconds(500);
        _isFaded = false;

        _initialFadeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
        _initialFadeTimer.Tick += InitialFadeTimer_Tick;

        Enabled = enabled;
    }

    /// <summary>
    ///     When <see langword="false"/>, the tracking element's <c>PointerMoved</c> is unsubscribed and the elements
    ///     are restored to full opacity. When toggled back to <see langword="true"/>, pointer tracking
    ///     and the initial-fade timer restart.
    /// </summary>
    internal bool Enabled
    {
        get;
        set
        {
            if (_disposed) return;
            if (field == value) return;
            field = value;
            if (value)
            {
                _trackingElement.PointerMoved += TrackingElement_PointerMoved;
                InitializeFadeState();
            }
            else
            {
                _trackingElement.PointerMoved -= TrackingElement_PointerMoved;
                _trackingElement.Loaded -= TrackingElement_Loaded;
                _initialFadeTimer.Stop();
                if (_isFaded)
                {
                    FadeTo(1.0f);
                    _isFaded = false;
                }
            }
        }
    }

    /// <summary>
    ///     While <see langword="true"/> (a slideshow), an enabled fader hides the elements completely instead of
    ///     dimming them; the change shows at once.
    /// </summary>
    internal bool HideFully
    {
        get;
        set
        {
            if (_disposed || field == value) return;
            field = value;
            if (!Enabled) return;
            _initialFadeTimer.Stop();
            _isFaded = false; // so the fade below runs to the new target
            ApplyFadeLogic(PointerPosition());
        }
    }

    /// <summary>
    /// Detaches event handlers and stops the initial fade timer to clean up resources.
    /// This method is called during disposal.
    /// </summary>
    private void Detach()
    {
        _trackingElement.PointerMoved -= TrackingElement_PointerMoved;
        _trackingElement.Loaded -= TrackingElement_Loaded;
        _initialFadeTimer.Stop();
        _initialFadeTimer.Tick -= InitialFadeTimer_Tick;
    }

    /// <summary>
    /// Initiates the process for determining and applying the initial fade state.
    /// This process is delayed if the tracking element is not yet loaded, or by a fixed
    /// duration if the element is already loaded. The fade only applies if auto-fade is enabled.
    /// </summary>
    private void InitializeFadeState()
    {
        if (!Enabled)
            return; // If auto-fade is disabled, no initial fading is needed.

        if (!_trackingElement.IsLoaded)
            _trackingElement.Loaded += TrackingElement_Loaded;
        else
            _initialFadeTimer.Start();
    }

    /// <summary>
    /// Event handler for the <see cref="FrameworkElement.Loaded"/> event of the tracking element.
    /// Once the element is loaded, it unsubscribes itself and starts the initial fade timer.
    /// </summary>
    /// <param name="sender">The source of the event (the tracking element).</param>
    /// <param name="e">Event data.</param>
    private void TrackingElement_Loaded(object sender, RoutedEventArgs e)
    {
        _trackingElement.Loaded -= TrackingElement_Loaded;
        _initialFadeTimer.Start();
    }

    /// <summary>
    /// Event handler for the <see cref="DispatcherTimer.Tick"/> event of the initial fade timer.
    /// This method is invoked after the specified delay (2 seconds) and applies the initial fade logic.
    /// It also stops the timer as it's a one-shot operation.
    /// </summary>
    /// <param name="sender">The source of the event (the DispatcherTimer).</param>
    /// <param name="e">Event data.</param>
    private void InitialFadeTimer_Tick(object sender, object e)
    {
        _initialFadeTimer.Stop(); // Stop the timer after it ticks once
        ApplyFadeLogic(PointerPosition());
    }

    /// <summary>The cursor relative to the tracking element; outside the hot zone when it can't be read.</summary>
    private Point PointerPosition()
    {
        var outside = new Point(0, -1);
        if (_trackingElement.ActualWidth <= 0 || _trackingElement.ActualHeight <= 0) return outside;
        if (_trackingElement.XamlRoot is not { } root || !Win32Methods.GetCursorPos(out var cursor)) return outside;

        // Physical screen pixels -> window DIPs -> the element.
        var hwnd = Win32Interop.GetWindowFromWindowId(root.ContentIslandEnvironment.AppWindowId);
        if (!Win32Methods.ScreenToClient(hwnd, ref cursor)) return outside;
        var inWindow = new Point(cursor.X / root.RasterizationScale, cursor.Y / root.RasterizationScale);
        try
        {
            var pos = _trackingElement.TransformToVisual(null).Inverse.TransformPoint(inWindow); // null: the window
            // The cursor can be below or beside the window, which the hot zone's height check alone would accept.
            var isInside = pos.X >= 0 && pos.X <= _trackingElement.ActualWidth
                        && pos.Y >= 0 && pos.Y <= _trackingElement.ActualHeight;
            return isInside ? pos : outside;
        }
        catch (ArgumentException)
        {
            return outside; // the element's transform isn't ready
        }
    }

    /// <summary>
    /// Event handler for the <see cref="UIElement.PointerMoved"/> event of the tracking element.
    /// This continuously updates the fade state based on the current pointer position.
    /// If the initial fade timer is still active, it is stopped immediately.
    /// </summary>
    /// <param name="sender">The source of the event (the tracking element).</param>
    /// <param name="e">Event data containing pointer information.</param>
    private void TrackingElement_PointerMoved(object sender, PointerRoutedEventArgs e)
    {
        // If the initial fade timer is still running, stop it now that the user has interacted.
        if (_initialFadeTimer.IsEnabled)
            _initialFadeTimer.Stop();

        var pos = e.GetCurrentPoint(_trackingElement).Position;
        ApplyFadeLogic(pos);
    }

    /// <summary>
    /// Encapsulates the core logic for determining whether to fade elements in or out
    /// based on the pointer's position relative to the tracking element's "hot zone."
    /// </summary>
    /// <param name="pos">The current <see cref="Point"/> representing the pointer's
    /// position relative to the <see cref="_trackingElement"/>.</param>
    private void ApplyFadeLogic(Point pos)
    {
        // If auto-fade is disabled, ensure controls are fully visible and exit.
        if (!Enabled)
        {
            if (_isFaded)
            {
                FadeTo(1.0f);
                _isFaded = false;
            }
            return;
        }

        var windowHeight = _trackingElement.ActualHeight;

        // The hot zone is the strip occupied by the bottom panel plus a small approach buffer,
        // so the controls light up just before the pointer reaches them (Ref #216).
        var bottomThreshold = _hotZoneElement.ActualHeight + HotZoneBuffer;

        // Before the first layout pass either height can be 0 — leave the current state alone.
        if (windowHeight <= 0 || bottomThreshold <= 0) return;

        var isPointerInHotZone = pos.Y >= windowHeight - bottomThreshold;


        if (_isFaded && isPointerInHotZone)
        {
            // If currently faded and pointer entered the hot zone, fade controls in.
            FadeTo(1.0f);
            _isFaded = false;
        }
        else if (!_isFaded && !isPointerInHotZone)
        {
            // If not faded and pointer left the hot zone, fade controls out.
            var targetOpacity = HideFully ? 0f : (100 - AppConfig.Settings.FadeIntensity) / 100f;
            FadeTo(targetOpacity);
            _isFaded = true;
        }
    }


    /// <summary>
    /// Initiates a Composition animation to change the opacity of all managed UI elements
    /// to a specified target opacity.
    /// </summary>
    /// <param name="targetOpacity">The target opacity value (0.0 to 1.0) for the animation.</param>
    /// <param name="duration">
    /// An optional <see cref="TimeSpan"/> specifying the duration of the animation.
    /// If null, the <see cref="_defaultDuration"/> is used.
    /// </param>
    private void FadeTo(float targetOpacity, TimeSpan? duration = null)
    {
        var animation = _compositor.CreateScalarKeyFrameAnimation();
        animation.InsertKeyFrame(1.0f, targetOpacity); // 1.0f indicates the end of the animation
        animation.Duration = duration ?? _defaultDuration;

        foreach (var visual in _visuals)
        {
            visual.StartAnimation("Opacity", animation);
        }
    }

    /// <summary>
    /// Performs application-defined tasks associated with freeing, releasing, or
    /// resetting unmanaged resources. This implementation calls <see cref="Detach"/>
    /// to unhook event handlers and suppresses finalization.
    /// </summary>
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Detach();
        GC.SuppressFinalize(this);
    }
}