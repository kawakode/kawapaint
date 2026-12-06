using KawaPaint.Engine;
using KawaPaint.Engine.Scripting;
using KawaPaint.Engine.Text;
using SkiaSharp;
using Xunit;

namespace KawaPaint.Tests;

public class StyledTextTests
{
    private static readonly string FontDir = Path.Combine(RepoRoot(), "shared", "KawaPaint.App", "Assets", "Fonts");

    static StyledTextTests()
    {
        FontLibrary.RegisterBundled("Bebas Neue", () => File.OpenRead(Path.Combine(FontDir, "BebasNeue-Regular.ttf")));
        FontLibrary.RegisterBundled("Press Start 2P", () => File.OpenRead(Path.Combine(FontDir, "PressStart2P-Regular.ttf")));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "KawaPaint.slnx"))) dir = dir.Parent;
        return dir?.FullName ?? throw new DirectoryNotFoundException("repository root");
    }

    private static Surface Draw(string text, float x, float y, TextStyle style, int w = 400, int h = 400)
    {
        var s = new Surface(w, h);
        StyledText.Draw(s, text, x, y, style, ColorBgra.Black);
        return s;
    }

    private static (int Count, SKRectI Box) Ink(Surface s)
    {
        int count = 0, l = int.MaxValue, t = int.MaxValue, r = -1, b = -1;
        for (int y = 0; y < s.Height; y++)
            for (int x = 0; x < s.Width; x++)
                if (s[x, y].A > 0)
                {
                    count++;
                    l = Math.Min(l, x); t = Math.Min(t, y); r = Math.Max(r, x); b = Math.Max(b, y);
                }
        return (count, count == 0 ? SKRectI.Empty : new SKRectI(l, t, r + 1, b + 1));
    }

    [Fact]
    public void StyleSurvivesSerialization()
    {
        var style = new TextStyle
        {
            FontFamily = "Bebas Neue; odd=name", Size = 37.5f, Bold = true, Italic = true, Antialias = false,
            Align = TextAlign.Right, LetterSpacing = -2, Layout = TextLayout.Shape, Bend = -40, Radius = 88,
            StartAngle = 45, Inside = true, Amplitude = 12, Wavelength = 140, Pitch = 30, Shape = TextShape.Heart,
            Aspect = 120, FitToPath = true, Upright = true, Jitter = 35, Seed = 7,
            PathPoints = { new SKPoint(0, 0), new SKPoint(10.5f, -4) }
        };
        var back = TextStyle.Parse(style.Serialize());
        Assert.Equal(style.Serialize(), back.Serialize());
        Assert.Equal("Bebas Neue; odd=name", back.FontFamily);
        Assert.Equal(2, back.PathPoints.Count);
        Assert.Equal(TextLayout.Normal, TextStyle.Parse("garbage;layout=Nope;size=abc").Layout);
    }

    [Fact]
    public void PlainTextMatchesTheLegacyEntryPoint()
    {
        using var legacy = new Surface(300, 120);
        TextOps.DrawText(legacy, "Hello\nworld", 10, 10, 32, ColorBgra.Black);
        using var styled = Draw("Hello\nworld", 10, 10, new TextStyle { Size = 32 }, 300, 120);
        for (int y = 0; y < 120; y++)
            for (int x = 0; x < 300; x++)
                Assert.Equal(legacy[x, y], styled[x, y]);
    }

    [Fact]
    public void BundledFontChangesTheGlyphs()
    {
        using var plain = Draw("Hamburgefonstiv", 10, 10, new TextStyle { Size = 40 });
        using var bebas = Draw("Hamburgefonstiv", 10, 10, new TextStyle { Size = 40, FontFamily = "Bebas Neue" });
        Assert.True(FontLibrary.IsBundled("bebas neue"));
        Assert.NotEqual(Ink(plain).Box, Ink(bebas).Box);
    }

    [Fact]
    public void AntialiasOffLeavesOnlyHardEdges()
    {
        foreach (var layout in new[] { TextLayout.Normal, TextLayout.Circle })
        {
            using var s = Draw("Aliased text", 200, 200, new TextStyle { Size = 30, Antialias = false, Layout = layout, Radius = 100 });
            bool any = false;
            for (int y = 0; y < s.Height; y++)
                for (int x = 0; x < s.Width; x++)
                {
                    byte a = s[x, y].A;
                    Assert.True(a == 0 || a == 255, $"{layout}: partial alpha {a} at {x},{y}");
                    any |= a == 255;
                }
            Assert.True(any, $"{layout} drew nothing");
        }
        using var smooth = Draw("Smooth text", 10, 10, new TextStyle { Size = 30 });
        bool partial = false;
        for (int y = 0; y < smooth.Height && !partial; y++)
            for (int x = 0; x < smooth.Width && !partial; x++)
                partial = smooth[x, y].A is > 0 and < 255;
        Assert.True(partial);
    }

    [Theory]
    [InlineData(TextLayout.Normal)]
    [InlineData(TextLayout.Arc)]
    [InlineData(TextLayout.Circle)]
    [InlineData(TextLayout.Wave)]
    [InlineData(TextLayout.Spiral)]
    [InlineData(TextLayout.Shape)]
    [InlineData(TextLayout.Path)]
    public void EveryLayoutInksInsideItsMeasuredBounds(TextLayout layout)
    {
        var style = new TextStyle
        {
            Size = 22, Layout = layout, Radius = 90, Pitch = 25, LetterSpacing = 1, Jitter = 20,
            PathPoints = { new SKPoint(0, 0), new SKPoint(60, 40), new SKPoint(140, 0), new SKPoint(220, 50) }
        };
        float x = layout is TextLayout.Circle or TextLayout.Spiral or TextLayout.Shape ? 200 : 40;
        float y = layout is TextLayout.Circle or TextLayout.Spiral or TextLayout.Shape ? 200 : 100;
        const string text = "Kawa text on a curve";
        using var s = Draw(text, x, y, style);
        var (count, box) = Ink(s);
        Assert.True(count > 200, $"{layout} drew {count} pixels");
        var bounds = StyledText.Measure(text, x, y, style);
        Assert.True(bounds.Left <= box.Left && bounds.Top <= box.Top && bounds.Right >= box.Right && bounds.Bottom >= box.Bottom,
            $"{layout}: ink {box} outside measured {bounds}");
    }

    [Fact]
    public void CircleTextGoesAroundTheCentre()
    {
        var style = new TextStyle { Size = 20, Layout = TextLayout.Circle, Radius = 100, FitToPath = true };
        using var s = Draw("AROUND AND AROUND THE CIRCLE WE GO ", 200, 200, style);
        // Ink in all four quadrants, and none near the centre.
        int[] quadrants = new int[4];
        for (int y = 0; y < 400; y++)
            for (int x = 0; x < 400; x++)
                if (s[x, y].A > 0)
                {
                    double d = Math.Sqrt((x - 200) * (x - 200) + (y - 200) * (y - 200));
                    Assert.InRange(d, 70, 140);
                    quadrants[(x < 200 ? 0 : 1) + (y < 200 ? 0 : 2)]++;
                }
        Assert.All(quadrants, q => Assert.True(q > 50));
    }

    [Fact]
    public void ArcBendsTheBaseline()
    {
        using var flat = Draw("Rainbow letters", 40, 150, new TextStyle { Size = 30, Layout = TextLayout.Arc, Bend = 0 });
        using var up = Draw("Rainbow letters", 40, 150, new TextStyle { Size = 30, Layout = TextLayout.Arc, Bend = 80 });
        using var down = Draw("Rainbow letters", 40, 150, new TextStyle { Size = 30, Layout = TextLayout.Arc, Bend = -80 });
        var f = Ink(flat).Box;
        Assert.True(Ink(up).Box.Height > f.Height * 2);
        Assert.True(Ink(up).Box.Bottom > f.Bottom + 10);   // the ends droop below a flat line
        Assert.True(Ink(down).Box.Top < f.Top - 10);       // the ends rise above it
    }

    [Fact]
    public void JitterIsRepeatableForASeed()
    {
        var style = new TextStyle { Size = 30, Jitter = 80, Seed = 42 };
        using var a = Draw("Wobbly", 10, 10, style);
        using var b = Draw("Wobbly", 10, 10, style.Clone());
        style.Seed = 43;
        using var c = Draw("Wobbly", 10, 10, style);
        Assert.Equal(Ink(a), Ink(b));
        Assert.NotEqual(Ink(a), Ink(c));
    }

    [Fact]
    public void ScriptReplaysAStyledText()
    {
        var style = new TextStyle { FontFamily = "Press Start 2P", Size = 16, Antialias = false, Layout = TextLayout.Wave, Amplitude = 10 };
        using var expected = new Surface(200, 100);
        StyledText.Draw(expected, "PIXEL", 10, 30, style, ColorBgra.Black);
        var script = new ScriptFile();
        script.Steps.Add(new ScriptStep("text.draw", new double[] { 10, 30, 16, ColorBgra.Black.Bgra }, new[] { "PIXEL", style.Serialize() }));
        var doc = new Document(200, 100);
        doc.AddLayer();
        ScriptExecutor.Run(ref doc, script);
        using var actual = doc;
        for (int y = 0; y < 100; y++)
            for (int x = 0; x < 200; x++)
                Assert.Equal(expected[x, y], actual.Layers[0].Surface[x, y]);
    }
}
