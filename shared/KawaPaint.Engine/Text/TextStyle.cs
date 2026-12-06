// KawaPaint - everything the Text tool needs to lay out and rasterize a block of text: the font,
// its size and rendering, and an optional artistic layout (arc, circle, wave, spiral, shape, or a
// path the user drew). Serializes to a compact key=value string so a script step or the settings
// file can carry it without a JSON contract (the web build is trimmed).

using System.Globalization;
using System.Text;
using SkiaSharp;

namespace KawaPaint.Engine.Text;

public enum TextLayout
{
    /// <summary>Plain lines, top-left at the anchor.</summary>
    Normal,
    /// <summary>Lines bent into an arch; Bend sets how far (negative bends downward).</summary>
    Arc,
    /// <summary>Around a circle centred on the anchor.</summary>
    Circle,
    /// <summary>Along a sine wave centred on the anchor.</summary>
    Wave,
    /// <summary>Along an Archimedean spiral starting near the anchor.</summary>
    Spiral,
    /// <summary>Around a closed shape centred on the anchor.</summary>
    Shape,
    /// <summary>Along a path the user drew, relative to the anchor.</summary>
    Path
}

public enum TextShape { Ellipse, Rectangle, Triangle, Star, Heart }

public enum TextAlign { Left, Center, Right }

public sealed class TextStyle
{
    /// <summary>Family name, bundled or system. Null or empty is the platform default.</summary>
    public string? FontFamily { get; set; }
    public float Size { get; set; } = 48;
    public bool Bold { get; set; }
    public bool Italic { get; set; }
    public bool Antialias { get; set; } = true;
    public TextAlign Align { get; set; } = TextAlign.Left;
    /// <summary>Extra space between letters, in pixels (may be negative).</summary>
    public float LetterSpacing { get; set; }

    public TextLayout Layout { get; set; } = TextLayout.Normal;
    /// <summary>Arc: -100..100, the share of a half circle the arch covers.</summary>
    public float Bend { get; set; } = 50;
    /// <summary>Circle, spiral and shape size, in pixels.</summary>
    public float Radius { get; set; } = 120;
    /// <summary>Circle/shape: where the text is centred, in degrees (-90 is the top).</summary>
    public float StartAngle { get; set; } = -90;
    /// <summary>Circle/shape: run the text counter-clockwise, letters inside the outline.</summary>
    public bool Inside { get; set; }
    public float Amplitude { get; set; } = 20;
    public float Wavelength { get; set; } = 200;
    /// <summary>Spiral: how much the radius grows per turn.</summary>
    public float Pitch { get; set; } = 50;
    public TextShape Shape { get; set; } = TextShape.Ellipse;
    /// <summary>Shape width relative to its height, in percent.</summary>
    public float Aspect { get; set; } = 150;
    /// <summary>Spread the letters to cover the whole path (circle, shape, drawn path).</summary>
    public bool FitToPath { get; set; }
    /// <summary>Keep letters vertical instead of turning them with the path.</summary>
    public bool Upright { get; set; }
    /// <summary>0..100: random per-letter tilt, bounce and scale, for a hand-made look.</summary>
    public float Jitter { get; set; }
    public int Seed { get; set; } = 1;
    /// <summary>Path layout: the drawn points, relative to the anchor.</summary>
    public List<SKPoint> PathPoints { get; set; } = new();

    public TextStyle Clone()
    {
        var copy = (TextStyle)MemberwiseClone();
        copy.PathPoints = new List<SKPoint>(PathPoints);
        return copy;
    }

    /// <summary>True when the text can be drawn as plain lines with no per-letter placement.</summary>
    internal bool IsPlain => Layout == TextLayout.Normal && LetterSpacing == 0 && Jitter <= 0;

    public string Serialize()
    {
        var c = CultureInfo.InvariantCulture;
        var sb = new StringBuilder();
        void Add(string key, string value) => sb.Append(key).Append('=').Append(value).Append(';');
        if (!string.IsNullOrEmpty(FontFamily)) Add("font", Uri.EscapeDataString(FontFamily));
        Add("size", Size.ToString(c));
        if (Bold) Add("bold", "1");
        if (Italic) Add("italic", "1");
        if (!Antialias) Add("aa", "0");
        if (Align != TextAlign.Left) Add("align", Align.ToString());
        if (LetterSpacing != 0) Add("spacing", LetterSpacing.ToString(c));
        Add("layout", Layout.ToString());
        Add("bend", Bend.ToString(c));
        Add("radius", Radius.ToString(c));
        Add("angle", StartAngle.ToString(c));
        if (Inside) Add("inside", "1");
        Add("amp", Amplitude.ToString(c));
        Add("wave", Wavelength.ToString(c));
        Add("pitch", Pitch.ToString(c));
        Add("shape", Shape.ToString());
        Add("aspect", Aspect.ToString(c));
        if (FitToPath) Add("fit", "1");
        if (Upright) Add("upright", "1");
        if (Jitter > 0) { Add("jitter", Jitter.ToString(c)); Add("seed", Seed.ToString(c)); }
        if (PathPoints.Count > 0)
            Add("path", string.Join(" ", PathPoints.Select(p => p.X.ToString("0.#", c) + "," + p.Y.ToString("0.#", c))));
        return sb.ToString();
    }

    /// <summary>Reads <see cref="Serialize"/> output; unknown or malformed keys keep their defaults.</summary>
    public static TextStyle Parse(string? text)
    {
        var style = new TextStyle();
        if (string.IsNullOrWhiteSpace(text)) return style;
        var c = CultureInfo.InvariantCulture;
        foreach (string part in text.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string key = part[..eq], value = part[(eq + 1)..];
            float F(float fallback) => float.TryParse(value, NumberStyles.Float, c, out float f) && float.IsFinite(f) ? f : fallback;
            bool B() => value == "1";
            switch (key)
            {
                case "font": style.FontFamily = Uri.UnescapeDataString(value); break;
                case "size": style.Size = Math.Clamp(F(style.Size), 1, 2000); break;
                case "bold": style.Bold = B(); break;
                case "italic": style.Italic = B(); break;
                case "aa": style.Antialias = B(); break;
                case "align": if (Enum.TryParse(value, out TextAlign a)) style.Align = a; break;
                case "spacing": style.LetterSpacing = F(0); break;
                case "layout": if (Enum.TryParse(value, out TextLayout l)) style.Layout = l; break;
                case "bend": style.Bend = Math.Clamp(F(style.Bend), -100, 100); break;
                case "radius": style.Radius = Math.Max(1, F(style.Radius)); break;
                case "angle": style.StartAngle = F(style.StartAngle); break;
                case "inside": style.Inside = B(); break;
                case "amp": style.Amplitude = F(style.Amplitude); break;
                case "wave": style.Wavelength = Math.Max(4, F(style.Wavelength)); break;
                case "pitch": style.Pitch = Math.Max(1, F(style.Pitch)); break;
                case "shape": if (Enum.TryParse(value, out TextShape s)) style.Shape = s; break;
                case "aspect": style.Aspect = Math.Clamp(F(style.Aspect), 10, 1000); break;
                case "fit": style.FitToPath = B(); break;
                case "upright": style.Upright = B(); break;
                case "jitter": style.Jitter = Math.Clamp(F(0), 0, 100); break;
                case "seed": if (int.TryParse(value, NumberStyles.Integer, c, out int seed)) style.Seed = seed; break;
                case "path":
                    style.PathPoints = new List<SKPoint>();
                    foreach (string pair in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                    {
                        string[] xy = pair.Split(',');
                        if (xy.Length == 2 && float.TryParse(xy[0], NumberStyles.Float, c, out float px)
                            && float.TryParse(xy[1], NumberStyles.Float, c, out float py))
                            style.PathPoints.Add(new SKPoint(px, py));
                    }
                    break;
            }
        }
        return style;
    }
}
