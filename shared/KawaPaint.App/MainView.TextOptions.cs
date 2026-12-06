using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using KawaPaint.Engine.Text;

namespace KawaPaint.App;

/// <summary>The Text tool's options-bar group: font, size, rendering and artistic layout.</summary>
public partial class MainView
{
    private const string TextPathHint = "Text on a path: drag on the canvas to draw the path, then type";

    private TextStyle _textStyle = new();
    private bool _syncingTextOptions;
    private ComboBox? _textFontBox;
    private NumericUpDown? _textSizeBox;
    private ToggleButton? _textBoldButton, _textItalicButton;
    private CheckBox? _textAntialiasCheck;
    private ComboBox? _textAlignBox, _textLayoutBox;
    private NumericUpDown? _textSpacingBox, _textJitterBox;
    private StackPanel? _textLayoutParams;

    /// <summary>One entry of the font list. Family null is the platform default.</summary>
    private sealed record FontChoice(string? Family, bool Bundled)
    {
        public override string ToString() => Family ?? "Default";
    }

    private static readonly (TextLayout Layout, string Label)[] TextLayouts =
    {
        (TextLayout.Normal, "Normal"), (TextLayout.Arc, "Arc"), (TextLayout.Circle, "Circle"),
        (TextLayout.Wave, "Wave"), (TextLayout.Spiral, "Spiral"), (TextLayout.Shape, "Shape"),
        (TextLayout.Path, "Drawn path")
    };

    private void InitializeTextOptions()
    {
        _textStyle = TextStyle.Parse(_settings.Settings.Drawing.TextStyle);
        _textStyle.PathPoints.Clear();
        if (_textStyle.FontFamily is { } saved && !FontLibrary.IsBundled(saved)
            && !FontLibrary.SystemFamilies.Contains(saved, StringComparer.OrdinalIgnoreCase))
            _textStyle.FontFamily = null;   // e.g. a system font this machine (or the browser) lacks

        var fonts = new List<FontChoice> { new(null, false) };
        fonts.AddRange(FontLibrary.BundledFamilies.Select(f => new FontChoice(f, true)));
        fonts.AddRange(FontLibrary.SystemFamilies
            .Where(f => !FontLibrary.IsBundled(f))
            .Select(f => new FontChoice(f, false)));
        _textFontBox = new ComboBox
        {
            Name = "TextFontBox", Width = 190, VerticalAlignment = VerticalAlignment.Center,
            ItemsSource = fonts,
            MaxDropDownHeight = 420,
            ItemTemplate = new FuncDataTemplate<FontChoice>((choice, _) =>
            {
                if (choice is null) return new TextBlock();
                var panel = new DockPanel();
                if (choice.Bundled)
                {
                    var tag = new TextBlock
                    {
                        Text = "KawaPaint", FontSize = 10, Foreground = Brushes.Gray,
                        VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0)
                    };
                    DockPanel.SetDock(tag, Dock.Right);
                    panel.Children.Add(tag);
                }
                panel.Children.Add(new TextBlock
                {
                    Text = choice.ToString(), FontSize = 15,
                    FontFamily = BundledFonts.ForUi(choice.Family),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center
                });
                return panel;
            }, supportsRecycling: false)
        };
        ToolTip.SetTip(_textFontBox, "Font - the ones marked KawaPaint ship with the app and work everywhere, the browser included");
        _textFontBox.SelectedItem = fonts.FirstOrDefault(f => string.Equals(f.Family, _textStyle.FontFamily, StringComparison.OrdinalIgnoreCase)) ?? fonts[0];
        _textFontBox.SelectionChanged += (_, _) =>
        {
            if (_textFontBox.SelectedItem is FontChoice choice) UpdateTextStyle(s => s.FontFamily = choice.Family);
        };

        _textSizeBox = new NumericUpDown
        {
            Name = "TextSizeBox", Minimum = 4, Maximum = 1000, Increment = 2, FormatString = "0",
            Value = (decimal)_textStyle.Size, Width = 62, ShowButtonSpinner = false, VerticalAlignment = VerticalAlignment.Center
        };
        ToolTip.SetTip(_textSizeBox, "Text size in pixels");
        _textSizeBox.ValueChanged += (_, _) => UpdateTextStyle(s => s.Size = (float)(_textSizeBox.Value ?? 48));
        AddWheelNudge(_textSizeBox);

        _textBoldButton = new ToggleButton { Content = new TextBlock { Text = "B", FontWeight = FontWeight.Bold }, IsChecked = _textStyle.Bold, Width = 30 };
        ToolTip.SetTip(_textBoldButton, "Bold (synthesized when the font has no bold)");
        _textBoldButton.IsCheckedChanged += (_, _) => UpdateTextStyle(s => s.Bold = _textBoldButton.IsChecked == true);
        _textItalicButton = new ToggleButton { Content = new TextBlock { Text = "I", FontStyle = FontStyle.Italic }, IsChecked = _textStyle.Italic, Width = 30 };
        ToolTip.SetTip(_textItalicButton, "Italic (slanted when the font has no italic)");
        _textItalicButton.IsCheckedChanged += (_, _) => UpdateTextStyle(s => s.Italic = _textItalicButton.IsChecked == true);
        _textAntialiasCheck = new CheckBox { Name = "TextAntialiasCheck", Content = "AA", IsChecked = _textStyle.Antialias, VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(_textAntialiasCheck, "Antialiased (smooth) letters; off gives hard pixel edges, e.g. for pixel art");
        _textAntialiasCheck.IsCheckedChanged += (_, _) => UpdateTextStyle(s => s.Antialias = _textAntialiasCheck.IsChecked == true);

        _textAlignBox = new ComboBox
        {
            Width = 92, VerticalAlignment = VerticalAlignment.Center,
            ItemsSource = new[] { "Left", "Center", "Right" }, SelectedIndex = (int)_textStyle.Align
        };
        ToolTip.SetTip(_textAlignBox, "Alignment of the lines (around the start point on a circle or shape)");
        _textAlignBox.SelectionChanged += (_, _) => UpdateTextStyle(s => s.Align = (TextAlign)Math.Max(0, _textAlignBox.SelectedIndex));

        _textSpacingBox = Number("Letter spacing in pixels", -50, 500, 1, _textStyle.LetterSpacing,
            v => UpdateTextStyle(s => s.LetterSpacing = v), "TextSpacingBox");
        _textJitterBox = Number("Fantasy: random tilt, bounce and size per letter (0-100)", 0, 100, 5, _textStyle.Jitter,
            v => UpdateTextStyle(s => { s.Jitter = v; if (v > 0 && s.Seed == 0) s.Seed = 1; }), "TextJitterBox");
        var reroll = new Button { Content = "Shuffle", Padding = new Thickness(6, 0), VerticalAlignment = VerticalAlignment.Center };
        ToolTip.SetTip(reroll, "New random fantasy");
        reroll.Click += (_, _) => UpdateTextStyle(s => s.Seed = Random.Shared.Next(1, int.MaxValue));

        _textLayoutBox = new ComboBox
        {
            Name = "TextLayoutBox", Width = 120, VerticalAlignment = VerticalAlignment.Center,
            ItemsSource = TextLayouts.Select(l => l.Label).ToArray(),
            SelectedIndex = Array.FindIndex(TextLayouts, l => l.Layout == _textStyle.Layout)
        };
        ToolTip.SetTip(_textLayoutBox, "Artistic layout: bend the text into an arc, around a circle or a shape, along a wave, a spiral or a path you draw");
        _textLayoutBox.SelectionChanged += (_, _) =>
        {
            if (_textLayoutBox.SelectedIndex < 0) return;
            var layout = TextLayouts[_textLayoutBox.SelectedIndex].Layout;
            UpdateTextStyle(s =>
            {
                // Centred reads best on a curve; left stays the default for plain lines.
                if (s.Layout == TextLayout.Normal && layout != TextLayout.Normal && s.Align == TextAlign.Left)
                    s.Align = TextAlign.Center;
                s.Layout = layout;
            });
            if (_textAlignBox is not null) SyncTextOptions(() => _textAlignBox.SelectedIndex = (int)_textStyle.Align);
            BuildTextLayoutParams();
            if (layout == TextLayout.Path) StatusText.Text = TextPathHint;
        };
        _textLayoutParams = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        BuildTextLayoutParams();

        StackPanel Group(params Control[] children)
        {
            var g = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, Margin = new Thickness(0, 2, 12, 2) };
            foreach (var c in children) g.Children.Add(c);
            return g;
        }
        TextGroup.Children.Add(Group(Caption("Font:"), _textFontBox, _textSizeBox, _textBoldButton, _textItalicButton, _textAntialiasCheck));
        TextGroup.Children.Add(Group(_textAlignBox, Caption("Spacing:"), _textSpacingBox, Caption("Fantasy:"), _textJitterBox, reroll));
        TextGroup.Children.Add(Group(Caption("Layout:"), _textLayoutBox, _textLayoutParams));
        // Ctrl+Enter and Esc still finish the text while a Text option has the keyboard.
        TextGroup.AddHandler(KeyDownEvent, OnTextEditorKeyDown, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    private static TextBlock Caption(string text) => new()
    {
        Text = text, Foreground = new SolidColorBrush(Color.FromRgb(0xC0, 0xC0, 0xC0)), VerticalAlignment = VerticalAlignment.Center
    };

    private NumericUpDown Number(string tip, double min, double max, double step, double value, Action<float> changed, string? name = null)
    {
        var box = new NumericUpDown
        {
            Minimum = (decimal)min, Maximum = (decimal)max, Increment = (decimal)step, FormatString = "0",
            Value = (decimal)Math.Clamp(value, min, max), Width = 62, ShowButtonSpinner = false,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (name is not null) box.Name = name;
        ToolTip.SetTip(box, tip + " - scroll or use the arrow keys to adjust");
        box.ValueChanged += (_, _) => changed((float)(box.Value ?? (decimal)min));
        AddWheelNudge(box);
        return box;
    }

    /// <summary>The wheel steps the value even with the spinner buttons hidden (they don't fit the bar).</summary>
    private static void AddWheelNudge(NumericUpDown box)
    {
        box.AddHandler(PointerWheelChangedEvent, (_, e) =>
        {
            if (e.Delta.Y == 0) return;
            decimal next = (box.Value ?? 0) + (e.Delta.Y > 0 ? box.Increment : -box.Increment);
            box.Value = Math.Clamp(next, box.Minimum, box.Maximum);
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    /// <summary>Shows the settings the current layout uses.</summary>
    private void BuildTextLayoutParams()
    {
        if (_textLayoutParams is null) return;
        var p = _textLayoutParams.Children;
        p.Clear();
        var s = _textStyle;
        CheckBox Check(string label, string tip, bool value, Action<bool> changed)
        {
            var box = new CheckBox { Content = label, IsChecked = value, VerticalAlignment = VerticalAlignment.Center };
            ToolTip.SetTip(box, tip);
            box.IsCheckedChanged += (_, _) => changed(box.IsChecked == true);
            return box;
        }
        void Upright() => p.Add(Check("Upright", "Keep every letter vertical instead of turning it with the curve", s.Upright,
            v => UpdateTextStyle(t => t.Upright = v)));
        void Fit() => p.Add(Check("Fit", "Spread the letters evenly over the whole path", s.FitToPath,
            v => UpdateTextStyle(t => t.FitToPath = v)));

        switch (s.Layout)
        {
            case TextLayout.Arc:
                p.Add(Caption("Bend %:"));
                p.Add(Number("How far the line bends: positive arches up, negative curves down", -100, 100, 5, s.Bend,
                    v => UpdateTextStyle(t => t.Bend = v), "TextBendBox"));
                Upright();
                break;
            case TextLayout.Circle:
                p.Add(Caption("Radius:"));
                p.Add(Number("Circle radius in pixels (centred where you clicked)", 5, 5000, 5, s.Radius, v => UpdateTextStyle(t => t.Radius = v), "TextRadiusBox"));
                p.Add(Caption("Angle:"));
                p.Add(Number("Where the text sits on the circle, in degrees: -90 top, 0 right, 90 bottom", -360, 360, 15, s.StartAngle,
                    v => UpdateTextStyle(t => t.StartAngle = v), "TextAngleBox"));
                p.Add(Check("Inside", "Run counter-clockwise with the letters inside the circle - reads upright at the bottom", s.Inside, v =>
                {
                    UpdateTextStyle(t =>
                    {
                        t.Inside = v;
                        // The natural spot flips with the direction: top outside, bottom inside.
                        if (v && t.StartAngle == -90) t.StartAngle = 90;
                        else if (!v && t.StartAngle == 90) t.StartAngle = -90;
                    });
                    BuildTextLayoutParams();
                }));
                Fit();
                Upright();
                break;
            case TextLayout.Wave:
                p.Add(Caption("Height:"));
                p.Add(Number("Wave height (amplitude) in pixels", -1000, 1000, 2, s.Amplitude, v => UpdateTextStyle(t => t.Amplitude = v), "TextAmplitudeBox"));
                p.Add(Caption("Length:"));
                p.Add(Number("Wavelength in pixels", 10, 5000, 10, s.Wavelength, v => UpdateTextStyle(t => t.Wavelength = v), "TextWavelengthBox"));
                Upright();
                break;
            case TextLayout.Spiral:
                p.Add(Caption("Radius:"));
                p.Add(Number("Starting radius in pixels (centred where you clicked)", 1, 5000, 5, s.Radius, v => UpdateTextStyle(t => t.Radius = v)));
                p.Add(Caption("Step:"));
                p.Add(Number("How much the spiral widens per turn, in pixels", 2, 2000, 2, s.Pitch, v => UpdateTextStyle(t => t.Pitch = v)));
                p.Add(Caption("Angle:"));
                p.Add(Number("Starting angle in degrees", -360, 360, 15, s.StartAngle, v => UpdateTextStyle(t => t.StartAngle = v)));
                p.Add(Check("Reverse", "Turn counter-clockwise", s.Inside, v => UpdateTextStyle(t => t.Inside = v)));
                break;
            case TextLayout.Shape:
            {
                var shape = new ComboBox
                {
                    Width = 104, VerticalAlignment = VerticalAlignment.Center,
                    ItemsSource = Enum.GetNames<TextShape>(), SelectedIndex = (int)s.Shape
                };
                ToolTip.SetTip(shape, "The outline the text runs around");
                shape.SelectionChanged += (_, _) => UpdateTextStyle(t => t.Shape = (TextShape)Math.Max(0, shape.SelectedIndex));
                p.Add(shape);
                p.Add(Caption("Size:"));
                p.Add(Number("Half the shape's height, in pixels (centred where you clicked)", 5, 5000, 5, s.Radius, v => UpdateTextStyle(t => t.Radius = v)));
                p.Add(Caption("Width %:"));
                p.Add(Number("Shape width relative to its height", 10, 1000, 10, s.Aspect, v => UpdateTextStyle(t => t.Aspect = v)));
                p.Add(Caption("Angle:"));
                p.Add(Number("Where the text starts on the outline, in degrees: -90 top", -360, 360, 15, s.StartAngle, v => UpdateTextStyle(t => t.StartAngle = v)));
                p.Add(Check("Inside", "Run counter-clockwise with the letters inside the outline", s.Inside, v => UpdateTextStyle(t => t.Inside = v)));
                Fit();
                Upright();
                break;
            }
            case TextLayout.Path:
                p.Add(Caption("Drag on the canvas to draw the path"));
                Fit();
                Upright();
                break;
        }
    }

    /// <summary>Changes the style, refreshes a text being edited and remembers it for next time.</summary>
    private void UpdateTextStyle(Action<TextStyle> change)
    {
        if (_syncingTextOptions) return;
        change(_textStyle);
        if (_textSizeBox is not null && (float)(_textSizeBox.Value ?? 0) != _textStyle.Size)
            SyncTextOptions(() => _textSizeBox.Value = (decimal)_textStyle.Size);
        if (_inlineTextSize is not null && (float)(_inlineTextSize.Value ?? 0) != _textStyle.Size)
            SyncTextOptions(() => _inlineTextSize.Value = (decimal)_textStyle.Size);
        PositionTextEditor();
        var saved = _textStyle.Clone();
        saved.PathPoints.Clear();
        _settings.Settings.Drawing.TextStyle = saved.Serialize();
        _settings.SaveDeferred();
    }

    private void SyncTextOptions(Action action)
    {
        bool was = _syncingTextOptions;
        _syncingTextOptions = true;
        try { action(); }
        finally { _syncingTextOptions = was; }
    }
}
