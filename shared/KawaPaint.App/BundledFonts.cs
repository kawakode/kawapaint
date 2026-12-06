// KawaPaint - the fonts shipped with the app (Assets/Fonts, each next to its licence: SIL Open Font
// License 1.1, or Apache 2.0 for Permanent Marker) plus Inter, which Avalonia.Fonts.Inter already
// ships for the UI. They are handed to the engine's FontLibrary for rasterizing, and named here
// as Avalonia FontFamily values so the inline text editor can measure with the very same font.
// They matter most in the browser, which has no system fonts at all.

using System;
using System.Collections.Generic;
using Avalonia.Media;
using Avalonia.Platform;
using KawaPaint.Engine.Text;

namespace KawaPaint.App;

public static class BundledFonts
{
    private const string FontFolder = "avares://KawaPaint.App/Assets/Fonts";

    private static readonly (string Family, string File, bool Bold, string License)[] Files =
    {
        ("Inter", "avares://Avalonia.Fonts.Inter/Assets/Inter-Regular.ttf", false, "OFL-1.1"),
        ("Inter", "avares://Avalonia.Fonts.Inter/Assets/Inter-Bold.ttf", true, "OFL-1.1"),
        ("Lora", "Lora.ttf", false, "OFL-1.1"),
        ("Abril Fatface", "AbrilFatface-Regular.ttf", false, "OFL-1.1"),
        ("Space Mono", "SpaceMono-Regular.ttf", false, "OFL-1.1"),
        ("Space Mono", "SpaceMono-Bold.ttf", true, "OFL-1.1"),
        ("Dancing Script", "DancingScript.ttf", false, "OFL-1.1"),
        ("Permanent Marker", "PermanentMarker-Regular.ttf", false, "Apache-2.0"),
        ("Bebas Neue", "BebasNeue-Regular.ttf", false, "OFL-1.1"),
        ("Bangers", "Bangers-Regular.ttf", false, "OFL-1.1"),
        ("Righteous", "Righteous-Regular.ttf", false, "OFL-1.1"),
        ("Orbitron", "Orbitron.ttf", false, "OFL-1.1"),
        ("Monoton", "Monoton-Regular.ttf", false, "OFL-1.1"),
        ("Creepster", "Creepster-Regular.ttf", false, "OFL-1.1"),
        ("Press Start 2P", "PressStart2P-Regular.ttf", false, "OFL-1.1"),
        ("UnifrakturMaguntia", "UnifrakturMaguntia-Book.ttf", false, "OFL-1.1"),
    };

    private static bool _registered;

    /// <summary>Registers every bundled font with the engine. Safe to call more than once.</summary>
    public static void Register()
    {
        if (_registered) return;
        _registered = true;
        foreach (var (family, file, bold, license) in Files)
        {
            var uri = new Uri(file.StartsWith("avares://") ? file : FontFolder + "/" + file);
            FontLibrary.RegisterBundled(family, () => AssetLoader.Open(uri), bold, false, license);
        }
    }

    /// <summary>The Avalonia family that renders the same glyphs as the engine for a family name.</summary>
    public static FontFamily ForUi(string? family)
    {
        if (string.IsNullOrEmpty(family)) return FontFamily.Default;
        if (family == "Inter") return new FontFamily("fonts:Inter#Inter");
        foreach (var f in Files)
            if (f.Family.Equals(family, StringComparison.OrdinalIgnoreCase))
                return new FontFamily(FontFolder + "#" + f.Family);
        return new FontFamily(family);
    }

    public static IReadOnlyList<string> Families => FontLibrary.BundledFamilies;
}
