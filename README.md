<p align="center">
  <a href="https://paint.kawa.zip/"><img src="kawapaint-main.png" alt="KawaPaint" width="320" /></a>
</p>

<p align="center">
  <a href="https://github.com/kawakode/kawapaint/releases/latest"><img src="https://img.shields.io/github/v/release/kawakode/kawapaint?label=release" alt="Latest Release"></a>
  <a href="https://github.com/kawakode/kawapaint/releases/latest"><img src="https://img.shields.io/github/release-date/kawakode/kawapaint" alt="Release Date"></a>
  <a href="https://github.com/kawakode/kawapaint/releases"><img src="https://img.shields.io/github/downloads/kawakode/kawapaint/total" alt="Downloads"></a>
</p>

A modern, cross-platform image editor compatible with Paint.NET 3.36 file format. KawaPaint is a clean rewrite built on a shared C#/SkiaSharp engine with Avalonia UI, running on Windows, Linux, Apple Silicon macOS, Android, and in the browser via WebAssembly.

## Project Structure

- **shared/** - Core engine (KawaPaint.Engine) and UI (KawaPaint.App), used by all platforms
- **win/** - Windows desktop application (KawaPaint.Win)
- **linux/** - Linux desktop application (KawaPaint.Linux)
- **mac/** - Apple Silicon macOS desktop application (KawaPaint.Mac), with bundled JXL/JP2 codecs
- **android/** - Android application (KawaPaint.Android), with touch/pen input and a compact workspace
- **web/** - Browser application (KawaPaint.Web, WebAssembly/Avalonia.Browser)

Open `KawaPaint.slnx` to build any platform; all share the same engine and UI code.

Run the engine smoke tests and the headless UI regression checks with:

```text
dotnet run --project shared/KawaPaint.Sandbox
dotnet run --project shared/KawaPaint.Sandbox -- --ui
```

The UI checks use an in-memory settings store and require no display server. Set
`KAWAPAINT_UI_SCREENSHOTS` to an output directory to also save rendered layout screenshots.

### Android on Apple Silicon

Install the Android workload, JDK 21, command-line SDK, API 36 platform and an ARM64 system image.
The project recognizes the standard `~/Library/Android/sdk` plus Homebrew's `openjdk@21` path. Then:

```text
dotnet build android/KawaPaint.Android.csproj -c Debug
adb install --no-incremental android/bin/Debug/net10.0-android/com.kawapaint.app-Signed.apk
```

Debug APKs embed their assemblies and can be installed directly. Desktop plugins and Git-backed
history are disabled on Android; native JXL/JP2 are reported unavailable when no Android ABI pack
is present.

## Installing on macOS

Download `KawaPaint-<version>-osx-arm64.dmg` from the
[latest release](https://github.com/kawakode/kawapaint/releases/latest) (Apple Silicon, macOS 12
or later), open it and drag **KawaPaint** onto **Applications**.

The app is ad-hoc signed but not signed with an Apple Developer ID nor notarized, so Gatekeeper
blocks the first launch ("Apple could not verify…"). Close the dialog with **Done**, then open
**System Settings → Privacy & Security** and click **Open Anyway** next to the KawaPaint entry.
From a terminal, `xattr -dr com.apple.quarantine /Applications/KawaPaint.app` does the same.

The DMG is built by `mac/dmg/build-dmg.sh` in the release workflow. To build it on a Mac:

```text
dotnet publish mac/KawaPaint.Mac.csproj -c Release -r osx-arm64 --self-contained true -o publish/osx-arm64
mac/dmg/build-dmg.sh publish/osx-arm64 1.0.0 KawaPaint.dmg
```

## Installing on Linux

Download `KawaPaint-<version>-linux-x64.AppImage` from the
[releases page](https://github.com/kawakode/kawapaint/releases), make it executable and run it:

```sh
chmod +x KawaPaint-*-linux-x64.AppImage
./KawaPaint-*-linux-x64.AppImage
```

It is a single self-contained file: nothing is installed and no .NET runtime is needed. A tool
such as AppImageLauncher or Gear Lever adds it to the application menu and offers it under
"Open with" for images and `.kwp` projects. JPEG XL and JPEG 2000 use the system's `libjxl` and
`libopenjp2` packages. The same build is also published as a plain `.zip`.

The AppImage is built by `linux/appimage/build-appimage.sh` in the release workflow. To build it
yourself:

```sh
dotnet publish linux/KawaPaint.Linux.csproj -c Release -r linux-x64 --self-contained true -o publish/linux-x64
linux/appimage/build-appimage.sh publish/linux-x64 1.0.0 KawaPaint.AppImage
```

## Docker

The web image is served at `/` by default:

```text
docker compose up
```

Set `BASE_PATH` when publishing it below a URL prefix. For example, this serves the app at
`http://localhost:8080/app/`:

```text
BASE_PATH=/app docker compose up
```

The reverse proxy should preserve that prefix when forwarding requests to the container.

## Batch export

Named export presets are managed from **File > Export > Manage Presets**. Presets can resize or
pad, choose codec settings, run a `.kpscript`, apply filename patterns, and emit caption/alt-text
sidecars. The desktop executables also expose the same engine from the command line:

```text
kawapaint --preset "Art Square" --in image.kwp --out-dir exported
kawapaint --script cleanup.kpscript --in-dir photos --pattern *.png --out-dir cleaned
```

Preset CLI runs read the normal KawaPaint `settings.json`; use `--settings <path>` to select a
different settings file.

## Publish artwork

Choose **File > Publish Artwork** to publish an export-preset rendering directly to Tumblr,
DeviantArt, or a managed Facebook Page. The dialog supports Tumblr drafts/queueing, DeviantArt
mature-content and gallery metadata, and Facebook Page captions and alt text.

Each service requires an API application. Register this desktop callback URL exactly:
`http://127.0.0.1:43817/callback/`, then enter the application's client ID and secret in the
publishing dialog. Secrets and OAuth tokens are stored in the operating system's credential vault,
not in `settings.json` or image/project files. Facebook publishing targets Pages rather than
personal profiles and may require Meta permission review. A new DeviantArt public/native client uses
PKCE and therefore does not need a client secret; legacy confidential clients remain supported.

Instagram is export-only: the default presets include **Instagram Square**, **Instagram Portrait
4x5**, and **Instagram Landscape**. ArtStation publishing is not included because ArtStation does
not offer an official public publishing API.

## Tablet input and 3D layers

Pen pressure can control brush size, opacity, or both; inverted/eraser tips are recognized
automatically. Touch input pans and pinch-zooms instead of painting. Configure this under
**Preferences > Drawing**.

Choose **File > Import 3D Model** to load an OBJ, glTF or GLB model, then set its pose, size,
position, light and (for UV-mapped models) a texture layer in the live preview. By default it
becomes a **live 3D layer**: the model is saved in the `.kwp`, **Image > 3D Layer Properties** (or
right-clicking the layer) changes it later as one undo step, a texture layer's edits show up on the
model, and crop, resize, flips and rotations keep it sharp. Painting or applying an effect on it
turns it into ordinary pixels (undo brings the 3D layer back); **Image > Rasterize 3D Layer** does
this explicitly. Untick "Keep editable" to import plain pixels straight away.

## Auto-crop and subject isolation

**Image > Auto-Crop** trims transparent borders, then any border of one plain colour (a white
studio backdrop, a scanned page margin), with enough tolerance for JPEG noise. Hidden layers'
pixels are never cut.

**Select > Select Subject**, **Image > Remove Background** and **Image > Isolate Subjects to
Layers** find the subject(s) of the active layer with GrabCut, a classic colour-model and graph-cut
algorithm: no AI model, nothing to download, and the same result on Windows, Linux, macOS, Android
and in the browser. It assumes the background reaches the image's edges; when the guess is wrong,
draw a rough selection around the subject first and only that area is searched. Several separate
subjects each get their own layer. Remove Background is also a batch script step.

When the background is a plain colour (a white page, a studio backdrop, even the grey-and-white
checkerboard of a fake "transparent" PNG), what GrabCut leaves of it is cleared too: the inside of
letters, the gap between two lines, specks of paper showing through a worn stamp. Edges get their
opacity from the colours themselves, and the background's colour is taken out of them, so no pale
fringe is left. **Remove Background…** opens its settings, previewed live on the canvas: click the
picture to pick the background colour(s) yourself (eyedropper), set the tolerance, choose between
finding the subject and removing the background colours everywhere (a global magic eraser),
keep or clear enclosed areas, clean the edge colours, shrink or feather the edge. **Defaults** goes
back to the automatic settings, which are also what the script step and Isolate Subjects use.

## Stroke (contours)

**Image > Stroke…** draws a contour around the selection or, with nothing selected, around the
opaque pixels of the active layer (a cut-out subject, text, a sticker). Choose its width (1 to 500
px), whether it sits outside, centred on or inside the edge, a solid colour or a two-colour
gradient (left to right, top to bottom, diagonal, from the centre, or from the inner to the outer
edge of the contour) and its opacity. The canvas previews every change; OK is one undo step, on the
active layer or on a new layer just above it. Colours start from the primary and secondary colours.

## Text: fonts and artistic layouts

The **Text** tool's options bar picks the font (the system's fonts plus 15 shipped with the app,
which also work in the browser, where no system font is available), the size, bold, italic,
antialiasing on or off (hard pixel edges for pixel art), alignment, letter spacing and a
"fantasy" setting that tilts, bounces and resizes each letter at random (**Shuffle** draws again).
**Layout** bends the text: an **arc** (up or down), around a **circle** (inside or outside, with
**Fit** spreading it over the whole ring), along a **wave**, a **spiral**, around a **shape**
(ellipse, rectangle, triangle, star, heart) or along a **path you draw**: choose *Drawn path*,
then drag on the canvas and type. The canvas shows the exact result while you type; Ctrl+Enter
finalizes it as one undo step, and recorded scripts replay it with the same font and layout.
Characters a font lacks are borrowed from another font that has them.

### Mail merge from CSV

Use the **Dynamic Text / CSV Zone** tool to place a non-destructive text area on a template. Its
text may reference CSV columns—for example `Binder — {StudentName}` or `{FirstName} {LastName}`.
Click a zone again to edit or delete it, then choose **File > Export > Mail Merge from CSV**. Select
the CSV, an export preset and an output folder; KawaPaint creates one image per row while leaving
the template unchanged. Comma-, semicolon- and tab-delimited files are accepted.

## Transparency: how much Paint.NET code remains

KawaPaint started from Paint.NET 3.36, the last MIT-licensed release, but the code was rewritten
on SkiaSharp and Avalonia rather than ported file by file (the original is built on WinForms and
GDI+). Measured on November 5, 2026 against the original 3.36 sources kept on the
[`3.36pdn`](https://github.com/kawakode/kawapaint/tree/3.36pdn) branch:

| What is counted | Share of KawaPaint's code |
| --- | --- |
| Code copied verbatim (blocks of 3+ identical lines) | **0.2 %** (44 lines) |
| Lines identical to some Paint.NET line, anywhere | 1.5 % |
| Lines at least 70 % similar to some Paint.NET line | 1.8 % |
| Files whose algorithms were ported from Paint.NET | 4.8 % |
| Code written for KawaPaint | **about 95 % or more** |

How to read it:

- **Verbatim blocks** are the clearest measure of copied code. They come almost entirely from the
  Perlin noise permutation table (`PerlinNoise2D.cs`), the Julia fractal (`Effects.Render.cs`) and
  the `ColorBgra` pixel struct, whose memory layout was kept on purpose.
- **Identical** and **similar lines** are upper bounds: most of them are ordinary C# such as
  `catch (Exception ex)` or `for (int y = 0; y < Height; ++y)` that any C# program would contain.
- **Ported files** are the effects (Artistic, Blur, Distort, Noise, Photo, Render, Stylize),
  Perlin noise, `Surface`, `ColorBgra` and the blend mode list. Their algorithms follow
  Paint.NET's, but the code was rewritten for KawaPaint, so this is an upper bound for code
  *derived from* Paint.NET. Each of these files says so in its header.
- Everything else, including the UI, the `.kwp` format and codecs, history, selections, 3D layers,
  scripting, the plugin system (and the bridge that loads Paint.NET plugins) and every platform
  project, was written for KawaPaint.

The counts cover the 226 tracked source files (`.cs`, `.axaml`, `.js`, `.css`, `.html`, about
24,000 significant lines). Blank lines, comments, braces and trivial lines such as `using` or
`return;` are left out. Rerun the measurement with:

```text
git fetch origin 3.36pdn
python3 tools/measure-pdn-heritage.py
```

## Credits

**KawaPaint** is maintained by Kawa.

**Paint.NET** - Based on Paint.NET 3.36 by Rick Brewster and contributors. See [FORK.TXT](FORK.TXT) for fork rationale.

**Libraries**

- [SkiaSharp](https://github.com/mono/SkiaSharp) - 2D graphics rendering
- [Avalonia](https://github.com/AvaloniaUI/Avalonia) - Cross-platform UI framework
- [Avalonia.Controls.ColorPicker](https://github.com/AvaloniaUI/Avalonia) - Color picker control
- [Avalonia.Themes.Fluent](https://github.com/AvaloniaUI/Avalonia) - Fluent design theme
- [Avalonia.Fonts.Inter](https://github.com/AvaloniaUI/Avalonia) - Inter font package
- [Avalonia.Browser](https://github.com/AvaloniaUI/Avalonia) - WebAssembly browser support

**Fonts** (in [shared/KawaPaint.App/Assets/Fonts](shared/KawaPaint.App/Assets/Fonts), each beside its licence)

- Lora, Abril Fatface, Space Mono, Dancing Script, Bebas Neue, Bangers, Righteous, Orbitron, Monoton, Creepster, Press Start 2P and UnifrakturMaguntia - SIL Open Font License 1.1, from [Google Fonts](https://github.com/google/fonts)
- Permanent Marker - Apache License 2.0, from [Google Fonts](https://github.com/google/fonts)
- Inter - SIL Open Font License 1.1, through Avalonia.Fonts.Inter

**Icons**

- [Lucide](https://lucide.dev) - Toolbox, panel, and menu icons ([shared/KawaPaint.App/Icons.cs](shared/KawaPaint.App/Icons.cs)) are adapted from the Lucide icon set, ISC License (with portions under the MIT-licensed Feather Icons this project forked from). See [Lucide's license](https://github.com/lucide-icons/lucide/blob/main/LICENSE).

## License

KawaPaint is licensed under the MIT License, consistent with Paint.NET 3.36. See LICENSE file for details.
