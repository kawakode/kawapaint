using System;
using Avalonia;
using System.Collections.Generic;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using KawaPaint.Engine;
using KawaPaint.Engine.Text;
using SkiaSharp;

namespace KawaPaint.App;

public partial class MainView
{
    private TextBox? _textEditor;
    private Border? _textFrame;
    private Border? _textActions;
    private Layer? _textLayer;
    private Document? _textDocument;
    private Point _textPosition;
    private ColorBgra _textColor;
    private NumericUpDown? _inlineTextSize;
    private Image? _textPreview;
    private WriteableBitmap? _textPreviewBitmap;
    private Rect _textPreviewBounds;
    private Polyline? _textGuide;
    private Polyline? _textPathDraft;
    private IPointer? _textDragPointer;
    private Point _textDragStart;
    private Point _textDragPosition;

    private void InitializeTextEditing()
    {
        Canvas.ViewChanged += PositionTextEditor;
        TextEditingLayer.SizeChanged += (_, _) => PositionTextEditor();
        Canvas.DocumentChanged += (_, _) =>
        {
            if (_textEditor is not null &&
                (!ReferenceEquals(_textDocument, Canvas.Document) || !ReferenceEquals(_textLayer, Canvas.ActiveLayer)))
                FinishTextEditing(commit: false);
        };
        // Commit before an outside click changes tools, layers, selection, or opens a menu.
        AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (_textEditor is null || e.Source is not Visual source ||
                source == TextEditingLayer || TextEditingLayer.IsVisualAncestorOf(source)) return;
            // The Text options restyle the text being edited instead of finishing it.
            if (source == TextGroup || TextGroup.IsVisualAncestorOf(source)) return;
            FinishTextEditing();
        }, RoutingStrategies.Tunnel);
        DetachedFromVisualTree += (_, _) => FinishTextEditing(commit: false);
        InitializeTextOptions();
    }

    /// <summary>Lets a drag draw the path when the text follows one.</summary>
    private void AttachTextTool(TextTool tool)
    {
        tool.DrawsPath = () => _textStyle.Layout == TextLayout.Path && Canvas.ActiveLayer is not null && !IsPlayingDemo;
        tool.PathChanged = ShowTextPathDraft;
        tool.PathCompleted = points =>
        {
            ShowTextPathDraft(Array.Empty<Point>());
            double length = 0;
            for (int i = 1; i < points.Count; i++) length += Point.Distance(points[i - 1], points[i]);
            if (points.Count < 2 || length < 10)
            {
                StatusText.Text = TextPathHint;
                return;
            }
            var anchor = new Point(Math.Round(points[0].X), Math.Round(points[0].Y));
            var relative = points.Select(p => new SkiaSharp.SKPoint((float)(p.X - anchor.X), (float)(p.Y - anchor.Y))).ToList();
            Dispatcher.UIThread.Post(() =>
            {
                _textStyle.PathPoints = relative;
                BeginTextEditing(anchor);
            }, DispatcherPriority.Input);
        };
    }

    private void ShowTextPathDraft(IReadOnlyList<Point> points)
    {
        if (points.Count == 0)
        {
            if (_textPathDraft is not null) TextEditingLayer.Children.Remove(_textPathDraft);
            _textPathDraft = null;
            return;
        }
        if (_textPathDraft is null)
        {
            _textPathDraft = new Polyline { Stroke = Brushes.DodgerBlue, StrokeThickness = 2, IsHitTestVisible = false };
            TextEditingLayer.Children.Add(_textPathDraft);
        }
        _textPathDraft.Points = points.Select(ToScreen).ToList();
    }

    private Point ToScreen(Point image) => new(Canvas.Origin.X + image.X * Canvas.Zoom, Canvas.Origin.Y + image.Y * Canvas.Zoom);

    private void OnTextRequested(int x, int y)
    {
        // A click places plain or shaped text; a drawn path arrives through AttachTextTool.
        if (_textStyle.Layout == TextLayout.Path) _textStyle.PathPoints.Clear();
        BeginTextEditing(new Point(x, y));
    }

    private void BeginTextEditing(Point position)
    {
        if (Canvas.ActiveLayer is null || _textPromptOpen) return;
        if (IsPlayingDemo)
        {
            StatusText.Text = "Demo: skipped Text (the typed string isn't recorded)";
            return;
        }
        var pathPoints = _textStyle.PathPoints;
        FinishTextEditing();
        _textStyle.PathPoints = pathPoints;
        RecordSkipped("Text");
        _textLayer = Canvas.ActiveLayer;
        _textDocument = Canvas.Document;
        _textPosition = position;
        _textColor = Canvas.BrushColor;
        var editor = new TextBox
        {
            Name = "InlineTextInput",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            Background = Brushes.Transparent,
            CaretBrush = Brushes.DodgerBlue,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            MinWidth = 24,
            MinHeight = 0,
            VerticalContentAlignment = VerticalAlignment.Top
        };
        // Fluent supplies opaque backgrounds in its focus/hover states by default.
        foreach (string key in new[] { "TextControlBackground", "TextControlBackgroundFocused", "TextControlBackgroundPointerOver" })
            editor.Resources[key] = Brushes.Transparent;
        _textEditor = editor;
        _textFrame = new Border
        {
            BorderBrush = Brushes.DodgerBlue,
            BorderThickness = new Thickness(1),
            Child = editor
        };
        var move = new Border
        {
            Name = "TextMoveHandle", Child = Icons.Create("Move"),
            Width = 30, Height = 30, Padding = new Thickness(5),
            Background = Brushes.Transparent, Cursor = new Cursor(StandardCursorType.SizeAll)
        };
        Avalonia.Automation.AutomationProperties.SetName(move, "Move text");
        ToolTip.SetTip(move, "Drag to move text");
        move.PointerPressed += (_, e) =>
        {
            if (e.Pointer.Type == PointerType.Mouse && !e.GetCurrentPoint(move).Properties.IsLeftButtonPressed) return;
            _textDragStart = e.GetPosition(Canvas);
            _textDragPosition = _textPosition;
            _textDragPointer = e.Pointer;
            e.Pointer.Capture(move);
            e.Handled = true;
        };
        move.PointerMoved += (_, e) =>
        {
            if (_textDragPointer != e.Pointer) return;
            Vector delta = (e.GetPosition(Canvas) - _textDragStart) / Canvas.Zoom;
            _textPosition = new Point(Math.Round(_textDragPosition.X + delta.X), Math.Round(_textDragPosition.Y + delta.Y));
            PositionTextEditor();
            e.Handled = true;
        };
        move.PointerReleased += (_, e) =>
        {
            if (_textDragPointer != e.Pointer) return;
            _textDragPointer = null;
            e.Pointer.Capture(null);
            editor.Focus();
            e.Handled = true;
        };
        move.PointerCaptureLost += (_, _) => _textDragPointer = null;
        var size = new NumericUpDown
        {
            Name = "InlineTextSize", Minimum = 4, Maximum = 1000, Increment = 1,
            Value = (decimal)_textStyle.Size, Width = 54, Height = 30, MinHeight = 0, ShowButtonSpinner = false,
            Padding = new Thickness(4, 0)
        };
        Avalonia.Automation.AutomationProperties.SetName(size, "Text size");
        ToolTip.SetTip(size, "Text size in pixels");
        size.ValueChanged += (_, _) => UpdateTextStyle(s => s.Size = (float)(size.Value ?? 48));
        _inlineTextSize = size;
        var finalize = new Button
        {
            Name = "FinalizeTextButton", Content = "Finalize", Height = 30, MinHeight = 0,
            Padding = new Thickness(8, 2), FontSize = 12
        };
        ToolTip.SetTip(finalize, "Finalize text (Ctrl+Enter)");
        finalize.Click += (_, _) => FinishTextEditing();
        _textActions = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(38, 38, 38)),
            BorderBrush = Brushes.DodgerBlue, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(4), Padding = new Thickness(2),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 4,
                Children = { move, size, finalize }
            }
        };
        _textPreview = new Image { IsHitTestVisible = false, Stretch = Stretch.Fill };
        RenderOptions.SetBitmapInterpolationMode(_textPreview, BitmapInterpolationMode.None);
        _textGuide = new Polyline
        {
            Stroke = new SolidColorBrush(Color.FromArgb(170, 30, 144, 255)), StrokeThickness = 1,
            StrokeDashArray = new Avalonia.Collections.AvaloniaList<double> { 4, 3 }, IsHitTestVisible = false
        };
        TextEditingLayer.Children.Add(_textGuide);
        TextEditingLayer.Children.Add(_textPreview);
        TextEditingLayer.Children.Add(_textFrame);
        TextEditingLayer.Children.Add(_textActions);
        editor.TextChanged += (_, _) => PositionTextEditor();
        TextEditingLayer.AddHandler(KeyDownEvent, OnTextEditorKeyDown, RoutingStrategies.Tunnel);
        PositionTextEditor();
        Dispatcher.UIThread.Post(() =>
        {
            if (ReferenceEquals(_textEditor, editor)) editor.Focus();
        }, DispatcherPriority.Input);
        StatusText.Text = _textStyle.Layout == TextLayout.Normal
            ? "Type text · drag the handle to move · Ctrl+Enter to finalize · Esc to cancel"
            : "Type in the box · the canvas shows the result · drag the handle to move · Ctrl+Enter to finalize · Esc to cancel";
    }

    private void PositionTextEditor()
    {
        if (_textEditor is not { } editor || _textFrame is null || _textActions is null) return;
        double zoom = Canvas.Zoom;
        string text = editor.Text ?? "";
        var style = _textStyle;
        float ax = (float)_textPosition.X, ay = (float)_textPosition.Y;
        UpdateTextPreview(text, ax, ay);
        UpdateTextGuide(text, ax, ay);
        double left = Canvas.Origin.X + _textPosition.X * zoom;
        double top = Canvas.Origin.Y + _textPosition.Y * zoom;
        _textActions.Measure(Size.Infinity);
        Size actions = _textActions.DesiredSize;

        if (style.Layout == TextLayout.Normal)
        {
            // Typed straight onto the canvas: the box carries the caret and selection and its own
            // glyphs stay invisible, so what shows is the exact rendering underneath.
            using var font = FontLibrary.CreateFont(style);
            var metrics = font.Metrics;
            double lineHeight = metrics.Descent - metrics.Ascent + metrics.Leading;
            double width = 24 / zoom;
            string[] lines = StyledText.SplitLines(text);
            foreach (string line in lines)
                width = Math.Max(width, StyledText.LineWidth(line, style));
            editor.FontFamily = BundledFonts.ForUi(style.FontFamily ?? FontLibrary.DefaultFamilyName);
            editor.FontWeight = style.Bold ? FontWeight.Bold : FontWeight.Normal;
            editor.FontStyle = style.Italic ? FontStyle.Italic : FontStyle.Normal;
            editor.FontSize = style.Size * zoom;
            editor.LineHeight = lineHeight * zoom;
            editor.LetterSpacing = style.LetterSpacing * zoom;
            editor.TextAlignment = style.Align switch
            {
                TextAlign.Center => TextAlignment.Center,
                TextAlign.Right => TextAlignment.Right,
                _ => TextAlignment.Left
            };
            editor.Foreground = Brushes.Transparent;
            editor.Background = Brushes.Transparent;
            editor.Width = width * zoom + 4;
            editor.Height = lineHeight * lines.Length * zoom + 2;
            _textFrame.BorderBrush = Brushes.DodgerBlue;
            Avalonia.Controls.Canvas.SetLeft(_textFrame, left - 1);
            Avalonia.Controls.Canvas.SetTop(_textFrame, top - 1);
            Avalonia.Controls.Canvas.SetLeft(_textActions, Math.Clamp(left, 0, Math.Max(0, TextEditingLayer.Bounds.Width - actions.Width)));
            double actionsTop = top - actions.Height - 5;
            if (actionsTop < 0) actionsTop = top + editor.Height + 5;
            Avalonia.Controls.Canvas.SetTop(_textActions, Math.Clamp(actionsTop, 0, Math.Max(0, TextEditingLayer.Bounds.Height - actions.Height)));
            return;
        }

        // Shaped text can't be typed in place: a small input box rides along with the action bar,
        // and the canvas shows the shaped result.
        editor.FontFamily = FontFamily.Default;
        editor.FontWeight = FontWeight.Normal;
        editor.FontStyle = FontStyle.Normal;
        editor.FontSize = 14;
        editor.LineHeight = double.NaN;
        editor.LetterSpacing = 0;
        editor.TextAlignment = TextAlignment.Left;
        editor.Foreground = Brushes.White;
        editor.Background = new SolidColorBrush(Color.FromArgb(230, 32, 32, 32));
        int lineCount = StyledText.SplitLines(text).Length;
        editor.Width = 220;
        editor.Height = Math.Min(6, lineCount) * 19 + 8;
        _textFrame.BorderBrush = Brushes.DodgerBlue;
        // Above the shaped text (or the anchor, while it is still empty), clamped into view.
        Rect shape = _textPreviewBounds.Width > 0 ? _textPreviewBounds : new Rect(left, top, 0, 0);
        double rowTop = Math.Min(top, shape.Top) - actions.Height - 5;
        double rowHeight = Math.Max(actions.Height, editor.Height + 2);
        if (rowTop < 0) rowTop = Math.Max(top, shape.Bottom) + 5;
        rowTop = Math.Clamp(rowTop, 0, Math.Max(0, TextEditingLayer.Bounds.Height - rowHeight));
        double rowLeft = Math.Clamp(Math.Min(left, shape.Left), 0,
            Math.Max(0, TextEditingLayer.Bounds.Width - actions.Width - editor.Width - 8));
        Avalonia.Controls.Canvas.SetLeft(_textActions, rowLeft);
        Avalonia.Controls.Canvas.SetTop(_textActions, rowTop);
        Avalonia.Controls.Canvas.SetLeft(_textFrame, rowLeft + actions.Width + 4);
        Avalonia.Controls.Canvas.SetTop(_textFrame, rowTop);
    }

    /// <summary>Rasterizes the text exactly as Finalize will, into an overlay at canvas scale.</summary>
    private void UpdateTextPreview(string text, float x, float y)
    {
        if (_textPreview is null) return;
        var doc = Canvas.Document;
        var bounds = string.IsNullOrEmpty(text) ? SkiaSharp.SKRect.Empty : StyledText.Measure(text, x, y, _textStyle);
        // Only the part over the image can ever show.
        var clip = SkiaSharp.SKRectI.Intersect(SkiaSharp.SKRectI.Round(SkiaSharp.SKRect.Create(MathF.Floor(bounds.Left), MathF.Floor(bounds.Top), MathF.Ceiling(bounds.Right) - MathF.Floor(bounds.Left), MathF.Ceiling(bounds.Bottom) - MathF.Floor(bounds.Top))), new SkiaSharp.SKRectI(0, 0, doc?.Width ?? 0, doc?.Height ?? 0));
        double zoom = Canvas.Zoom;
        if (bounds.IsEmpty || clip.IsEmpty || clip.Width <= 0 || clip.Height <= 0)
        {
            _textPreview.IsVisible = false;
            _textPreviewBounds = bounds.IsEmpty ? default
                : new Rect(Canvas.Origin.X + bounds.Left * zoom, Canvas.Origin.Y + bounds.Top * zoom, bounds.Width * zoom, bounds.Height * zoom);
            return;
        }
        if (_textPreviewBitmap is null || _textPreviewBitmap.PixelSize.Width != clip.Width || _textPreviewBitmap.PixelSize.Height != clip.Height)
        {
            _textPreviewBitmap?.Dispose();
            _textPreviewBitmap = new WriteableBitmap(new PixelSize(clip.Width, clip.Height), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Premul);
        }
        using (var buffer = _textPreviewBitmap.Lock())
        {
            var info = new SkiaSharp.SKImageInfo(clip.Width, clip.Height, SkiaSharp.SKColorType.Bgra8888, SkiaSharp.SKAlphaType.Premul);
            using var bitmap = new SkiaSharp.SKBitmap();
            bitmap.InstallPixels(info, buffer.Address, buffer.RowBytes);
            using var canvas = new SkiaSharp.SKCanvas(bitmap);
            canvas.Clear(SkiaSharp.SKColors.Transparent);
            canvas.Translate(-clip.Left, -clip.Top);
            StyledText.Render(canvas, text, x, y, _textStyle,
                new SkiaSharp.SKColor(_textColor.R, _textColor.G, _textColor.B, _textColor.A));
        }
        _textPreview.Source = null;   // the same bitmap, redrawn: make the Image pick it up again
        _textPreview.Source = _textPreviewBitmap;
        _textPreview.IsVisible = true;
        _textPreview.Width = clip.Width * zoom;
        _textPreview.Height = clip.Height * zoom;
        Avalonia.Controls.Canvas.SetLeft(_textPreview, Canvas.Origin.X + clip.Left * zoom);
        Avalonia.Controls.Canvas.SetTop(_textPreview, Canvas.Origin.Y + clip.Top * zoom);
        _textPreviewBounds = new Rect(Canvas.Origin.X + bounds.Left * zoom, Canvas.Origin.Y + bounds.Top * zoom, bounds.Width * zoom, bounds.Height * zoom);
    }

    /// <summary>A dashed line along the curve the text follows (circle, wave, drawn path...).</summary>
    private void UpdateTextGuide(string text, float x, float y)
    {
        if (_textGuide is null) return;
        using var guide = StyledText.GuidePath(text, x, y, _textStyle);
        if (guide is null || guide.IsEmpty)
        {
            _textGuide.IsVisible = false;
            return;
        }
        using var measure = new SkiaSharp.SKPathMeasure(guide, false);
        float length = measure.Length;
        double zoom = Canvas.Zoom;
        float step = (float)Math.Max(1, 4 / zoom);
        var points = new List<Point>();
        for (float d = 0; d <= length && points.Count < 20000; d += step)
            if (measure.GetPosition(d, out var p)) points.Add(ToScreen(new Point(p.X, p.Y)));
        if (measure.GetPosition(length, out var end)) points.Add(ToScreen(new Point(end.X, end.Y)));
        _textGuide.Points = points;
        _textGuide.IsVisible = true;
    }

    private void OnTextEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (_textEditor is null) return;
        if (e.Key == Key.Escape)
        {
            FinishTextEditing(commit: false);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Meta)) != 0)
        {
            FinishTextEditing();
            e.Handled = true;
        }
    }

    private void FinishTextEditing(bool commit = true)
    {
        if (_textEditor is not { } editor) return;
        string text = editor.Text ?? "";
        var layer = _textLayer;
        bool validTarget = ReferenceEquals(_textDocument, Canvas.Document) && ReferenceEquals(layer, Canvas.ActiveLayer);
        _textEditor = null;
        _textFrame = null;
        _textActions = null;
        _inlineTextSize = null;
        _textPreview = null;
        _textPreviewBitmap?.Dispose();
        _textPreviewBitmap = null;
        _textPreviewBounds = default;
        _textGuide = null;
        _textPathDraft = null;
        _textLayer = null;
        _textDocument = null;
        var pointer = _textDragPointer;
        _textDragPointer = null;
        pointer?.Capture(null);
        TextEditingLayer.RemoveHandler(KeyDownEvent, OnTextEditorKeyDown);
        TextEditingLayer.Children.Clear();
        if (commit && validTarget && layer is not null && !string.IsNullOrEmpty(text))
        {
            var snapshot = layer.Surface.Clone();
            int x = (int)_textPosition.X, y = (int)_textPosition.Y;
            var style = _textStyle.Clone();
            StyledText.Draw(layer.Surface, text, x, y, style, _textColor);
            if (Canvas.Selection is { IsActive: true }) Canvas.Selection.Clip(layer.Surface, snapshot);
            Canvas.History.Push(TileDeltaMemento.Consume(layer, snapshot, "Text"));
            Canvas.RenderComposite();
            Canvas.InvalidateVisual();
            Canvas.NotifyLayersChanged();
            _scriptRecorder.NoteAction("text.draw", new double[] { x, y, style.Size, _textColor.Bgra }, new[] { text, style.Serialize() });
            StatusText.Text = "Added text";
        }
        else StatusText.Text = "Text cancelled";
        Canvas.Focus();
    }
}
