// KawaPaint - Avalonia canvas control. Displays a Document (flattened to a composite Surface)
// with zoom/pan, paints the pencil onto the active layer, and records undo/redo history.

using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using KawaPaint.App.Core;
using KawaPaint.Engine;
using KawaPaint.Engine.MailMerge;

namespace KawaPaint.App;

public sealed partial class SurfaceView : Control
{
    private Document? _document;
    private Surface? _composite;
    private WriteableBitmap? _bitmap;
    private readonly Dictionary<DocumentFrame, int> _frameContentVersions = new();

    // Bumped every time a different document (or a crop/resize/rotate/flatten result) is adopted.
    // Tools that anchor state to image coordinates across gestures - Clone Stamp's source point -
    // compare against this to notice their anchor now refers to a canvas that no longer exists.
    private int _documentVersion;

    private int _antPhase;
    private DispatcherTimer? _antTimer;
    private List<OutlineSegment> _antOutline = new();
    // The ants are painted into a screen-sized overlay rather than stroked as vector paths: an
    // outline with hundreds of thousands of edges (a Magic Wand pick on a photo) would otherwise
    // take seconds per animation tick. The outline's screen pixels are listed once per view, and
    // each tick only recolours them.
    private WriteableBitmap? _antBitmap;
    private readonly List<int> _antPixels = new();
    private (double Zoom, Point Origin, PixelSize Size) _antView;
    private int _antPaintedPhase;

    public Selection? Selection { get; private set; }

    private double _zoom = 1.0;
    private Point _origin;
    private bool _panning;
    private Point _lastPointer;
    private readonly Dictionary<int, Point> _touches = new();

    // One-finger drawing waits before it starts: the first finger of a pinch lands a few
    // milliseconds before the second, and drawing on it straight away left a stray dab behind
    // every zoom. The finger becomes a stroke once it has moved far enough for long enough, or
    // lifts (a tap); a second finger arriving first turns it into navigation instead.
    private const double TouchDrawSlop = 6;
    private const ulong TouchDrawDelayMs = 80;
    private (int Id, Point Start, Point Last, ulong Time)? _pendingTouch;
    private int? _touchStrokeId;

    /// <summary>How long a finger must rest without moving to count as a long press.</summary>
    public static readonly TimeSpan LongPressDelay = TimeSpan.FromMilliseconds(500);
    private DispatcherTimer? _longPressTimer;
    private IPointer? _longPressPointer;

    /// <summary>
    /// A finger held still on the canvas, in control coordinates. Nothing is drawn: the touch
    /// interfaces open their quick menu for the current tool here.
    /// </summary>
    public event Action<Point>? LongPressed;
    private bool _fitPending = true;

    private bool _drawing;
    private Point? _cursorScreen;

    // The pointer this control captured for the gesture in flight, kept so a tool that hands the
    // canvas off to a modal dialog can give the capture back before the dialog shows. See
    // RequestFromTool.
    private IPointer? _capturedPointer;

    public ColorBgra BrushColor { get; set; } = ColorBgra.Black;
    public ColorBgra SecondaryColor { get; set; } = ColorBgra.White;
    public int BrushWidth { get; set; } = 3;

    /// <summary>Paintbrush edge falloff, 0 (fully soft) to 1 (hard). See PaintbrushTool.</summary>
    public double BrushHardness { get; set; } = 0.75;

    public bool Antialias { get; set; } = true;
    public int FillTolerance { get; set; } = 32;
    public bool GlobalFill { get; set; }
    public bool FillShapes { get; set; }
    public PressureMapping PencilPressure { get; set; } = PressureMapping.Size;
    public PressureMapping PaintbrushPressure { get; set; } = PressureMapping.Size;
    public PressureMapping EraserPressure { get; set; } = PressureMapping.Size;
    public bool PenEraserEnabled { get; set; } = true;
    public bool TouchNavigationEnabled { get; set; } = true;
    public bool TouchDrawingEnabled { get; set; }

    /// <summary>Multiplies how far a wheel, trackpad scroll or trackpad pinch zooms; see <see cref="WheelZoom"/>.</summary>
    public double ZoomSensitivity { get; set; } = 1.0;

    /// <summary>
    /// Wheel and two-finger scrolling pan the view, and zoom only with Ctrl (or Cmd) held, like
    /// most trackpad-first apps. A trackpad pinch still zooms: Windows and browsers report it as a
    /// Ctrl+wheel, and macOS as a magnify gesture.
    /// </summary>
    public bool ScrollPans { get; set; }
    public SelectionCombineMode SelectionCombineMode { get; set; } = SelectionCombineMode.Replace;

    public ITool CurrentTool { get; set; } = new PencilTool();

    /// <summary>Raised by the color-picker tool with the sampled color.</summary>
    public event Action<ColorBgra>? PrimaryColorPicked;

    /// <summary>Raised by the text tool at the clicked image point (x,y).</summary>
    public event Action<int, int>? TextRequested;
    public event Action<int, int>? DynamicTextRequested;

    /// <summary>Raised as the pointer moves, with the image-space coordinate under it. Also raised
    /// once with <see cref="CursorGone"/> in both components when the pointer leaves the canvas.</summary>
    public event Action<int, int>? CursorMoved;

    /// <summary>Coordinate reported by <see cref="CursorMoved"/> when the pointer is no longer over
    /// the canvas at all. Subscribers need no special case for it: it is outside every possible
    /// document, which is already the "not over a pixel" state they render.</summary>
    public const int CursorGone = int.MinValue;

    private Surface? _preStroke;
    private SelectionSnapshot? _preSelection;   // selection when the gesture began, for its undo step

    // The layers under the one being painted, flattened once per gesture: tools that recomposite
    // the whole canvas on every move (Move, full-canvas shape previews) then only blend the
    // active layer and whatever lies above it. Built on the first full recomposite of a gesture,
    // dropped when the gesture ends, and rebuilt if anything below changes in between.
    private Surface? _gestureBackdrop;
    private bool _gestureBackdropDrew;
    private BackdropLayer[] _gestureBackdropLayers = Array.Empty<BackdropLayer>();
    private DocumentFrame? _gestureBackdropFrame;

    private readonly record struct BackdropLayer(Layer Layer, bool Visible, byte Opacity, BlendMode Mode);

    // The same idea for a layer property dragged on a slider (opacity): every tick used to
    // recomposite every layer, about a quarter of a second on a large many-layer canvas. The
    // layers under the edited one are flattened on the first tick and reused while nothing else
    // renders in between; any other render bumps the frame's content version and drops it.
    private Surface? _propertyBackdrop;
    private bool _propertyBackdropDrew;
    private Layer? _propertyBackdropLayer;
    private BackdropLayer[] _propertyBackdropLayers = Array.Empty<BackdropLayer>();
    private DocumentFrame? _propertyBackdropFrame;
    private int _propertyBackdropVersion = -1;
    private ToolContext? _toolCtx;
    private ITool? _gestureTool;
    private readonly EraserTool _penEraserTool = new();

    // A tool asks for history at the start of its gesture, before it has touched a pixel.
    // The step is only built at pointer-up, when the changed region is known and can be
    // captured as a tile delta rather than a whole-surface clone.
    private Layer? _pendingHistoryLayer;
    private string _pendingHistoryName = "Edit";

    public HistoryStack History { get; } = new();
    public Document? Document => _document;
    public Layer? ActiveLayer { get; private set; }

    /// <summary>Raised when the document or its layer list changes (for panels / status).</summary>
    public event EventHandler? DocumentChanged;

    public SurfaceView()
    {
        ClipToBounds = true;
        Focusable = true;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.None);

        // Each step remembers the animation frame it was recorded in, and undo/redo return to
        // that frame first: layer add/delete/reorder steps act on the current layer stack, so
        // replaying them from another frame would edit the wrong one (and a pixel step replayed
        // off-screen would change a frame the user isn't looking at). A frame that isn't in the
        // current document belongs to one a canvas operation swapped out; that step's own
        // document swap brings it back before it matters.
        History.CaptureScope = () => _document?.ActiveFrame;
        History.EnterScope = scope =>
        {
            if (scope is not DocumentFrame frame || _document is null) return;
            int index = _document.IndexOfFrame(frame);
            if (index >= 0 && index != _document.ActiveFrameIndex) SetActiveFrame(index);
        };

        // A macOS trackpad pinch arrives as a magnify gesture, not as a wheel event.
        AddHandler(PointerTouchPadGestureMagnifyEvent, OnTouchPadMagnify);
    }

    public double Zoom => _zoom;

    /// <summary>Screen-space position of image pixel (0,0). Combined with Zoom this is the whole
    /// image-to-screen transform; RulerBar uses it to place its ticks.</summary>
    public Point Origin => _origin;

    /// <summary>The canvas-pixel rectangle currently visible through this control. Live effects
    /// use it as their destination ROI; kernels remain free to sample outside it.</summary>
    public EffectBounds VisibleImageBounds
    {
        get
        {
            if (_document is null || _zoom <= 0 || Bounds.Width <= 0 || Bounds.Height <= 0)
                return default;
            int left = (int)Math.Floor((0 - _origin.X) / _zoom);
            int top = (int)Math.Floor((0 - _origin.Y) / _zoom);
            int right = (int)Math.Ceiling((Bounds.Width - _origin.X) / _zoom);
            int bottom = (int)Math.Ceiling((Bounds.Height - _origin.Y) / _zoom);
            return new EffectBounds(left, top, right - left, bottom - top)
                .Clip(ActiveLayer?.Surface ?? _composite!);
        }
    }

    /// <summary>Raised whenever Zoom or Origin changes (fit, zoom in/out/actual, wheel-zoom, pan
    /// drag) - a ruler bar redraws on this rather than polling every frame.</summary>
    public event Action? ViewChanged;

    /// <summary>Loads a document as a fresh editing session: the old one is disposed and undo history is dropped.</summary>
    public void SetDocument(Document document)
    {
        Document? old = Adopt(document);
        old?.Dispose();
        History.Clear();
        _draggedGuide = null;
        ClearGuides();
    }

    /// <summary>
    /// Swaps in a document produced by a canvas-level operation (crop/resize/rotate/flatten),
    /// keeping undo history. The outgoing document is returned, NOT disposed, so a memento can
    /// put it back.
    /// </summary>
    public Document? ReplaceDocument(Document document) => Adopt(document);

    private Document? Adopt(Document document)
    {
        // A shortcut or replay can replace the document before pointer-up. Finalize while the
        // old layer and composite still exist, then release capture before disposing them.
        EndPointerGesture();

        Document? old = _document;
        EndLayerPropertyPreview();
        _composite?.Dispose();
        _bitmap?.Dispose();

        _documentVersion++;
        _document = document;
        _frameContentVersions.Clear();
        foreach (DocumentFrame frame in document.Frames) _frameContentVersions[frame] = 0;
        ActiveLayer = document.LayerCount > 0 ? document.Layers[^1] : document.AddLayer();
        _composite = new Surface(document.Width, document.Height);
        Selection = new Selection(document.Width, document.Height);
        _bitmap = new WriteableBitmap(
            new PixelSize(document.Width, document.Height),
            new Vector(96, 96),
            PixelFormat.Bgra8888,
            AlphaFormat.Unpremul);

        NotifySelectionChanged();   // stops the marching-ants timer for the discarded selection
        _fitPending = true;
        RenderCompositeCore(contentChanged: false);
        InvalidateVisual();
        DocumentChanged?.Invoke(this, EventArgs.Empty);
        return old;
    }

    /// <summary>Announces that layer pixels/order changed, so panels can refresh (thumbnails etc.).</summary>
    public void NotifyLayersChanged() => DocumentChanged?.Invoke(this, EventArgs.Empty);

    public void SetActiveLayer(Layer layer)
    {
        if (_document is not null && _document.IndexOf(layer) >= 0)
        {
            if (!ReferenceEquals(ActiveLayer, layer)) EndPointerGesture();
            ActiveLayer = layer;
            DocumentChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Bumped every time the composite is re-rendered. Panels that derive something from layer
    /// pixels - the Layers panel's thumbnails - use it to tell a rebuild that needs new pixel work
    /// from one that does not: a DocumentChanged raised purely by selecting a different row leaves
    /// this alone. Safe as a cache key in that direction, because layer pixels cannot change
    /// *visibly* without a recomposite; the reverse is not true (a blend-mode or opacity change
    /// recomposites without touching any layer's own pixels), which costs a redundant refresh and
    /// never a stale one.
    /// </summary>
    public int CompositeVersion { get; private set; }

    /// <summary>The flattened image of the active frame, as shown on screen. Read-only use only:
    /// the 3D paint preview samples it as the model's texture.</summary>
    public Surface? Composite => _composite;

    /// <summary>Raised whenever <see cref="Composite"/> is re-rendered, whole or in part.</summary>
    public event Action? CompositeChanged;

    /// <summary>Preview-cache key that is stable while frames are merely selected or played.</summary>
    public int FrameContentVersion(DocumentFrame frame) =>
        _frameContentVersions.TryGetValue(frame, out int version) ? version : 0;

    /// <summary>Re-flattens the document and pushes the result to the display bitmap.</summary>
    public void RenderComposite() => RenderCompositeCore(contentChanged: true);

    private void RenderCompositeCore(bool contentChanged)
    {
        if (_document is null || _composite is null) return;
        CompositeVersion++;
        CompositeChanged?.Invoke();
        if (contentChanged)
            _frameContentVersions[_document.ActiveFrame] = FrameContentVersion(_document.ActiveFrame) + 1;
        RenderDocument(0, 0, _composite.Width, _composite.Height, mayBuildBackdrop: true);
        RefreshBitmap();
    }

    /// <summary>Re-flattens and uploads only a changed canvas rectangle.</summary>
    public void RenderComposite(int x, int y, int width, int height)
    {
        if (_document is null || _composite is null || width <= 0 || height <= 0) return;
        int left = Math.Clamp(x, 0, _document.Width);
        int top = Math.Clamp(y, 0, _document.Height);
        int right = (int)Math.Clamp((long)x + width, 0, _document.Width);
        int bottom = (int)Math.Clamp((long)y + height, 0, _document.Height);
        if (right <= left || bottom <= top) return;
        CompositeVersion++;
        CompositeChanged?.Invoke();
        _frameContentVersions[_document.ActiveFrame] = FrameContentVersion(_document.ActiveFrame) + 1;
        RenderDocument(left, top, right - left, bottom - top, mayBuildBackdrop: false);
        RefreshBitmap(left, top, right - left, bottom - top);
    }

    private void RenderDocument(int x, int y, int width, int height, bool mayBuildBackdrop)
    {
        int firstLayer = GestureBackdropLayers(mayBuildBackdrop);
        if (firstLayer > 0)
            _document!.RenderTo(_composite!, x, y, width, height,
                _gestureBackdropDrew ? _gestureBackdrop : null, firstLayer);
        else
            _document!.RenderTo(_composite!, x, y, width, height);
    }

    /// <summary>
    /// How many bottom layers <see cref="_gestureBackdrop"/> holds for the current gesture, or 0
    /// when there is none to use. Small rectangles never build it: a brush dab is cheaper to
    /// recomposite outright than a full flatten of the layers below.
    /// </summary>
    private int GestureBackdropLayers(bool mayBuild)
    {
        if (!_drawing || _document is null || _composite is null || ActiveLayer is null) return 0;
        int index = _document.IndexOf(ActiveLayer);
        if (index <= 0) return 0;

        if (_gestureBackdrop is not null && BackdropStillValid(index)) return index;
        if (!mayBuild) return 0;

        if (_gestureBackdrop is null || _gestureBackdrop.Width != _composite.Width
            || _gestureBackdrop.Height != _composite.Height)
        {
            _gestureBackdrop?.Dispose();
            _gestureBackdrop = new Surface(_composite.Width, _composite.Height);
        }
        _gestureBackdropDrew = _document.RenderBottomLayersTo(_gestureBackdrop, index);
        _gestureBackdropFrame = _document.ActiveFrame;
        _gestureBackdropLayers = new BackdropLayer[index];
        for (int i = 0; i < index; i++) _gestureBackdropLayers[i] = StateOf(_document.Layers[i]);
        return index;
    }

    /// <summary>Whether the backdrop was built from exactly these layers, with the same
    /// properties that decide how they composite.</summary>
    private bool BackdropStillValid(int count)
    {
        if (_gestureBackdropFrame != _document!.ActiveFrame || _gestureBackdropLayers.Length != count) return false;
        for (int i = 0; i < count; i++)
            if (_gestureBackdropLayers[i] != StateOf(_document.Layers[i])) return false;
        return true;
    }

    private static BackdropLayer StateOf(Layer layer) => new(layer, layer.Visible, layer.Opacity, layer.BlendMode);

    /// <summary>
    /// Re-renders the whole canvas after a property of the active layer changed during a slider
    /// drag. Same result as <see cref="RenderComposite()"/>, but the layers below the active one
    /// are flattened once for the drag instead of on every tick. Call
    /// <see cref="EndLayerPropertyPreview"/> when the drag ends.
    /// </summary>
    public void RenderLayerPropertyPreview()
    {
        if (_document is null || _composite is null || ActiveLayer is null) return;
        int index = _document.IndexOf(ActiveLayer);
        if (index <= 0 || _drawing) { RenderComposite(); return; }

        DocumentFrame frame = _document.ActiveFrame;
        bool valid = _propertyBackdrop is not null
            && _propertyBackdrop.Width == _composite.Width && _propertyBackdrop.Height == _composite.Height
            && _propertyBackdropLayer == ActiveLayer
            && _propertyBackdropFrame == frame
            && _propertyBackdropVersion == FrameContentVersion(frame)
            && _propertyBackdropLayers.Length == index;
        for (int i = 0; valid && i < index; i++)
            valid = _propertyBackdropLayers[i] == StateOf(_document.Layers[i]);

        if (!valid)
        {
            if (_propertyBackdrop is null || _propertyBackdrop.Width != _composite.Width
                || _propertyBackdrop.Height != _composite.Height)
            {
                _propertyBackdrop?.Dispose();
                _propertyBackdrop = new Surface(_composite.Width, _composite.Height);
            }
            _propertyBackdropDrew = _document.RenderBottomLayersTo(_propertyBackdrop, index);
            _propertyBackdropLayer = ActiveLayer;
            _propertyBackdropFrame = frame;
            _propertyBackdropLayers = new BackdropLayer[index];
            for (int i = 0; i < index; i++) _propertyBackdropLayers[i] = StateOf(_document.Layers[i]);
        }

        CompositeVersion++;
        CompositeChanged?.Invoke();
        _frameContentVersions[frame] = FrameContentVersion(frame) + 1;
        _document.RenderTo(_composite, 0, 0, _composite.Width, _composite.Height,
            _propertyBackdropDrew ? _propertyBackdrop : null, index);
        _propertyBackdropVersion = FrameContentVersion(frame);
        RefreshBitmap();
    }

    /// <summary>Releases what <see cref="RenderLayerPropertyPreview"/> kept for the drag.</summary>
    public void EndLayerPropertyPreview()
    {
        _propertyBackdrop?.Dispose();
        _propertyBackdrop = null;
        _propertyBackdropLayer = null;
        _propertyBackdropFrame = null;
        _propertyBackdropLayers = Array.Empty<BackdropLayer>();
        _propertyBackdropVersion = -1;
    }

    private unsafe void RefreshBitmap()
        => RefreshBitmap(0, 0, _composite?.Width ?? 0, _composite?.Height ?? 0);

    private unsafe void RefreshBitmap(int x, int y, int width, int height)
    {
        if (_composite is null || _bitmap is null) return;
        using ILockedFramebuffer fb = _bitmap.Lock();
        int rowBytes = width * ColorBgra.SizeOf;
        byte* dst = (byte*)fb.Address;
        for (int row = y; row < y + height; row++)
        {
            byte* src = _composite.GetRowPointer(row) + (long)x * ColorBgra.SizeOf;
            byte* target = dst + (long)row * fb.RowBytes + (long)x * ColorBgra.SizeOf;
            System.Buffer.MemoryCopy(src, target, rowBytes, rowBytes);
        }
    }

    /// <summary>Starts/stops the marching-ants animation and repaints. Called by selection tools.</summary>
    public void NotifySelectionChanged()
    {
        bool active = Selection is { IsActive: true };
        RebuildMarchingAntGeometry();

        if (active && _antTimer is null)
        {
            _antTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _antTimer.Tick += (_, _) => { _antPhase++; InvalidateVisual(); };
            _antTimer.Start();
        }
        else if (!active && _antTimer is not null)
        {
            _antTimer.Stop();
            _antTimer = null;
        }

        InvalidateVisual();
    }

    private bool GestureHandlesSelection => _gestureTool is IHandlesSelection { HandlesSelection: true };

    private void ClipToSelection()
    {
        if (GestureHandlesSelection) return;
        if (Selection is { IsActive: true } && ActiveLayer is not null && _preStroke is not null)
            Selection.Clip(ActiveLayer.Surface, _preStroke);
    }

    private void ClipToSelection(int x, int y, int width, int height)
    {
        if (GestureHandlesSelection) return;
        if (Selection is { IsActive: true } && ActiveLayer is not null && _preStroke is not null)
            Selection.Clip(ActiveLayer.Surface, _preStroke, x, y, width, height);
    }

    public void Undo()
    {
        EndPointerGesture();
        History.Undo();
        AfterHistoryChange(History.LastChangedArea);
    }

    public void Redo()
    {
        EndPointerGesture();
        History.Redo();
        AfterHistoryChange(History.LastChangedArea);
    }

    /// <summary>Moves the undo caret directly to a position - what clicking a History panel row does.</summary>
    public void JumpToHistory(int position)
    {
        EndPointerGesture();
        History.JumpTo(position);
        AfterHistoryChange(History.LastChangedArea);
    }

    /// <summary>
    /// Continues the timeline from caret <paramref name="position"/> into another branch and moves
    /// to its tip (see HistoryStack.SwitchBranch).
    /// </summary>
    public void SwitchHistoryBranch(int position, int branch)
    {
        EndPointerGesture();
        History.SwitchBranch(position, branch);
        AfterHistoryChange(History.LastChangedArea);
    }

    /// <summary>
    /// Drops a step and everything after it (see HistoryStack.TruncateFrom for why this can't be
    /// a single arbitrary item instead).
    /// </summary>
    public void TruncateHistoryFrom(int index)
    {
        History.TruncateFrom(index);
        AfterHistoryChange();
    }

    public void ClearHistory()
    {
        History.Clear();
        AfterHistoryChange();
    }

    private void AfterHistoryChange((int X, int Y, int Width, int Height)? changedArea = null)
    {
        // A structural memento may have added/removed/reordered layers, so re-sync the
        // active layer and the panel in addition to recompositing.
        if (_document is not null && (ActiveLayer is null || _document.IndexOf(ActiveLayer) < 0))
            ActiveLayer = _document.LayerCount > 0 ? _document.Layers[^1] : null;
        // A pixel-only step reports the rectangle it touched; recompositing just that keeps undo
        // of a brush stroke on a large canvas as cheap as the stroke itself.
        if (changedArea is { } area)
            RenderComposite(area.X, area.Y, area.Width, area.Height);
        else
            RenderComposite();
        InvalidateVisual();
        DocumentChanged?.Invoke(this, EventArgs.Empty);
    }

    private void FitToView()
    {
        if (_composite is null || Bounds.Width <= 0 || Bounds.Height <= 0) return;
        double zx = Bounds.Width / _composite.Width;
        double zy = Bounds.Height / _composite.Height;
        _zoom = Math.Min(Math.Min(zx, zy), 1.0);
        double w = _composite.Width * _zoom;
        double h = _composite.Height * _zoom;
        _origin = new Point((Bounds.Width - w) / 2, (Bounds.Height - h) / 2);
    }

    // Render-time brushes/pens are fixed, so they are built once instead of per frame.
    private static readonly IBrush Backdrop = new SolidColorBrush(Color.FromRgb(0x30, 0x30, 0x30));
    private static readonly IBrush CheckLight = new SolidColorBrush(Color.FromRgb(0xC0, 0xC0, 0xC0));
    private static readonly IBrush CheckDark = new SolidColorBrush(Color.FromRgb(0x80, 0x80, 0x80));
    private static readonly IBrush Checkerboard = CreateCheckerboardBrush();
    private static readonly IPen EdgePen = new Pen(Brushes.Black, 1);
    private static readonly IPen CursorLight = new Pen(new SolidColorBrush(Color.FromArgb(200, 255, 255, 255)), 1);
    private static readonly IPen CursorDark = new Pen(new SolidColorBrush(Color.FromArgb(200, 0, 0, 0)), 1);
    private static readonly IBrush DynamicZoneFill = new SolidColorBrush(Color.FromArgb(28, 30, 210, 230));
    private static readonly IBrush DynamicZoneLabel = new SolidColorBrush(Color.FromArgb(245, 210, 252, 255));
    private static readonly Typeface DynamicZoneFace = new("Inter");
    private static readonly IPen DynamicZonePen = new Pen(new SolidColorBrush(Color.FromArgb(230, 30, 210, 230)), 1.5,
        dashStyle: new DashStyle(new[] { 5d, 3d }, 0));

    // Pen-path overlay. Every line is drawn twice, a dark casing under a light core, because the
    // path has to stay readable over whatever the image happens to be underneath it.
    private static readonly IPen PathCasing = new Pen(new SolidColorBrush(Color.FromArgb(190, 0, 0, 0)), 3.5);
    private static readonly IPen PathCore = new Pen(new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)), 1.4);
    private static readonly IPen PathRubberBand = new Pen(new SolidColorBrush(Color.FromArgb(230, 255, 255, 255)), 1.4,
        dashStyle: new DashStyle(new[] { 4d, 3d }, 0));
    // Avalonia measures dash lengths in multiples of the pen's thickness, so the casing's pattern
    // is divided by its own thickness ratio to land on the same dashes as the core above.
    private static readonly IPen PathRubberBandCasing = new Pen(new SolidColorBrush(Color.FromArgb(190, 0, 0, 0)), 3.5,
        dashStyle: new DashStyle(new[] { 4d * 1.4 / 3.5, 3d * 1.4 / 3.5 }, 0));
    private static readonly IPen HandleArm = new Pen(new SolidColorBrush(Color.FromArgb(220, 90, 200, 255)), 1);
    private static readonly IPen NodeEdge = new Pen(new SolidColorBrush(Color.FromArgb(255, 20, 20, 20)), 1);
    private static readonly IBrush HandleFill = new SolidColorBrush(Color.FromArgb(255, 90, 200, 255));
    private static readonly IBrush AnchorFill = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
    private static readonly IBrush CloseAnchorFill = new SolidColorBrush(Color.FromArgb(255, 110, 235, 130));

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        context.FillRectangle(Backdrop, new Rect(Bounds.Size));

        if (_composite is null || _bitmap is null) return;

        if (_fitPending && Bounds.Width > 0)
        {
            FitToView();
            _fitPending = false;
            // The status bar's zoom readout is driven by this event; posted rather than raised
            // inline so nothing mutates the visual tree during a render pass.
            Dispatcher.UIThread.Post(() => { ZoomChanged?.Invoke(_zoom); ViewChanged?.Invoke(); });
        }

        double w = _composite.Width * _zoom;
        double h = _composite.Height * _zoom;
        var dest = new Rect(_origin.X, _origin.Y, w, h);
        DrawCheckerboard(context, dest);
        context.DrawImage(_bitmap, new Rect(0, 0, _composite.Width, _composite.Height), dest);
        DrawPixelGrid(context, _composite.Width, _composite.Height);

        if (Selection is { IsActive: true })
            DrawMarchingAnts(context);

        foreach (DynamicTextZone zone in _document!.DynamicTextZones)
        {
            var zoneRect = new Rect(_origin.X + zone.X * _zoom, _origin.Y + zone.Y * _zoom,
                zone.Width * _zoom, zone.Height * _zoom);
            context.DrawRectangle(DynamicZoneFill, DynamicZonePen, zoneRect);

            if (zoneRect.Width > 24 && zoneRect.Height > 14)
            {
                string label = $"{zone.Name}: {zone.Template}";
                if (label.Length > 80) label = label[..77] + "...";
                var formatted = new FormattedText(label, System.Globalization.CultureInfo.InvariantCulture,
                    FlowDirection.LeftToRight, DynamicZoneFace, 10, DynamicZoneLabel);
                using (context.PushClip(zoneRect.Deflate(3)))
                    context.DrawText(formatted, zoneRect.TopLeft + new Vector(4, 3));
            }
        }

        if (CurrentTool is PenTool { HasPath: true } pen) DrawPenPath(context, pen);

        context.DrawRectangle(null, EdgePen, dest);
        DrawGuides(context);

        if (_cursorScreen is Point cs && ShowsBrushCursor && !_panning)
        {
            double r = Math.Max(1.0, BrushWidth / 2.0) * _zoom;
            context.DrawEllipse(null, CursorLight, cs, r + 1, r + 1);
            context.DrawEllipse(null, CursorDark, cs, r, r);
        }

        if (_demoCursorImage is Point dc)
        {
            Point p = ImageToControl(dc.X, dc.Y);
            double r = Math.Max(4.0, Math.Max(1.0, BrushWidth / 2.0) * _zoom);
            context.DrawEllipse(_demoCursorDown ? DemoCursorFill : null, DemoCursorPen, p, r, r);
            context.DrawEllipse(null, DemoCursorPen, p, 1.5, 1.5);
        }
    }

    private unsafe void DrawMarchingAnts(DrawingContext context)
    {
        if (_antOutline.Count == 0) return;
        var size = new PixelSize((int)Math.Ceiling(Bounds.Width), (int)Math.Ceiling(Bounds.Height));
        if (size.Width <= 0 || size.Height <= 0) return;

        if (_antBitmap is null || _antBitmap.PixelSize != size)
        {
            _antBitmap?.Dispose();
            _antBitmap = new WriteableBitmap(size, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            _antView = default;
        }

        using (ILockedFramebuffer fb = _antBitmap.Lock())
        {
            uint* pixels = (uint*)fb.Address;
            int stride = fb.RowBytes / 4;
            if (_antView != (_zoom, _origin, size))
            {
                new Span<uint>(pixels, stride * size.Height).Clear();
                ListAntPixels(pixels, stride, size);
                _antView = (_zoom, _origin, size);
                _antPaintedPhase = _antPhase - 1;
            }

            if (_antPaintedPhase != _antPhase)
            {
                // Diagonal stripes, four pixels wide, that slide along as the phase advances.
                foreach (int offset in _antPixels)
                {
                    int x = offset % stride, y = offset / stride;
                    pixels[offset] = (((x + y + _antPhase) >> 2) & 1) == 0 ? 0xFF000000u : 0xFFFFFFFFu;
                }
                _antPaintedPhase = _antPhase;
            }
        }

        context.DrawImage(_antBitmap, new Rect(0, 0, size.Width, size.Height));
    }

    /// <summary>Marks every visible screen pixel the outline passes through, once each.</summary>
    private unsafe void ListAntPixels(uint* pixels, int stride, PixelSize size)
    {
        _antPixels.Clear();
        foreach (OutlineSegment s in _antOutline)
        {
            double x0 = ScreenPixel(_origin.X, s.X0), y0 = ScreenPixel(_origin.Y, s.Y0);
            double x1 = ScreenPixel(_origin.X, s.X1), y1 = ScreenPixel(_origin.Y, s.Y1);
            if (x1 < 0 || y1 < 0 || x0 >= size.Width || y0 >= size.Height) continue;

            int left = (int)Math.Max(x0, 0), right = (int)Math.Min(x1, size.Width - 1);
            int top = (int)Math.Max(y0, 0), bottom = (int)Math.Min(y1, size.Height - 1);
            for (int y = top; y <= bottom; y++)
                for (int x = left; x <= right; x++)
                {
                    int offset = y * stride + x;
                    if (pixels[offset] != 0) continue;
                    pixels[offset] = 1;
                    _antPixels.Add(offset);
                }
        }
    }

    private double ScreenPixel(double origin, int imageCoordinate) => Math.Floor(origin + imageCoordinate * _zoom);

    /// <summary>
    /// Paints the pen tool's in-progress outline: the curve itself, the rubber band trailing to
    /// the cursor, and a grab handle on every node. Drawn in screen space rather than under the
    /// zoom transform, so the furniture keeps one constant, clickable size at any magnification -
    /// which is also the size <see cref="PenTool"/> hit-tests against.
    /// </summary>
    private void DrawPenPath(DrawingContext context, PenTool pen)
    {
        IReadOnlyList<PenAnchor> anchors = pen.Anchors;

        if (anchors.Count > 1)
        {
            var geometry = new StreamGeometry();
            using (StreamGeometryContext writer = geometry.Open())
            {
                writer.BeginFigure(ImageToControl(anchors[0].X, anchors[0].Y), false);
                for (int i = 1; i < anchors.Count; i++)
                {
                    PenAnchor a = anchors[i - 1], b = anchors[i];
                    writer.CubicBezierTo(ImageToControl(a.OutX, a.OutY),
                                         ImageToControl(b.InX, b.InY),
                                         ImageToControl(b.X, b.Y));
                }
                writer.EndFigure(false);
            }
            context.DrawGeometry(null, PathCasing, geometry);
            context.DrawGeometry(null, PathCore, geometry);
        }

        // The segment the next click would add, previewed from the open end of the path. Its far
        // control point sits on the cursor, which is what a click with no drag would produce.
        if (pen.Hover is (double hx, double hy) && !pen.HoverClosesPath)
        {
            PenAnchor last = anchors[^1];
            var band = new StreamGeometry();
            using (StreamGeometryContext writer = band.Open())
            {
                writer.BeginFigure(ImageToControl(last.X, last.Y), false);
                writer.CubicBezierTo(ImageToControl(last.OutX, last.OutY),
                                     ImageToControl(hx, hy), ImageToControl(hx, hy));
                writer.EndFigure(false);
            }
            context.DrawGeometry(null, PathRubberBandCasing, band);
            context.DrawGeometry(null, PathRubberBand, band);
        }

        // Handles first so the anchors sit on top of their own arms.
        foreach (PenAnchor a in anchors)
        {
            if (a.IsCorner) continue;
            Point at = ImageToControl(a.X, a.Y);
            foreach (Point handle in new[] { ImageToControl(a.InX, a.InY), ImageToControl(a.OutX, a.OutY) })
            {
                context.DrawLine(HandleArm, at, handle);
                context.DrawEllipse(HandleFill, NodeEdge, handle, 3, 3);
            }
        }

        for (int i = 0; i < anchors.Count; i++)
        {
            Point at = ImageToControl(anchors[i].X, anchors[i].Y);
            // The first anchor grows and turns green once the cursor is on it and the outline has
            // enough nodes to enclose something: that click is the one that commits the selection.
            bool closes = i == 0 && pen.HoverClosesPath;
            double half = closes ? 4.5 : 3.2;
            context.DrawRectangle(closes ? CloseAnchorFill : AnchorFill, NodeEdge,
                new Rect(at.X - half, at.Y - half, half * 2, half * 2));
        }
    }

    /// <summary>
    /// Commits the pen tool's outline into the selection - the keyboard route to the click on the
    /// first anchor that normally closes it. False when the pen isn't the active tool, or its path
    /// has too few nodes to enclose an area; the caller leaves the key unhandled in that case.
    /// </summary>
    public bool ClosePenPath()
    {
        if (CurrentTool is not PenTool pen || Selection is null) return false;
        bool closed = false;
        ChangeSelection(pen.Name, () => closed = pen.ApplyAsSelection(Selection, SelectionCombineMode, Antialias));
        InvalidateVisual();
        return closed;
    }

    /// <summary>Throws away the pen's unfinished outline. False when there was none.</summary>
    public bool CancelPenPath()
    {
        if (CurrentTool is not PenTool { HasPath: true } pen) return false;
        pen.Clear();
        InvalidateVisual();
        return true;
    }

    /// <summary>Takes back the pen's most recently placed node. False when there was none.</summary>
    public bool RemoveLastPenAnchor()
    {
        if (CurrentTool is not PenTool pen || !pen.RemoveLastAnchor()) return false;
        InvalidateVisual();
        return true;
    }

    /// <summary>Switches the editable layer stack to another animation frame.</summary>
    public void SetActiveFrame(int index)
    {
        if (_document is null) return;
        bool changed = index != _document.ActiveFrameIndex;
        if (changed) EndPointerGesture();
        _document.SetActiveFrame(index);
        ActiveLayer = _document.LayerCount > 0 ? _document.Layers[^1] : _document.AddLayer();
        if (changed)
        {
            Selection?.SelectNone();
            NotifySelectionChanged();
        }
        RenderCompositeCore(contentChanged: false);
        InvalidateVisual();
        DocumentChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RebuildMarchingAntGeometry()
    {
        _antOutline = Selection is { IsActive: true } selection
            ? SelectionOutline.Trace(selection)
            : new List<OutlineSegment>();
        _antView = default;
        if (_antOutline.Count == 0)
        {
            _antBitmap?.Dispose();
            _antBitmap = null;
        }
    }

    private static IBrush CreateCheckerboardBrush()
    {
        var drawing = new DrawingGroup();
        drawing.Children.Add(new GeometryDrawing
        {
            Brush = CheckLight,
            Geometry = new RectangleGeometry(new Rect(0, 0, 16, 16))
        });
        drawing.Children.Add(new GeometryDrawing
        {
            Brush = CheckDark,
            Geometry = new RectangleGeometry(new Rect(8, 0, 8, 8))
        });
        drawing.Children.Add(new GeometryDrawing
        {
            Brush = CheckDark,
            Geometry = new RectangleGeometry(new Rect(0, 8, 8, 8))
        });

        return new DrawingBrush(drawing)
        {
            SourceRect = new RelativeRect(0, 0, 16, 16, RelativeUnit.Absolute),
            DestinationRect = new RelativeRect(0, 0, 16, 16, RelativeUnit.Absolute),
            Stretch = Stretch.None,
            TileMode = TileMode.Tile,
            AlignmentX = AlignmentX.Left,
            AlignmentY = AlignmentY.Top
        };
    }

    private static void DrawCheckerboard(DrawingContext context, Rect dest) =>
        context.FillRectangle(Checkerboard, dest);

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (SuppressPointerInput || _composite is null) return;

        if (e.Delta.Y == 0)
        {
            // A pure horizontal wheel gesture (trackpad swipe, shift+wheel) has no vertical
            // component to read a zoom direction from - `e.Delta.Y > 0 ? in : out` below used to
            // treat that as "out" unconditionally. Pan horizontally instead, reusing the same
            // _origin the mouse-drag pan already uses.
            if (e.Delta.X != 0)
            {
                // Match Avalonia's ScrollContentPresenter convention: positive wheel X reduces
                // scroll offset, which moves the content origin to the right. The old subtraction
                // made a two-finger horizontal gesture run opposite to every native scroller.
                _origin += new Point(e.Delta.X * 60, 0);
                InvalidateVisual();
                ViewChanged?.Invoke();
            }
            e.Handled = true;
            return;
        }

        bool zoomModifier = (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0;
        if (ScrollPans && !zoomModifier)
        {
            _origin += new Point(e.Delta.X * 60, e.Delta.Y * 60);
            InvalidateVisual();
            ViewChanged?.Invoke();
            e.Handled = true;
            return;
        }

        // Proportional to the delta: a mouse notch is one step, while a trackpad's stream of tiny
        // deltas adds up smoothly instead of zooming a full step per event.
        ZoomAround(e.GetPosition(this), WheelZoom.Factor(e.Delta.Y, ZoomSensitivity));
        e.Handled = true;
    }

    private void OnTouchPadMagnify(object? sender, PointerDeltaEventArgs e)
    {
        if (SuppressPointerInput || _composite is null) return;
        ZoomAround(e.GetPosition(this), WheelZoom.PinchFactor(e.Delta.Y, ZoomSensitivity));
        e.Handled = true;
    }

    /// <summary>Multiplies the zoom by <paramref name="factor"/>, keeping the image point under
    /// <paramref name="p"/> (control coordinates) where it is.</summary>
    private void ZoomAround(Point p, double factor)
    {
        if (factor == 1) return;
        double ix = (p.X - _origin.X) / _zoom;
        double iy = (p.Y - _origin.Y) / _zoom;
        _zoom = Math.Clamp(_zoom * factor, 0.02, 64.0);
        _origin = new Point(p.X - ix * _zoom, p.Y - iy * _zoom);
        InvalidateVisual();
        ZoomChanged?.Invoke(_zoom);
        ViewChanged?.Invoke();
    }

    private Point ControlToImage(Point p) => new((p.X - _origin.X) / _zoom, (p.Y - _origin.Y) / _zoom);

    private Point ImageToControl(double ix, double iy) => new(_origin.X + ix * _zoom, _origin.Y + iy * _zoom);

    // The paintbrush belongs here more than any of the others: it is the one tool with both a size
    // and a hardness control, so its footprint is the hardest to predict without seeing it.
    private bool ShowsBrushCursor =>
        CurrentTool is PencilTool or PaintbrushTool or EraserTool or CloneStampTool or RecolorTool;

    /// <summary>
    /// Restores an exact zoom/pan, as recorded in a demo's View events. Every other zoom path is
    /// relative to an anchor, which cannot reproduce a recorded view on a differently sized window.
    /// </summary>
    public void SetView(double zoom, double originX, double originY)
    {
        if (_composite is null) return;
        _fitPending = false;   // an explicit view beats the pending initial fit
        _zoom = Math.Clamp(zoom, 0.02, 64.0);
        _origin = new Point(originX, originY);
        InvalidateVisual();
        ZoomChanged?.Invoke(_zoom);
        ViewChanged?.Invoke();
    }

    // ---- demo playback cursor --------------------------------------------
    //
    // A replay with no visible pointer is hard to read: strokes appear from nowhere and the pauses
    // between them look like the app hung. This is a separate overlay from the brush cursor above
    // because it has to show for every tool, and has to show the button state.

    private Point? _demoCursorImage;
    private bool _demoCursorDown;

    private static readonly IPen DemoCursorPen = new Pen(new SolidColorBrush(Color.FromArgb(230, 255, 220, 80)), 1.5);
    private static readonly IBrush DemoCursorFill = new SolidColorBrush(Color.FromArgb(110, 255, 220, 80));

    /// <summary>Places the replay cursor at an image-space point. Null hides it.</summary>
    public void SetDemoCursor(double? ix, double? iy, bool down)
    {
        Point? next = ix is null || iy is null ? null : new Point(ix.Value, iy.Value);
        if (next == _demoCursorImage && down == _demoCursorDown) return;
        _demoCursorImage = next;
        _demoCursorDown = down;
        InvalidateVisual();
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_cursorScreen is not null) { _cursorScreen = null; InvalidateVisual(); }

        // CursorMoved is what drives the status-bar coordinate readout and the two ruler markers.
        // Without a final off-canvas report they all freeze at wherever the pointer last was and
        // keep pointing there while it is somewhere else entirely. Skipped mid-gesture, where the
        // pointer is captured and "left the control" does not mean the user stopped drawing.
        if (!_panning && !_drawing) CursorMoved?.Invoke(CursorGone, CursorGone);

        if (!_panning && !_drawing && CurrentTool is IHoverTool hoverTool && hoverTool.PointerHoverExited())
            InvalidateVisual();
    }

    /// <summary>Raised whenever the zoom factor changes.</summary>
    public event Action<double>? ZoomChanged;

    private void ZoomAround(Point anchor, double factor)
    {
        if (_composite is null) return;
        double ix = (anchor.X - _origin.X) / _zoom;
        double iy = (anchor.Y - _origin.Y) / _zoom;
        _zoom = Math.Clamp(_zoom * factor, 0.02, 64.0);
        _origin = new Point(anchor.X - ix * _zoom, anchor.Y - iy * _zoom);
        InvalidateVisual();
        ZoomChanged?.Invoke(_zoom);
        ViewChanged?.Invoke();
    }

    private Point ViewportCenter => new(Bounds.Width / 2, Bounds.Height / 2);

    public void ZoomIn() => ZoomAround(ViewportCenter, 1.25);
    public void ZoomOut() => ZoomAround(ViewportCenter, 1 / 1.25);

    public void ZoomToFit()
    {
        _fitPending = false;
        FitToView();
        InvalidateVisual();
        ZoomChanged?.Invoke(_zoom);
        ViewChanged?.Invoke();
    }

    public void ZoomActual() => ZoomAround(ViewportCenter, 1.0 / _zoom);

    /// <summary>
    /// While true, real pointer and wheel input on the canvas is ignored. Demo playback sets this:
    /// it drives strokes through BeginStroke/ExtendStroke, and a stray mouse move over the canvas
    /// would otherwise be handed to the very same in-flight gesture and drawn into the replay.
    /// (Found by moving the mouse during a replay and watching a line shoot off to the pointer.)
    /// </summary>
    public bool SuppressPointerInput { get; set; }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (SuppressPointerInput) return;
        var pt = e.GetCurrentPoint(this);

        if (e.Pointer.Type == PointerType.Touch)
        {
            // A pen or finger stroke in progress owns the canvas; extra fingers are palms.
            if (_drawing && (_toolCtx?.PointerKind == ToolPointerKind.Pen || _touchStrokeId is not null))
                return;

            if (TouchDrawingEnabled && _touches.Count == 0 && _pendingTouch is null && !_drawing && !_panning)
            {
                _pendingTouch = (e.Pointer.Id, pt.Position, pt.Position, e.Timestamp);
                e.Pointer.Capture(this);
                e.Handled = true;
                if (LongPressed is not null) StartLongPressTimer(e.Pointer);
                return;
            }

            if (_pendingTouch is { } pending)
            {
                _pendingTouch = null;
                if (TouchNavigationEnabled) _touches[pending.Id] = pending.Last;
            }
            if (TouchNavigationEnabled)
            {
                _touches[e.Pointer.Id] = pt.Position;
                e.Pointer.Capture(this);
                e.Handled = true;
            }
            return;
        }

        if (pt.Properties.IsMiddleButtonPressed || pt.Properties.IsRightButtonPressed)
        {
            _panning = true;
            _lastPointer = pt.Position;
            _capturedPointer = e.Pointer;
            e.Pointer.Capture(this);
        }
        else if (pt.Properties.IsLeftButtonPressed && GuideUnder(pt.Position) is { } guide)
        {
            _draggedGuide = guide;
            _capturedPointer = e.Pointer;
            e.Pointer.Capture(this);
            InvalidateVisual();
        }
        else if (pt.Properties.IsLeftButtonPressed && ActiveLayer is not null && _composite is not null)
        {
            Point img = SnapToGuide(ControlToImage(pt.Position));
            bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control);
            ToolPointerSample sample = PointerSample(pt, img);

            // Captured before the tool runs, not after: a tool that hands the canvas off to a modal
            // dialog gives the capture back from inside PointerDown (see RequestFromTool), and
            // capturing afterwards would silently take it straight back.
            _capturedPointer = e.Pointer;
            e.Pointer.Capture(this);

            // _drawing is already false again when the tool ended the gesture itself to open that
            // dialog, and a stroke that never happened is not one a demo should record.
            if (BeginStroke(sample, ctrl) && _drawing) StrokeBegan?.Invoke(sample, ctrl);
        }
    }

    /// <summary>
    /// Raised when a stroke starts from real pointer input, with the image-space coordinate and
    /// whether Ctrl was held. Deliberately *not* raised by <see cref="BeginStroke"/> itself, so a
    /// demo being replayed through that method cannot re-record itself. Same for the two below.
    /// </summary>
    public event Action<ToolPointerSample, bool>? StrokeBegan;

    public event Action<ToolPointerSample>? StrokeExtended;

    public event Action? StrokeEnded;

    /// <summary>
    /// Starts a tool gesture at an image-space point. Shared by the pointer handler and by demo
    /// playback, which is the reason it takes image coordinates rather than a control-space Point:
    /// a replay must land on the same pixels regardless of the window size or zoom it runs at.
    /// Returns false when there is nothing to draw on.
    /// </summary>
    public bool BeginStroke(double ix, double iy, bool ctrl)
        => BeginStroke(new ToolPointerSample(ix, iy), ctrl);

    public bool BeginStroke(ToolPointerSample sample, bool ctrl)
    {
        if (ActiveLayer is null || _composite is null) return false;
        if (_drawing) EndStroke();

        _drawing = true;
        Layer layer = ActiveLayer;
        _gestureTool = sample.IsEraser && PenEraserEnabled ? _penEraserTool : CurrentTool;

        _preStroke?.Dispose();
        _preStroke = layer.Surface.Clone();
        _preSelection = Selection is not null ? SelectionSnapshot.Capture(Selection) : null;

        {
            _toolCtx = new ToolContext
            {
                Layer = layer,
                PreStroke = _preStroke,
                PrimaryColor = BrushColor,
                SecondaryColor = SecondaryColor,
                BrushWidth = BrushWidth,
                BrushHardness = BrushHardness,
                Antialias = Antialias,
                FillTolerance = FillTolerance,
                GlobalFill = GlobalFill,
                FillShapes = FillShapes,
                CtrlHeld = ctrl,
                PressureResponse = PressureResponseFor(_gestureTool),
                PointerKind = sample.Kind,
                IsEraser = sample.IsEraser,
                DocumentVersion = _documentVersion,
                X = sample.X,
                Y = sample.Y,
                Pressure = sample.Kind == ToolPointerKind.Pen ? Math.Clamp(sample.Pressure, 0.01, 1) : 1,
                XTilt = sample.XTilt,
                YTilt = sample.YTilt,
                Twist = sample.Twist,
                PushHistory = () =>
                {
                    _pendingHistoryLayer = layer;
                    _pendingHistoryName = _gestureTool.Name;
                },
                Composite = () => { ClipToSelection(); RenderComposite(); InvalidateVisual(); },
                CompositeRect = (x, y, width, height) =>
                {
                    ClipToSelection(x, y, width, height);
                    RenderComposite(x, y, width, height);
                    InvalidateVisual();
                },
                SampleComposite = (x, y) =>
                    (uint)x < (uint)_composite.Width && (uint)y < (uint)_composite.Height
                        ? _composite[x, y] : ColorBgra.Transparent,
                SetPrimaryColor = c => { BrushColor = c; PrimaryColorPicked?.Invoke(c); },
                ViewScale = _zoom > 0 ? 1 / _zoom : 1,
                InvalidateOverlay = InvalidateVisual,
                Selection = Selection!,
                SelectionChanged = NotifySelectionChanged,
                RequestText = (x, y) => RequestFromTool(() => TextRequested?.Invoke(x, y)),
                RequestDynamicText = (x, y) => RequestFromTool(() => DynamicTextRequested?.Invoke(x, y)),
                CombineMode = SelectionCombineMode
            };

            _gestureTool.PointerDown(_toolCtx);
        }

        return true;
    }

    /// <summary>
    /// Runs a tool's "ask the host for input" callback once the pointer gesture that triggered it
    /// is over. Both callers put a modal window on screen, and a modal disables its owner the
    /// instant it shows: the matching pointer release is then dropped by the disabled window, so
    /// doing this inline left the canvas holding the pointer capture forever. Every later click
    /// anywhere in the main window - menu bar included - was routed back here and opened yet
    /// another dialog, which is how one stray click turned into a pile of unclosable windows.
    /// Ending the stroke and handing the capture back first, then deferring to the next dispatcher
    /// pass, lets the in-flight pointer event unwind before the dialog takes over.
    /// </summary>
    private void RequestFromTool(Action request)
    {
        EndStroke();
        _capturedPointer?.Capture(null);
        _capturedPointer = null;
        Dispatcher.UIThread.Post(request, DispatcherPriority.Input);
    }

    public void NotifyDynamicZonesChanged()
    {
        InvalidateVisual();
        DocumentChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Continues the in-flight gesture at an image-space point. No-op when none is.</summary>
    public void ExtendStroke(double ix, double iy)
        => ExtendStroke(new ToolPointerSample(ix, iy,
            Pressure: _toolCtx?.Pressure ?? 1,
            XTilt: _toolCtx?.XTilt ?? 0, YTilt: _toolCtx?.YTilt ?? 0,
            Twist: _toolCtx?.Twist ?? 0, Kind: _toolCtx?.PointerKind ?? ToolPointerKind.Mouse,
            IsEraser: _toolCtx?.IsEraser ?? false));

    public void ExtendStroke(ToolPointerSample sample)
    {
        if (!_drawing || _toolCtx is null) return;
        _toolCtx.X = sample.X;
        _toolCtx.Y = sample.Y;
        _toolCtx.Pressure = _toolCtx.PointerKind == ToolPointerKind.Pen
            ? Math.Clamp(sample.Pressure, 0.01, 1) : 1;
        _toolCtx.XTilt = sample.XTilt;
        _toolCtx.YTilt = sample.YTilt;
        _toolCtx.Twist = sample.Twist;
        _gestureTool?.PointerMove(_toolCtx);
    }

    /// <summary>Finishes the in-flight gesture and commits its undo step. No-op when none is.</summary>
    public void EndStroke()
    {
        if (!_drawing) return;
        FinishGesture();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (SuppressPointerInput) return;
        Point p = e.GetPosition(this);

        if (e.Pointer.Type == PointerType.Touch)
        {
            if (_pendingTouch is { } pending && pending.Id == e.Pointer.Id)
            {
                _pendingTouch = pending with { Last = p };
                Vector moved = p - pending.Start;
                if (Math.Sqrt(moved.X * moved.X + moved.Y * moved.Y) >= TouchDrawSlop
                    && e.Timestamp - pending.Time >= TouchDrawDelayMs)
                {
                    StartTouchStroke(e);
                    ExtendTouchStroke(e);
                }
                e.Handled = true;
            }
            else if (_touchStrokeId == e.Pointer.Id)
            {
                ExtendTouchStroke(e);
                e.Handled = true;
            }
            else if (_touches.ContainsKey(e.Pointer.Id))
            {
                UpdateTouch(e.Pointer.Id, p);
                e.Handled = true;
            }
            return;
        }

        if (CursorMoved is not null)
        {
            Point ip = ControlToImage(p);
            CursorMoved((int)Math.Floor(ip.X), (int)Math.Floor(ip.Y));
        }

        if (ShowsBrushCursor)
        {
            _cursorScreen = p;
            InvalidateVisual();
        }

        // Hover is only the pen's business today, and only while it isn't already mid-gesture -
        // a drag drives the tool through ExtendStroke below and would otherwise be told about the
        // same pointer twice.
        if (!_drawing && !_panning && CurrentTool is IHoverTool hoverTool)
        {
            Point hp = ControlToImage(p);
            if (hoverTool.PointerHover(hp.X, hp.Y, _zoom > 0 ? 1 / _zoom : 1)) InvalidateVisual();
        }

        if (_draggedGuide is not null)
        {
            MoveGuideDrag(p);
            return;
        }
        if (!_drawing && !_panning) UpdateGuideCursor(p);

        if (_panning)
        {
            _origin += p - _lastPointer;
            _lastPointer = p;
            InvalidateVisual();
            ViewChanged?.Invoke();
        }
        else if (_drawing && _toolCtx is not null)
        {
            var pt = e.GetCurrentPoint(this);
            Point img = SnapToGuide(ControlToImage(p));
            ToolPointerSample sample = PointerSample(pt, img);
            ExtendStroke(sample);
            StrokeExtended?.Invoke(sample);
        }
    }

    /// <summary>
    /// Turns the pre-stroke snapshot and the layer's current state into one undo step. Push
    /// ignores a null delta, so a gesture that ended up changing nothing leaves no step behind.
    /// </summary>
    private void CommitPendingHistory(string toolName)
    {
        HistoryMemento? pixels = null;
        if (_pendingHistoryLayer is { } layer && _preStroke is not null)
        {
            _pendingHistoryLayer = null;
            // A tool that resized the layer (none do today) would invalidate the tile comparison,
            // so fall back to the whole-surface snapshot rather than throwing.
            pixels = layer.Surface.Width != _preStroke.Width || layer.Surface.Height != _preStroke.Height
                ? LayerSurfaceMemento.FromSnapshot(layer, _preStroke.Clone(), _pendingHistoryName)
                : TileDeltaMemento.Create(layer, _preStroke, _pendingHistoryName);
        }

        // A select tool, the magic wand, the pen or a move of selected pixels also changes the
        // selection; that goes in the same step, so one undo puts back both pixels and outline.
        HistoryMemento? selection = _preSelection is { } before
            ? SelectionMemento.Create(pixels?.Name ?? toolName, before, () => Selection, NotifySelectionChanged)
            : null;
        _preSelection = null;
        History.Push(CompositeMemento.Combine(pixels?.Name ?? toolName, pixels, selection));
    }

    /// <summary>
    /// Runs a command that changes the selection (Select All, Invert, closing a pen path…) and
    /// records it as one undo step named <paramref name="name"/>.
    /// </summary>
    public void ChangeSelection(string name, Action change)
    {
        if (Selection is null) return;
        EndPointerGesture();
        var before = SelectionSnapshot.Capture(Selection);
        change();
        History.Push(SelectionMemento.Create(name, before, () => Selection, NotifySelectionChanged));
        NotifySelectionChanged();
    }

    /// <summary>
    /// Wraps up whatever gesture is in progress: the stroke's tool finalize + undo commit, or just
    /// clearing the pan flag. Shared by a normal release and an involuntary capture loss (see
    /// OnPointerCaptureLost), so neither path can leave _drawing/_preStroke stuck mid-stroke.
    /// </summary>
    private void FinishGesture()
    {
        if (_drawing)
        {
            if (_toolCtx is not null) _gestureTool?.PointerUp(_toolCtx);
            string toolName = _gestureTool?.Name ?? "Selection";
            _toolCtx = null;
            _gestureTool = null;
            CommitPendingHistory(toolName);
            _preStroke?.Dispose();
            _preStroke = null;
            _gestureBackdrop?.Dispose();
            _gestureBackdrop = null;
            NotifyLayersChanged();   // the stroke is final: let the layer thumbnails catch up
        }

        _panning = false;
        _drawing = false;
    }

    /// <summary>Finish drawing before a command changes its layer, document or undo history.</summary>
    private void EndPointerGesture()
    {
        bool wasDrawing = _drawing;
        FinishGesture();
        _capturedPointer?.Capture(null);
        _capturedPointer = null;
        if (wasDrawing) StrokeEnded?.Invoke();
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (SuppressPointerInput) return;
        if (e.Pointer.Type == PointerType.Touch)
        {
            if (_pendingTouch is { } pending && pending.Id == e.Pointer.Id)
            {
                // A tap: a dab for the brushes, a fill for the bucket, a pick for the picker.
                StartTouchStroke(e);
                ExtendTouchStroke(e);
            }
            if (_touchStrokeId == e.Pointer.Id)
            {
                _touchStrokeId = null;
                bool wasStroke = _drawing;
                FinishGesture();
                if (wasStroke) StrokeEnded?.Invoke();
                _capturedPointer = null;
            }
            _touches.Remove(e.Pointer.Id);
            e.Pointer.Capture(null);
            e.Handled = true;
            return;
        }
        if (_draggedGuide is not null)
        {
            EndGuideDrag(e.GetPosition(this));
            e.Pointer.Capture(null);
            _capturedPointer = null;
            return;
        }
        bool wasActive = _panning || _drawing;
        bool wasDrawing = _drawing;
        FinishGesture();
        if (wasDrawing) StrokeEnded?.Invoke();
        if (wasActive) e.Pointer.Capture(null);
        _capturedPointer = null;
    }

    /// <summary>
    /// Avalonia calls this when capture is lost involuntarily rather than via a normal release -
    /// alt-tab, the window losing focus, or another element stealing capture mid-drag. Without this,
    /// _drawing/_preStroke stayed set forever: the next press would dispose and silently replace
    /// _preStroke, dropping the in-progress stroke's history with no undo step recorded.
    /// </summary>
    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (SuppressPointerInput) return;   // a replay's gesture is not the pointer's to lose
        _pendingTouch = null;
        if (_touches.Count > 0)
        {
            _touches.Clear();
            return;
        }
        _touchStrokeId = null;
        FinishGuideDrag();   // leave a guide in flight where it last was
        bool wasDrawing = _drawing;
        _capturedPointer = null;
        FinishGesture();
        if (wasDrawing) StrokeEnded?.Invoke();
    }

    private void StartLongPressTimer(IPointer pointer)
    {
        _longPressPointer = pointer;
        if (_longPressTimer is null)
        {
            _longPressTimer = new DispatcherTimer { Interval = LongPressDelay };
            _longPressTimer.Tick += (_, _) => CompleteLongPress();
        }
        _longPressTimer.Stop();
        _longPressTimer.Start();
    }

    private void CompleteLongPress()
    {
        _longPressTimer?.Stop();
        var pointer = _longPressPointer;
        _longPressPointer = null;
        // Moved far enough to start a stroke, lifted, or joined by a second finger: any of
        // those already cleared or replaced the pending touch.
        if (pointer is null || _pendingTouch is not { } pending || pending.Id != pointer.Id) return;
        Vector moved = pending.Last - pending.Start;
        if (Math.Sqrt(moved.X * moved.X + moved.Y * moved.Y) >= TouchDrawSlop) return;
        _pendingTouch = null;
        pointer.Capture(null);
        LongPressed?.Invoke(pending.Start);
    }

    /// <summary>Turns the waiting finger into a stroke that starts where it first touched down.</summary>
    private void StartTouchStroke(PointerEventArgs e)
    {
        if (_pendingTouch is not { } pending) return;
        _pendingTouch = null;
        Point img = SnapToGuide(ControlToImage(pending.Start));
        var start = new ToolPointerSample(img.X, img.Y, Kind: ToolPointerKind.Touch);
        _capturedPointer = e.Pointer;
        if (BeginStroke(start, ctrl: false) && _drawing)
        {
            _touchStrokeId = pending.Id;
            StrokeBegan?.Invoke(start, false);
        }
    }

    private void ExtendTouchStroke(PointerEventArgs e)
    {
        if (_touchStrokeId != e.Pointer.Id || !_drawing) return;
        var pt = e.GetCurrentPoint(this);
        ToolPointerSample sample = PointerSample(pt, SnapToGuide(ControlToImage(pt.Position)));
        ExtendStroke(sample);
        StrokeExtended?.Invoke(sample);
    }

    private static ToolPointerSample PointerSample(PointerPoint point, Point image)
    {
        var kind = point.Pointer.Type switch
        {
            PointerType.Pen => ToolPointerKind.Pen,
            PointerType.Touch => ToolPointerKind.Touch,
            _ => ToolPointerKind.Mouse
        };
        var p = point.Properties;
        return new ToolPointerSample(image.X, image.Y,
            kind == ToolPointerKind.Pen ? p.Pressure : 1,
            p.XTilt, p.YTilt, p.Twist, kind, p.IsEraser || p.IsInverted);
    }

    private PressureMapping PressureResponseFor(ITool tool) => tool switch
    {
        PencilTool => PencilPressure,
        PaintbrushTool => PaintbrushPressure,
        EraserTool => EraserPressure,
        _ => PressureMapping.None
    };

    private void UpdateTouch(int id, Point current)
    {
        Point oldCentroid = TouchCentroid();
        double oldDistance = TouchDistance();
        _touches[id] = current;
        Point newCentroid = TouchCentroid();
        double newDistance = TouchDistance();

        _origin += newCentroid - oldCentroid;
        if (oldDistance > 1 && newDistance > 1)
            ZoomAround(newCentroid, newDistance / oldDistance);
        else
        {
            InvalidateVisual();
            ViewChanged?.Invoke();
        }
    }

    private Point TouchCentroid()
    {
        double x = 0, y = 0;
        foreach (Point p in _touches.Values) { x += p.X; y += p.Y; }
        return _touches.Count == 0 ? default : new Point(x / _touches.Count, y / _touches.Count);
    }

    private double TouchDistance()
    {
        if (_touches.Count < 2) return 0;
        using var e = _touches.Values.GetEnumerator();
        e.MoveNext(); Point a = e.Current;
        e.MoveNext(); Point b = e.Current;
        return Math.Sqrt((b.X - a.X) * (b.X - a.X) + (b.Y - a.Y) * (b.Y - a.Y));
    }
}
