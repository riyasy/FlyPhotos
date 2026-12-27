#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using FlyPhotos.Core;
using FlyPhotos.Core.Model;
using FlyPhotos.Display.ImageReading;
using FlyPhotos.Display.State;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Brushes;
using Microsoft.Graphics.Canvas.UI.Composition;
using Microsoft.Graphics.DirectX;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Dispatching;
using Windows.Graphics;
using Rect = Windows.Foundation.Rect;

namespace FlyPhotos.Display.Controllers;

/// <summary>
/// The strip's tiles: one pooled composition surface per photo in reach, drawn from its preview on the photo
/// canvas's device. UI thread only.
/// </summary>
internal sealed class ThumbnailTiles : IDisposable
{
    /// <summary>The device the tiles were drawn on was lost; everything is released. Raised on the UI thread.</summary>
    public event Action? DeviceLost;

    /// <summary>The tiles, laid out relative to the origin photo; the caller moves this visual.</summary>
    public ContainerVisual Visual { get; }

    /// <summary>A tile has drawn a preview, or its error indicator, since the last <see cref="Release"/>.</summary>
    public bool HasDrawn { get; private set; }

    // Lets the photo show through the strip.
    private const float RowOpacity = 0.8f;
    // The loading graphic's corner radius, as a fraction of the tile's side.
    private const float PlaceholderCornerFraction = 10f / 128;

    private readonly Compositor _compositor;
    private readonly DispatcherQueue _dispatcher;
    // Keyed by row position so existing visuals can stay in place as the visible range moves.
    private readonly Dictionary<int, Tile> _tiles = new();
    private readonly Stack<Tile> _spare = new();
    private readonly List<int> _outOfReach = new();
    private CanvasDevice? _device;
    private CompositionGraphicsDevice? _graphics;
    private CompositionDrawingSurface? _placeholder;
    private CompositionDrawingSurface? _deferred;
    private CanvasImageBrush? _brush;
    // Side of every surface: the tile's size on screen, so the compositor shows them 1:1.
    private int _pixels;

    public ThumbnailTiles(Compositor compositor, DispatcherQueue dispatcher)
    {
        _compositor = compositor;
        _dispatcher = dispatcher;
        Visual = compositor.CreateContainerVisual();
        Visual.Opacity = RowOpacity;
    }

    /// <summary>
    /// Populates the range around <paramref name="nav"/>, placing <paramref name="origin"/> at <paramref name="centreLeft"/>.
    /// Existing tile offsets stay fixed unless <paramref name="relayout"/> is set, so the caller can slide the row as one.
    /// </summary>
    /// <param name="pixelScale">Physical pixels per DIP on the strip's monitor. Changing it needs <paramref name="relayout"/>.</param>
    public void Update(CanvasDevice device, NavState nav, Func<int, Photo?> getPhoto, int origin, int boxSize,
        float centreLeft, int reach, bool relayout, float pixelScale)
    {
        try { UpdateTiles(device, nav, getPhoto, origin, boxSize, centreLeft, reach, relayout, pixelScale); }
        catch (Exception ex) when (device.IsDeviceLost(ex.HResult)) { device.RaiseDeviceLost(); }
    }

    private void UpdateTiles(CanvasDevice device, NavState nav, Func<int, Photo?> getPhoto, int origin, int boxSize,
        float centreLeft, int reach, bool relayout, float pixelScale)
    {
        float tileSize = boxSize - 2 * Constants.ThumbnailPadding;
        EnsureGraphics(device, StripLayout.SurfacePixels(tileSize, pixelScale));
        var (first, last) = KeyWindow.Range(nav.Keys.Count, nav.Position, reach);

        foreach (int position in _tiles.Keys)
            if (position < first || position > last)
                _outOfReach.Add(position);
        foreach (int position in _outOfReach)
        {
            var tile = _tiles[position];
            _tiles.Remove(position);
            tile.Visual.IsVisible = false;
            tile.Preview = null;
            tile.Deferred = false;
            _spare.Push(tile);
        }
        _outOfReach.Clear();

        for (int position = first; position <= last; position++)
        {
            bool isNew = !_tiles.TryGetValue(position, out var tile);
            if (isNew)
            {
                if (!_spare.TryPop(out tile))
                {
                    tile = new Tile(_compositor, CreateSurface());
                    Visual.Children.InsertAtTop(tile.Visual);
                }
                _tiles.Add(position, tile);
            }

            if (isNew || relayout)
            {
                tile!.Visual.Size = new Vector2(_pixels / pixelScale);
                tile.Visual.Offset = new Vector3(
                    StripLayout.SnapToPixels(centreLeft + (position - origin) * boxSize, pixelScale),
                    StripLayout.SnapToPixels(Constants.ThumbnailPadding, pixelScale), 0);
            }

            var photo = getPhoto(nav.Keys[position]);
            var candidate = photo?.Slots.Preview;
            bool deferred = candidate == null && photo?.Slots.PreviewDeferred == true;
            if (!isNew && ReferenceEquals(tile!.Preview, candidate) && tile.Deferred == deferred) continue;

            var preview = photo?.Slots.AcquireThumbnailPreview();
            try
            {
                bool canDraw = preview != null && ReferenceEquals(preview.Bitmap.Device, _device);
                if (canDraw) Draw(tile!.Surface, preview!, tileSize);
                HasDrawn |= canDraw;
                tile!.Brush.Surface = canDraw ? tile.Surface : deferred ? _deferred : _placeholder;
                tile.Preview = preview ?? candidate;
                tile.Deferred = deferred;
            }
            finally { preview?.Release(); }
            if (isNew) tile.Visual.IsVisible = true;
        }

        int capacity = 2 * reach + 1;
        while (_tiles.Count + _spare.Count > capacity)
        {
            var tile = _spare.Pop();
            Visual.Children.Remove(tile.Visual);
            tile.Dispose();
        }
    }

    // Shows loading tiles until each is redrawn.
    private void Invalidate()
    {
        foreach (var tile in _tiles.Values)
        {
            tile.Preview = null;
            tile.Deferred = false;
            tile.Brush.Surface = _placeholder;
        }
    }

    /// <summary>Drops every tile and the graphics device; the next <see cref="Update"/> starts over.</summary>
    public void Release()
    {
        Visual.Children.RemoveAll();
        foreach (var tile in _tiles.Values) tile.Dispose();
        foreach (var tile in _spare) tile.Dispose();
        _tiles.Clear();
        _spare.Clear();
        HasDrawn = false;
        _placeholder?.Dispose();
        _placeholder = null;
        _deferred?.Dispose();
        _deferred = null;
        _brush?.Dispose();
        _brush = null;
        _graphics?.Dispose();
        _graphics = null;
        if (_device != null)
        {
            _device.DeviceLost -= OnDeviceLost;
            _device = null;
        }
    }

    public void Dispose()
    {
        Release();
        Visual.Dispose();
    }

    private void EnsureGraphics(CanvasDevice device, int pixels)
    {
        bool sameDevice = ReferenceEquals(device, _device) && _graphics != null;
        if (sameDevice && pixels == _pixels) return;
        if (!sameDevice)
        {
            Release();
            _device = device;
            device.DeviceLost += OnDeviceLost;
            _graphics = CanvasComposition.CreateCompositionGraphicsDevice(_compositor, device);
            _brush = new CanvasImageBrush(device) { Interpolation = CanvasImageInterpolation.MultiSampleLinear };
            _pixels = pixels;
            _placeholder = CreateSurface();
            _deferred = CreateSurface();
        }
        else
        {
            // A new tile size or monitor scale; resizing in place keeps the pooled tiles.
            _pixels = pixels;
            var size = new SizeInt32(pixels, pixels);
            _placeholder!.Resize(size);
            _deferred!.Resize(size);
            foreach (var tile in _tiles.Values) tile.Surface.Resize(size);
            foreach (var tile in _spare) tile.Surface.Resize(size);
            Invalidate();
        }

        DrawSharedSurface(_placeholder!, device, ImagePipeline.GetLoadingIndicator().Bitmap, pixels);
        DrawSharedSurface(_deferred!, device, ImagePipeline.GetDeferredPreviewIndicator().Bitmap, pixels);
    }

    private void DrawSharedSurface(CompositionDrawingSurface surface, CanvasDevice device, CanvasBitmap? bitmap, int pixels)
    {
        var rect = new Rect(0, 0, pixels, pixels);
        using (var ds = CanvasComposition.CreateDrawingSession(surface, rect, 96))
        {
            ds.Clear(Colors.Transparent);
            if (bitmap != null && ReferenceEquals(bitmap.Device, device))
                ThumbnailDrawing.Draw(ds, _brush!, bitmap, rect, PlaceholderCornerFraction * pixels, 0);
        }
        _brush!.Image = null;
    }

    private CompositionDrawingSurface CreateSurface() =>
        _graphics!.CreateDrawingSurface(new Windows.Foundation.Size(_pixels, _pixels),
            DirectXPixelFormat.B8G8R8A8UIntNormalized, DirectXAlphaMode.Premultiplied);

    private void Draw(CompositionDrawingSurface surface, PreviewDisplayItem preview, float tileSize)
    {
        var bounds = new Rect(0, 0, _pixels, _pixels);
        using (var ds = CanvasComposition.CreateDrawingSession(surface, bounds, 96))
        {
            ds.Clear(Colors.Transparent);
            // Scale the radius into surface pixels so it matches the selection border when displayed.
            float radius = Constants.ThumbnailCornerRadius * _pixels / tileSize;
            ThumbnailDrawing.Draw(ds, _brush!, preview.Bitmap, bounds, radius, preview.Rotation);
        }
        // The brush outlives the lease; holding the bitmap would keep an evicted preview on the GPU.
        _brush!.Image = null;
    }

    private void OnDeviceLost(CanvasDevice sender, object args) => _dispatcher.TryEnqueue(() =>
    {
        // A queued notification from an old device must leave its replacement intact.
        if (!ReferenceEquals(sender, _device)) return;
        Release();
        DeviceLost?.Invoke();
    });

    private sealed class Tile : IDisposable
    {
        public CompositionDrawingSurface Surface { get; }
        public CompositionSurfaceBrush Brush { get; }
        public SpriteVisual Visual { get; }
        // Identity for redraw checks. Sampling the bitmap requires a fresh lease from the photo's slots.
        public PreviewDisplayItem? Preview { get; set; }
        public bool Deferred { get; set; }

        public Tile(Compositor compositor, CompositionDrawingSurface surface)
        {
            Surface = surface;
            Brush = compositor.CreateSurfaceBrush();
            Brush.Stretch = CompositionStretch.Fill;
            Visual = compositor.CreateSpriteVisual();
            Visual.Brush = Brush;
            Visual.IsVisible = false;
        }

        public void Dispose()
        {
            Visual.Dispose();
            Brush.Dispose();
            Surface.Dispose();
        }
    }
}
