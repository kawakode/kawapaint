// KawaPaint - applies a ScriptFile's steps to a Document with no UI, no undo stack, and no
// Avalonia in sight. Mirrors what the interactive handlers in MainView.axaml.cs/MainView.Demo.cs
// do for the same action ids, minus everything that only makes sense for a live session (history
// push, canvas repaint, status text).

namespace KawaPaint.Engine.Scripting;

public enum ScriptStepOutcome { Applied, SkippedNotApplicable, SkippedUnknownId, Failed }

public readonly record struct ScriptStepResult(int StepIndex, string Id, ScriptStepOutcome Outcome, string? Message);

public enum ScriptFailurePolicy { ContinueOnError, StopOnError }

public static class ScriptExecutor
{
    /// <summary>
    /// Applies every step in order, mutating <paramref name="doc"/> in place - except image
    /// transforms that produce a whole new Document (rotate, flatten), which is why this takes the
    /// document by ref: the caller's reference is repointed at the new one and the old one disposed.
    /// A step that can't apply to this particular document (e.g. layer.select.2 on a 1-layer image)
    /// is recorded as SkippedNotApplicable and execution continues - a script is written once and
    /// run over files it wasn't necessarily recorded against, so a mismatch here is an expected
    /// outcome, not a bug. <paramref name="policy"/> only governs whether a step actually throwing
    /// (Failed) stops the rest of this document's steps; a skip never does either way.
    /// </summary>
    public static IReadOnlyList<ScriptStepResult> Run(ref Document doc, ScriptFile script,
        ScriptFailurePolicy policy = ScriptFailurePolicy.ContinueOnError)
    {
        var results = new List<ScriptStepResult>(script.Steps.Count);
        int currentLayer = 0;

        for (int i = 0; i < script.Steps.Count; i++)
        {
            ScriptStep step = script.Steps[i];
            try
            {
                var (outcome, message) = ApplyStep(ref doc, ref currentLayer, step);
                results.Add(new ScriptStepResult(i, step.Id, outcome, message));
                if (outcome == ScriptStepOutcome.Failed && policy == ScriptFailurePolicy.StopOnError) break;
            }
            catch (Exception ex)
            {
                results.Add(new ScriptStepResult(i, step.Id, ScriptStepOutcome.Failed, ex.Message));
                if (policy == ScriptFailurePolicy.StopOnError) break;
            }
        }

        return results;
    }

    private static (ScriptStepOutcome, string?) ApplyStep(ref Document doc, ref int currentLayer, ScriptStep step)
    {
        string id = step.Id;

        switch (id)
        {
            case "image.flipH": DocumentOps.FlipHorizontal(doc); return Ok();
            case "image.flipV": DocumentOps.FlipVertical(doc); return Ok();

            case "image.rotateCW":
            case "image.rotateCCW":
            {
                var rotated = DocumentOps.Rotate90(doc, id == "image.rotateCW");
                doc.Dispose();
                doc = rotated;
                currentLayer = Math.Clamp(currentLayer, 0, doc.LayerCount - 1);
                return Ok();
            }

            case "image.rotate180": DocumentOps.Rotate180(doc); return Ok();

            case "image.rotate":
            {
                if (step.Args.Count < 1) return Skip("missing rotation angle");
                var turned = DocumentOps.Rotate(doc, step.Args[0], step.Args.Count < 2 || step.Args[1] != 0);
                doc.Dispose();
                doc = turned;
                currentLayer = Math.Clamp(currentLayer, 0, doc.LayerCount - 1);
                return Ok();
            }

            case "image.flatten":
                if (doc.LayerCount <= 1) return Skip("already a single layer");
                var flattened = DocumentOps.Flatten(doc);
                doc.Dispose();
                doc = flattened;
                currentLayer = 0;
                return Ok();

            case "layer.add":
                doc.AddLayer();
                currentLayer = doc.LayerCount - 1;
                return Ok();

            case "layer.delete":
                if (doc.LayerCount <= 1) return Skip("can't delete the only layer");
                if (!InRange(currentLayer, doc)) return Skip("no current layer");
                doc.RemoveLayerAt(currentLayer);
                currentLayer = Math.Clamp(currentLayer, 0, doc.LayerCount - 1);
                return Ok();

            case "image.removeBackground":
            {
                if (!InRange(currentLayer, doc)) return Skip("no current layer");
                var surface = doc.Layers[currentLayer].Surface;
                var cut = BackgroundRemoval.Compute(surface);
                if (cut.IsEmpty) return Skip("no subject stands out");
                cut.ApplyTo(surface);
                doc.Layers[currentLayer].LiveModel = null;
                return Ok();
            }

            case "layer.duplicate":
                if (!InRange(currentLayer, doc)) return Skip("no current layer");
                var dup = doc.Layers[currentLayer].Clone();
                doc.InsertLayer(currentLayer + 1, dup);
                currentLayer++;
                return Ok();

            case "layer.mergeDown":
                if (currentLayer <= 0 || !InRange(currentLayer, doc)) return Skip("nothing below to merge into");
                var above = doc.Layers[currentLayer];
                var below = doc.Layers[currentLayer - 1];
                LayerOps.MergeInto(below, above);
                doc.RemoveLayer(above);
                currentLayer--;
                return Ok();

            case "image.crop":
            {
                if (step.Args.Count < 4) return Skip("missing crop bounds");
                int x = (int)step.Args[0], y = (int)step.Args[1];
                int width = (int)step.Args[2], height = (int)step.Args[3];
                if (width <= 0 || height <= 0 || x < 0 || y < 0 ||
                    x + (long)width > doc.Width || y + (long)height > doc.Height)
                    return Skip("crop bounds are outside this document");
                var cropped = DocumentOps.Crop(doc, x, y, width, height);
                doc.Dispose();
                doc = cropped;
                currentLayer = Math.Clamp(currentLayer, 0, doc.LayerCount - 1);
                return Ok();
            }

            case "image.autocrop":
            {
                if (DocumentOps.TrimBounds(doc) is not { } content) return Skip("the image is fully transparent");
                var (x, y, width, height) = content;
                if (width == doc.Width && height == doc.Height) return Ok();
                var trimmed = DocumentOps.Crop(doc, x, y, width, height);
                doc.Dispose();
                doc = trimmed;
                currentLayer = Math.Clamp(currentLayer, 0, doc.LayerCount - 1);
                return Ok();
            }

            case "layer.rename":
                if (!InRange(currentLayer, doc)) return Skip("no current layer");
                if (step.StringArgs.Count < 1 || string.IsNullOrWhiteSpace(step.StringArgs[0]))
                    return Skip("missing layer name");
                doc.Layers[currentLayer].Name = step.StringArgs[0].Trim();
                return Ok();

            case "text.draw":
                if (!InRange(currentLayer, doc)) return Skip("no current layer");
                if (step.Args.Count < 4 || step.StringArgs.Count < 1) return Skip("missing text arguments");
            {
                // An optional second string carries the full TextStyle (font, layout...); the size
                // argument stays authoritative so older scripts and hand edits keep working.
                var style = step.StringArgs.Count > 1 ? Text.TextStyle.Parse(step.StringArgs[1]) : new Text.TextStyle();
                style.Size = (float)step.Args[2];
                Text.StyledText.Draw(doc.Layers[currentLayer].Surface, step.StringArgs[0],
                    (float)step.Args[0], (float)step.Args[1], style,
                    ColorBgra.FromUInt32(checked((uint)step.Args[3])));
            }
                return Ok();

            case "layer.up":
            case "layer.down":
            {
                if (!InRange(currentLayer, doc)) return Skip("no current layer");
                int to = currentLayer + (id == "layer.up" ? 1 : -1);
                if (to < 0 || to >= doc.LayerCount) return Skip("already at that end");
                doc.MoveLayer(currentLayer, to);
                currentLayer = to;
                return Ok();
            }

            default:
                if (TrySplit(id, "layer.select.", out string arg) && int.TryParse(arg, out int sel))
                {
                    if (!InRange(sel, doc)) return Skip($"no layer {sel} in this document");
                    currentLayer = sel;
                    return Ok();
                }

                if (TrySplit(id, "layer.visible.", out arg))
                {
                    string[] parts = arg.Split('.');
                    if (parts.Length == 2 && int.TryParse(parts[0], out int vi) && InRange(vi, doc))
                    {
                        doc.Layers[vi].Visible = parts[1] == "1";
                        return Ok();
                    }
                    return Skip("layer index out of range");
                }

                if (TrySplit(id, "layer.reorder.", out arg))
                {
                    string[] parts = arg.Split('.');
                    if (parts.Length == 2 && int.TryParse(parts[0], out int from) && int.TryParse(parts[1], out int to2)
                        && InRange(from, doc) && to2 >= 0 && to2 < doc.LayerCount)
                    {
                        doc.MoveLayer(from, to2);
                        if (currentLayer == from) currentLayer = to2;
                        return Ok();
                    }
                    return Skip("layer index out of range");
                }

                if (TrySplit(id, "layer.blend.", out arg))
                {
                    if (!Enum.TryParse<BlendMode>(arg, out var mode)) return Skip("unknown blend mode");
                    if (!InRange(currentLayer, doc)) return Skip("no current layer");
                    doc.Layers[currentLayer].BlendMode = mode;
                    return Ok();
                }

                if (TrySplit(id, "layer.opacity.", out arg))
                {
                    if (!byte.TryParse(arg, out byte opacity)) return Skip("invalid opacity");
                    if (!InRange(currentLayer, doc)) return Skip("no current layer");
                    doc.Layers[currentLayer].Opacity = opacity;
                    return Ok();
                }

                if (TrySplit(id, "effect.", out string tag))
                {
                    if (!InRange(currentLayer, doc)) return Skip("no current layer");
                    var effect = ScriptEffects.Build(tag, step.Args, step.StringArgs);
                    if (effect is null) return Unknown();
                    effect.Apply(doc.Layers[currentLayer].Surface);
                    return Ok();
                }

                return Unknown();
        }

        static bool InRange(int index, Document d) => index >= 0 && index < d.LayerCount;
        static bool TrySplit(string s, string prefix, out string rest)
        {
            if (s.StartsWith(prefix, StringComparison.Ordinal)) { rest = s[prefix.Length..]; return true; }
            rest = "";
            return false;
        }
        static (ScriptStepOutcome, string?) Ok() => (ScriptStepOutcome.Applied, null);
        static (ScriptStepOutcome, string?) Skip(string why) => (ScriptStepOutcome.SkippedNotApplicable, why);
        static (ScriptStepOutcome, string?) Unknown() => (ScriptStepOutcome.SkippedUnknownId, null);
    }
}
