// KawaPaint - lays out and rasterizes text with a TextStyle. Plain left/centre/right lines go
// through Skia's DrawText; everything else (letter spacing, jitter, and the artistic layouts) is
// placed glyph by glyph along a guide curve and filled as one path, so antialiasing on or off
// applies the same way to every layout.
//
// Anchors: Normal, Arc and Wave put the top-left of the text at (x, y), like plain text; Circle,
// Spiral and Shape are centred on it; Path starts at it.

using SkiaSharp;

namespace KawaPaint.Engine.Text;

public static class StyledText
{
    /// <summary>Draws the text onto a surface, top-left/centre at (x, y) per the layout.</summary>
    public static void Draw(Surface s, string text, float x, float y, TextStyle style, ColorBgra color)
    {
        if (string.IsNullOrEmpty(text)) return;
        using var bitmap = s.WrapSKBitmap();
        using var canvas = new SKCanvas(bitmap);
        Render(canvas, text, x, y, style, new SKColor(color.R, color.G, color.B, color.A));
    }

    public static void Render(SKCanvas canvas, string text, float x, float y, TextStyle style, SKColor color)
    {
        if (string.IsNullOrEmpty(text)) return;
        using var font = FontLibrary.CreateFont(style);
        using var fonts = new FallbackFonts(font);
        using var paint = new SKPaint { Color = color, IsAntialias = style.Antialias };
        string[] lines = SplitLines(text);
        if (style.IsPlain)
        {
            var m = font.Metrics;
            float lineHeight = m.Descent - m.Ascent + m.Leading;
            var shaped = lines.Select(fonts.Shape).ToList();
            float block = shaped.Max(r => r.Sum(run => run.Width));
            float baseline = y - m.Ascent;
            foreach (var runs in shaped)
            {
                float rx = x + AlignOffset(style.Align, block, runs.Sum(run => run.Width));
                foreach (var run in runs)
                {
                    canvas.DrawText(run.Text, rx, baseline, SKTextAlign.Left, run.Font, paint);
                    rx += run.Width;
                }
                baseline += lineHeight;
            }
            return;
        }
        using var path = BuildPath(lines, x, y, style, font, fonts);
        canvas.DrawPath(path, paint);
    }

    /// <summary>One stretch of a line drawn with a single font: the style's, or a fallback for
    /// characters it lacks (symbols, other scripts).</summary>
    private sealed record Run(SKFont Font, string Text, ushort[] Glyphs, float[] Widths)
    {
        public float Width => Widths.Sum();
    }

    /// <summary>Splits lines into runs, borrowing glyphs the style's font doesn't have.</summary>
    private sealed class FallbackFonts : IDisposable
    {
        private readonly SKFont _primary;
        private readonly Dictionary<SKTypeface, SKFont> _fonts = new();

        public FallbackFonts(SKFont primary) => _primary = primary;

        public List<Run> Shape(string line)
        {
            var runs = new List<Run>();
            var text = new System.Text.StringBuilder();
            SKFont? current = null;
            void Flush()
            {
                if (current is null || text.Length == 0) return;
                string t = text.ToString();
                ushort[] glyphs = current.GetGlyphs(t);
                runs.Add(new Run(current, t, glyphs, current.GetGlyphWidths(glyphs)));
                text.Clear();
            }
            foreach (var rune in line.EnumerateRunes())
            {
                SKFont f = _primary;
                if (_primary.GetGlyph(rune.Value) == 0 && !System.Text.Rune.IsWhiteSpace(rune) && !System.Text.Rune.IsControl(rune)
                    && FontLibrary.FallbackFor(rune.Value, _primary.Typeface) is { } face)
                {
                    if (!_fonts.TryGetValue(face, out var borrowed))
                    {
                        borrowed = new SKFont(face, _primary.Size, _primary.ScaleX, _primary.SkewX)
                        {
                            Edging = _primary.Edging, Hinting = _primary.Hinting, Embolden = _primary.Embolden
                        };
                        _fonts[face] = borrowed;
                    }
                    f = borrowed;
                }
                if (!ReferenceEquals(f, current)) Flush();
                current = f;
                text.Append(rune.ToString());
            }
            Flush();
            return runs;
        }

        public void Dispose()
        {
            foreach (var f in _fonts.Values) f.Dispose();
        }
    }

    /// <summary>
    /// Image-space bounds of the inked text (empty rect for empty text), padded by a pixel or two
    /// for antialiasing. The anchor itself is not included.
    /// </summary>
    public static SKRect Measure(string text, float x, float y, TextStyle style)
    {
        if (string.IsNullOrEmpty(text)) return SKRect.Empty;
        using var font = FontLibrary.CreateFont(style);
        using var fonts = new FallbackFonts(font);
        string[] lines = SplitLines(text);
        SKRect r;
        if (style.IsPlain)
        {
            var m = font.Metrics;
            float lineHeight = m.Descent - m.Ascent + m.Leading;
            float block = lines.Max(l => fonts.Shape(l).Sum(run => run.Width));
            r = new SKRect(x, y, x + block, y + lineHeight * lines.Length);
            // Italics and swashes overhang their advance.
            using var outline = BuildPath(lines, x, y, style, font, fonts);
            if (!outline.IsEmpty) r.Union(outline.Bounds);
        }
        else
        {
            using var path = BuildPath(lines, x, y, style, font, fonts);
            r = path.IsEmpty ? SKRect.Empty : path.Bounds;
        }
        if (r.IsEmpty) return r;
        r.Inflate(2, 2);
        return r;
    }

    /// <summary>The curve the text follows, for drawing a guide while editing; null for plain lines.</summary>
    public static SKPath? GuidePath(string text, float x, float y, TextStyle style)
    {
        if (style.Layout == TextLayout.Normal) return null;
        using var font = FontLibrary.CreateFont(style);
        using var fonts = new FallbackFonts(font);
        string[] lines = SplitLines(string.IsNullOrEmpty(text) ? " " : text);
        float width = Math.Max(lines.Max(l => LineWidth(fonts.Shape(l), style)), font.Size * 3);
        return BuildGuide(x, y, style, font, width, out _);
    }

    public static string[] SplitLines(string text) => text.Replace("\r", "").Split('\n');

    private static float AlignOffset(TextAlign align, float block, float width) => align switch
    {
        TextAlign.Center => (block - width) / 2,
        TextAlign.Right => block - width,
        _ => 0
    };

    private static float LineWidth(List<Run> runs, TextStyle style)
    {
        int count = runs.Sum(r => r.Glyphs.Length);
        return runs.Sum(r => r.Width) + style.LetterSpacing * Math.Max(0, count - 1);
    }

    /// <summary>Width of one line as it will be drawn, letter spacing and fallback fonts included.</summary>
    public static float LineWidth(string line, TextStyle style)
    {
        if (line.Length == 0) return 0;
        using var font = FontLibrary.CreateFont(style);
        using var fonts = new FallbackFonts(font);
        return LineWidth(fonts.Shape(line), style);
    }

    private static SKPath BuildPath(string[] lines, float x, float y, TextStyle style, SKFont font, FallbackFonts fonts)
    {
        var result = new SKPath();
        var m = font.Metrics;
        float lineHeight = m.Descent - m.Ascent + m.Leading;
        var shapedLines = lines.Select(fonts.Shape).ToList();
        float block = shapedLines.Count == 0 ? 0 : shapedLines.Max(l => LineWidth(l, style));
        using var guide = BuildGuide(x, y, style, font, Math.Max(block, 1), out bool closed);
        using var measure = new SKPathMeasure(guide, false);
        float length = measure.Length;
        if (length <= 0) return result;
        var random = new Random(style.Seed);
        float jitter = Math.Clamp(style.Jitter, 0, 100) / 100f;

        for (int li = 0; li < lines.Length; li++)
        {
            var runs = shapedLines[li];
            ushort[] glyphs = runs.SelectMany(r => r.Glyphs).ToArray();
            if (glyphs.Length == 0) continue;
            float[] widths = runs.SelectMany(r => r.Widths).ToArray();
            SKFont[] glyphFonts = runs.SelectMany(r => Enumerable.Repeat(r.Font, r.Glyphs.Length)).ToArray();
            float spacing = style.LetterSpacing;
            float natural = widths.Sum();
            bool fit = style.FitToPath && style.Layout is TextLayout.Circle or TextLayout.Shape or TextLayout.Path or TextLayout.Spiral;
            if (fit)
            {
                int gaps = closed ? glyphs.Length : Math.Max(1, glyphs.Length - 1);
                spacing = (length - natural) / gaps;
            }
            float width = natural + spacing * Math.Max(0, glyphs.Length - 1);
            float s = fit ? 0
                : closed ? style.Align switch { TextAlign.Center => -width / 2, TextAlign.Right => -width, _ => 0 }
                : AlignOffset(style.Align, style.Layout == TextLayout.Path ? length : block, width);
            float offset = li * lineHeight;
            for (int gi = 0; gi < glyphs.Length; gi++)
            {
                float w = widths[gi];
                float mid = s + w / 2;
                s += w + spacing;
                using var glyph = glyphFonts[gi].GetGlyphPath(glyphs[gi]);
                if (glyph is null || glyph.IsEmpty) continue;
                Sample(measure, length, closed, mid, out SKPoint pos, out SKPoint tan);
                float angle = style.Upright ? 0 : MathF.Atan2(tan.Y, tan.X);
                float dy = 0, scale = 1;
                if (jitter > 0)
                {
                    angle += (float)(random.NextDouble() * 2 - 1) * jitter * 0.45f;
                    dy = (float)(random.NextDouble() * 2 - 1) * jitter * font.Size * 0.18f;
                    scale = 1 + (float)(random.NextDouble() * 2 - 1) * jitter * 0.2f;
                }
                var matrix = SKMatrix.CreateTranslation(-w / 2, offset + dy)
                    .PostConcat(SKMatrix.CreateScale(scale, scale))
                    .PostConcat(SKMatrix.CreateRotation(angle))
                    .PostConcat(SKMatrix.CreateTranslation(pos.X, pos.Y));
                glyph.Transform(matrix);
                result.AddPath(glyph);
            }
        }
        return result;
    }

    private static void Sample(SKPathMeasure measure, float length, bool closed, float distance, out SKPoint pos, out SKPoint tan)
    {
        if (closed)
        {
            distance %= length;
            if (distance < 0) distance += length;
            measure.GetPositionAndTangent(distance, out pos, out tan);
            return;
        }
        // Open guides extend straight past their ends, so text longer than a drawn path still lands.
        float clamped = Math.Clamp(distance, 0, length);
        measure.GetPositionAndTangent(clamped, out pos, out tan);
        float over = distance - clamped;
        if (over != 0) pos = new SKPoint(pos.X + tan.X * over, pos.Y + tan.Y * over);
    }

    /// <summary>Builds the baseline curve. <paramref name="width"/> is the widest line.</summary>
    private static SKPath BuildGuide(float x, float y, TextStyle style, SKFont font, float width, out bool closed)
    {
        closed = false;
        var path = new SKPath();
        float ascent = -font.Metrics.Ascent;
        switch (style.Layout)
        {
            case TextLayout.Normal:
                path.MoveTo(x, y + ascent);
                path.LineTo(x + width, y + ascent);
                break;

            case TextLayout.Arc:
            {
                float baseline = y + ascent;
                float bend = Math.Clamp(style.Bend, -100, 100) / 100f;
                if (Math.Abs(bend) < 0.005f)
                {
                    path.MoveTo(x, baseline);
                    path.LineTo(x + width, baseline);
                    break;
                }
                float theta = Math.Abs(bend) * MathF.PI * 1.5f;   // up to three quarters of a turn
                float r = width / theta;
                float cx = x + width / 2;
                float deg = theta * 180 / MathF.PI;
                if (bend > 0)
                {
                    float cy = baseline + r;
                    var oval = new SKRect(cx - r, cy - r, cx + r, cy + r);
                    path.ArcTo(oval, -90 - deg / 2, deg, true);
                }
                else
                {
                    float cy = baseline - r;
                    var oval = new SKRect(cx - r, cy - r, cx + r, cy + r);
                    path.ArcTo(oval, 90 + deg / 2, -deg, true);
                }
                break;
            }

            case TextLayout.Circle:
            {
                closed = true;
                float r = Math.Max(1, style.Radius);
                var oval = new SKRect(x - r, y - r, x + r, y + r);
                float sweep = style.Inside ? -180 : 180;
                path.ArcTo(oval, style.StartAngle, sweep, true);
                path.ArcTo(oval, style.StartAngle + sweep, sweep, false);
                path.Close();
                break;
            }

            case TextLayout.Wave:
            {
                float baseline = y + ascent;
                float lambda = Math.Max(4, style.Wavelength);
                float amp = style.Amplitude;
                // Arc length grows with the amplitude; sample until the widest line fits.
                float step = 2, travelled = 0, px = x, py = baseline;
                path.MoveTo(px, py);
                for (int i = 0; i < 20000 && travelled < width + 4; i++)
                {
                    float nx = px + step;
                    float ny = baseline - amp * MathF.Sin(2 * MathF.PI * (nx - x) / lambda);
                    travelled += MathF.Sqrt((nx - px) * (nx - px) + (ny - py) * (ny - py));
                    path.LineTo(nx, ny);
                    px = nx; py = ny;
                }
                break;
            }

            case TextLayout.Spiral:
            {
                float r0 = Math.Max(1, style.Radius);
                float pitch = Math.Max(1, style.Pitch);
                float dir = style.Inside ? -1 : 1;
                float start = style.StartAngle * MathF.PI / 180;
                float travelled = 0, t = 0;
                SKPoint prev = new(x + r0 * MathF.Cos(start), y + r0 * MathF.Sin(start));
                path.MoveTo(prev);
                for (int i = 0; i < 200000 && travelled < width + 4; i++)
                {
                    float r = r0 + pitch * t / (2 * MathF.PI);
                    t += Math.Min(0.05f, 3 / r);
                    r = r0 + pitch * t / (2 * MathF.PI);
                    var p = new SKPoint(x + r * MathF.Cos(start + dir * t), y + r * MathF.Sin(start + dir * t));
                    travelled += SKPoint.Distance(prev, p);
                    path.LineTo(p);
                    prev = p;
                }
                break;
            }

            case TextLayout.Shape:
                closed = true;
                AddShape(path, x, y, style);
                break;

            case TextLayout.Path:
            {
                var pts = style.PathPoints;
                if (pts.Count < 2)
                {
                    path.MoveTo(x, y);
                    path.LineTo(x + width, y);
                    break;
                }
                // Midpoint quadratics smooth the jitter of a hand-drawn polyline.
                path.MoveTo(x + pts[0].X, y + pts[0].Y);
                for (int i = 1; i < pts.Count - 1; i++)
                {
                    var c = pts[i];
                    var n = pts[i + 1];
                    path.QuadTo(x + c.X, y + c.Y, x + (c.X + n.X) / 2, y + (c.Y + n.Y) / 2);
                }
                path.LineTo(x + pts[^1].X, y + pts[^1].Y);
                break;
            }
        }
        return path;
    }

    /// <summary>
    /// A closed outline centred on (x, y), traced from the StartAngle direction, clockwise (or
    /// counter-clockwise when Inside) so the text can start or centre there.
    /// </summary>
    private static void AddShape(SKPath path, float x, float y, TextStyle style)
    {
        float b = Math.Max(1, style.Radius);
        float a = b * Math.Clamp(style.Aspect, 10, 1000) / 100f;
        float start = style.StartAngle * MathF.PI / 180;
        float dir = style.Inside ? -1 : 1;
        const int steps = 720;
        var points = new SKPoint[steps];

        if (style.Shape == TextShape.Heart)
        {
            // Classic heart curve: t = 0 is the dip at the top; shift so the start follows StartAngle.
            float shift = start + MathF.PI / 2;
            for (int i = 0; i < steps; i++)
            {
                float t = shift + dir * 2 * MathF.PI * i / steps;
                float hx = 16 * MathF.Pow(MathF.Sin(t), 3);
                float hy = -(13 * MathF.Cos(t) - 5 * MathF.Cos(2 * t) - 2 * MathF.Cos(3 * t) - MathF.Cos(4 * t));
                points[i] = new SKPoint(x + hx / 16 * a, y + (hy + 2.5f) / 15 * b);
            }
        }
        else
        {
            SKPoint[]? polygon = style.Shape switch
            {
                TextShape.Rectangle => new[] { new SKPoint(-a, -b), new SKPoint(a, -b), new SKPoint(a, b), new SKPoint(-a, b) },
                TextShape.Triangle => new[] { new SKPoint(0, -b), new SKPoint(a, b * 0.75f), new SKPoint(-a, b * 0.75f) },
                TextShape.Star => StarPoints(a, b),
                _ => null
            };
            for (int i = 0; i < steps; i++)
            {
                float phi = start + dir * 2 * MathF.PI * i / steps;
                float cos = MathF.Cos(phi), sin = MathF.Sin(phi);
                float r = polygon is null
                    ? a * b / MathF.Sqrt(b * b * cos * cos + a * a * sin * sin)
                    : RayToPolygon(polygon, cos, sin);
                points[i] = new SKPoint(x + r * cos, y + r * sin);
            }
        }
        path.AddPoly(points, close: true);
    }

    private static SKPoint[] StarPoints(float a, float b)
    {
        var pts = new SKPoint[10];
        for (int i = 0; i < 10; i++)
        {
            float phi = -MathF.PI / 2 + i * MathF.PI / 5;
            float k = i % 2 == 0 ? 1 : 0.45f;
            pts[i] = new SKPoint(a * k * MathF.Cos(phi), b * k * MathF.Sin(phi));
        }
        return pts;
    }

    /// <summary>Distance from the origin to a polygon's edge along a direction (star-shaped polygons).</summary>
    private static float RayToPolygon(SKPoint[] polygon, float dx, float dy)
    {
        float best = float.MaxValue;
        for (int i = 0; i < polygon.Length; i++)
        {
            SKPoint p = polygon[i], q = polygon[(i + 1) % polygon.Length];
            float ex = q.X - p.X, ey = q.Y - p.Y;
            float denom = dx * ey - dy * ex;
            if (Math.Abs(denom) < 1e-6f) continue;
            float t = (p.X * ey - p.Y * ex) / denom;       // along the ray
            float u = (p.X * dy - p.Y * dx) / denom;       // along the edge
            if (t > 0 && u >= -1e-4f && u <= 1 + 1e-4f) best = Math.Min(best, t);
        }
        return best == float.MaxValue ? 0 : best;
    }
}
