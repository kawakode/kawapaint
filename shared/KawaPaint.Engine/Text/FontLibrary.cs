// KawaPaint - where text gets its typefaces: fonts shipped with the app (registered at startup by
// the host, which owns the asset streams) and the fonts installed on the system. The browser build
// sees no system fonts at all, so bundled fonts are also the fallback whenever the platform default
// typeface turns out to have no glyphs.

using SkiaSharp;

namespace KawaPaint.Engine.Text;

public static class FontLibrary
{
    private sealed record Bundled(string Family, Func<Stream> Open, bool Bold, bool Italic, string License);

    private static readonly object Gate = new();
    private static readonly List<Bundled> BundledFonts = new();
    private static readonly Dictionary<string, SKTypeface> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static IReadOnlyList<string>? _systemFamilies;
    private static SKTypeface? _fallback;

    /// <summary>Adds a font file shipped with the app. Call once per file, before first use.</summary>
    public static void RegisterBundled(string family, Func<Stream> open, bool bold = false, bool italic = false, string license = "OFL-1.1")
    {
        lock (Gate)
        {
            if (BundledFonts.Any(b => b.Family.Equals(family, StringComparison.OrdinalIgnoreCase) && b.Bold == bold && b.Italic == italic))
                return;
            BundledFonts.Add(new Bundled(family, open, bold, italic, license));
            _fallback = null;
            FallbackCache.Clear();
        }
    }

    /// <summary>Families shipped with the app, in registration order.</summary>
    public static IReadOnlyList<string> BundledFamilies
    {
        get { lock (Gate) return BundledFonts.Select(b => b.Family).Distinct(StringComparer.OrdinalIgnoreCase).ToList(); }
    }

    public static bool IsBundled(string? family)
    {
        if (string.IsNullOrEmpty(family)) return false;
        lock (Gate) return BundledFonts.Any(b => b.Family.Equals(family, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Installed font families, sorted; empty where the platform has none (the browser).</summary>
    public static IReadOnlyList<string> SystemFamilies
    {
        get
        {
            if (_systemFamilies is { } known) return known;
            List<string> list;
            try
            {
                list = SKFontManager.Default.GetFontFamilies()
                    .Where(f => !string.IsNullOrWhiteSpace(f) && !f.StartsWith('.'))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(f => f, StringComparer.CurrentCultureIgnoreCase)
                    .ToList();
            }
            catch { list = new List<string>(); }
            return _systemFamilies = list;
        }
    }

    /// <summary>
    /// The typeface for a family and style. Bundled families win over installed ones of the same name.
    /// Bold/italic the font lacks are reported back so the caller can synthesize them. The returned
    /// typeface is cached and shared: never dispose it.
    /// </summary>
    public static SKTypeface Resolve(string? family, bool bold, bool italic, out bool fakeBold, out bool fakeItalic)
    {
        fakeBold = fakeItalic = false;
        lock (Gate)
        {
            SKTypeface? face = null;
            if (!string.IsNullOrEmpty(family))
            {
                var candidates = BundledFonts.Where(b => b.Family.Equals(family, StringComparison.OrdinalIgnoreCase)).ToList();
                if (candidates.Count > 0)
                {
                    var best = candidates.OrderBy(b => (b.Bold == bold ? 0 : 2) + (b.Italic == italic ? 0 : 1)).First();
                    face = LoadBundled(best);
                    if (face is not null)
                    {
                        fakeBold = bold && !best.Bold;
                        fakeItalic = italic && !best.Italic;
                        return face;
                    }
                }
                face = LoadSystem(family, bold, italic);
            }
            face ??= DefaultFor(bold, italic);
            fakeBold = bold && face.FontStyle.Weight < (int)SKFontStyleWeight.SemiBold;
            fakeItalic = italic && face.FontStyle.Slant == SKFontStyleSlant.Upright;
            return face;
        }
    }

    /// <summary>The family a default (empty) request actually resolves to here.</summary>
    public static string DefaultFamilyName
    {
        get { lock (Gate) return DefaultFor(false, false).FamilyName; }
    }

    private static SKTypeface DefaultFor(bool bold, bool italic)
    {
        string key = "\0default|" + bold + "|" + italic;
        if (Cache.TryGetValue(key, out var cached)) return cached;
        SKTypeface face;
        if (!bold && !italic) face = SKTypeface.Default;
        else face = SKTypeface.FromFamilyName(SKTypeface.Default.FamilyName, Style(bold, italic)) ?? SKTypeface.Default;
        // An empty platform font manager (WebAssembly) hands back a typeface with no glyphs at all.
        if (face.GlyphCount == 0) face = Fallback() ?? face;
        Cache[key] = face;
        return face;
    }

    private static SKTypeface? Fallback()
    {
        if (_fallback is not null) return _fallback;
        foreach (var b in BundledFonts.Where(b => !b.Bold && !b.Italic))
            if (LoadBundled(b) is { } face) return _fallback = face;
        return null;
    }

    private static SKTypeface? LoadSystem(string family, bool bold, bool italic)
    {
        string key = family + "|" + bold + "|" + italic;
        if (Cache.TryGetValue(key, out var cached)) return cached;
        SKTypeface? face = null;
        try
        {
            face = SKFontManager.Default.MatchFamily(family, Style(bold, italic));
            // MatchFamily answers null for unknown names; FromFamilyName would quietly substitute.
            if (face is null && SystemFamilies.Contains(family, StringComparer.OrdinalIgnoreCase))
                face = SKTypeface.FromFamilyName(family, Style(bold, italic));
        }
        catch { face = null; }
        if (face is { GlyphCount: 0 }) face = null;
        if (face is not null) Cache[key] = face;
        return face;
    }

    private static SKTypeface? LoadBundled(Bundled b)
    {
        string key = "\0bundled|" + b.Family + "|" + b.Bold + "|" + b.Italic;
        if (Cache.TryGetValue(key, out var cached)) return cached;
        try
        {
            using var stream = b.Open();
            using var data = SKData.Create(stream);
            var face = data is null ? null : SKTypeface.FromData(data);
            if (face is null || face.GlyphCount == 0) return null;
            Cache[key] = face;
            return face;
        }
        catch { return null; }
    }

    private static readonly Dictionary<int, SKTypeface?> FallbackCache = new();

    /// <summary>
    /// A typeface with a glyph for a character the requested one lacks: an installed font first
    /// (the widest coverage), then any bundled font. Null when nothing has it.
    /// </summary>
    public static SKTypeface? FallbackFor(int codepoint, SKTypeface requested)
    {
        lock (Gate)
        {
            if (FallbackCache.TryGetValue(codepoint, out var known)) return known;
            SKTypeface? face = null;
            try
            {
                face = SKFontManager.Default.MatchCharacter(requested.FamilyName, requested.FontStyle, null, codepoint);
                if (face is not null && (face.GlyphCount == 0 || !face.ContainsGlyph(codepoint))) face = null;
            }
            catch { face = null; }
            if (face is null)
                foreach (var b in BundledFonts)
                    if (LoadBundled(b) is { } bundled && bundled.ContainsGlyph(codepoint)) { face = bundled; break; }
            FallbackCache[codepoint] = face;
            return face;
        }
    }

    private static SKFontStyle Style(bool bold, bool italic) => new(
        bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal, SKFontStyleWidth.Normal,
        italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);

    /// <summary>A ready SKFont for a style: typeface, size, synthetic bold/italic and edging.</summary>
    public static SKFont CreateFont(TextStyle style)
    {
        var face = Resolve(style.FontFamily, style.Bold, style.Italic, out bool fakeBold, out bool fakeItalic);
        var font = new SKFont(face, Math.Max(1, style.Size));
        if (fakeBold) font.Embolden = true;
        if (fakeItalic) font.SkewX = -0.22f;
        if (!style.Antialias)
        {
            font.Edging = SKFontEdging.Alias;
            font.Hinting = SKFontHinting.Full;
        }
        return font;
    }
}
