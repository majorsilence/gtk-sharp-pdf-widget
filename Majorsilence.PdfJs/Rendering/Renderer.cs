/* Copyright 2012 Mozilla Foundation
 *
 * Licensed under the Apache License, Version 2.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.apache.org/licenses/LICENSE-2.0
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 *
 * Ported from JavaScript to C# and modified; see NOTICE.md.
 */

using Majorsilence.PdfJs.Core;
using Majorsilence.PdfJs.Fonts;
using Majorsilence.PdfJs.Forms;
using Majorsilence.PdfJs.Graphics;
using Majorsilence.PdfJs.Images;
using SkiaSharp;

namespace Majorsilence.PdfJs.Rendering;

/// <summary>Runs content streams, drawing them on a canvas or collecting their text.</summary>
internal sealed partial class Renderer : IDisposable
{
    private const int MaxDepth = 24;
    private const int MaxOperands = 64;
    private const int MaxTileSize = 3000;

    private readonly RenderContext context;
    private SKCanvas canvas;
    private readonly int width, height;
    private readonly List<TextCharacter>? text;
    private readonly Stack<GraphicsState> saved = new();
    private readonly Stack<(bool Visible, (string? Stream, int Id)? Outer)> markedContent = new();

    // The number that the structure tree knows what is being drawn by, which only counts within its form.
    private (string? Stream, int Id)? content;
    private string? contentStream;
    private readonly Dictionary<(object, SKColor, int, int), SKImage?> tiles = new();
    private readonly int depthOffset;

    private GraphicsState state = new();
    private SKMatrix baseMatrix;
    private SKPathBuilder path = new();
    private SKPoint current;
    private bool hasPoint;
    private SKPathFillType? pendingClip;
    private SKPathBuilder? textClip;
    private SKMatrix textMatrix = SKMatrix.Identity, lineMatrix = SKMatrix.Identity;
    private int depth, hidden;
    private bool opaque;
    private int layers;
    private KnockoutGroup? knockout;

    /// <param name="context">What the document's pages share.</param>
    /// <param name="canvas">What to draw on. Its matrix takes the content's coordinates to pixels.</param>
    /// <param name="width">The width of the canvas in pixels.</param>
    /// <param name="height">The height of the canvas in pixels.</param>
    /// <param name="text">Where to put the text. If this is given, nothing is drawn.</param>
    /// <param name="depth">How deeply this is nested in others.</param>
    /// <param name="opaque">Whether nothing of the canvas is transparent.</param>
    public Renderer(RenderContext context, SKCanvas canvas, int width, int height, List<TextCharacter>? text = null, int depth = 0, bool opaque = false)
    {
        this.opaque = opaque;
        this.context = context;
        this.canvas = canvas;
        this.width = width;
        this.height = height;
        this.text = text;
        depthOffset = depth;
        baseMatrix = canvas.TotalMatrix;
    }

    private XRef XRef => context.XRef;
    private bool Skips => hidden > 0 || text is not null;

    public void Dispose()
    {
        path.Dispose();
        textClip?.Dispose();
        foreach (var tile in tiles.Values) tile?.Dispose();
    }

    /// <summary>Where to note the images, when reading the text.</summary>
    public List<PlacedImage>? Images { get; init; }

    /// <summary>Whether an exception came from bad content, which is skipped, rather than from a bug or a lack of memory.</summary>
    public static bool IsContentError(Exception ex) =>
        XRef.IsRecoverable(ex) || ex is IndexOutOfRangeException or ArgumentException or OverflowException or NotSupportedException
            or InvalidOperationException or InvalidCastException;

    public static SKMatrix ToMatrix(double[] m) => new((float)m[0], (float)m[2], (float)m[4], (float)m[1], (float)m[3], (float)m[5], 0, 0, 1);

    private static SKRect ToRect(double[] r) => new SKRect((float)r[0], (float)r[1], (float)r[2], (float)r[3]).Standardized;

    /// <summary>Draws a page's contents, then its annotations.</summary>
    public void DrawPage(Dict page)
    {
        var contents = page.Get("Contents");
        var streams = contents is List<object?> list
            ? list.Select(item => Try(() => XRef.FetchIfRef(item) as BaseStream)).OfType<BaseStream>().ToList()
            : contents is BaseStream single ? [single] : [];
        if (streams.Count > 0)
        {
            foreach (var stream in streams) stream.Reset();
            Execute(new StreamsSequenceStream(streams), page.GetDict("Resources") ?? new Dict(XRef));
        }

        state = new GraphicsState();
        foreach (var item in page.Get("Annots") as List<object?> ?? [])
        {
            try
            {
                if (XRef.FetchIfRef(item) is Dict annotation) DrawAnnotation(annotation);
            }
            catch (Exception ex) when (IsContentError(ex))
            {
                context.Log?.Invoke($"Annotation: {ex.Message}");
            }
        }
    }

    private T? Try<T>(Func<T?> read) where T : class
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (IsContentError(ex))
        {
            context.Log?.Invoke(ex.Message);
            return null;
        }
    }

    private void DrawAnnotation(Dict annotation)
    {
        const int hiddenFlag = 2, noView = 32;
        if ((annotation.GetInt("F") & (hiddenFlag | noView)) != 0 || annotation.GetName("Subtype") == "Popup") return;
        if (!context.Layers.IsVisible(annotation.GetRaw("OC"))) return;
        var appearance = annotation.GetDict("AP")?.Get("N");
        bool isField = annotation.GetName("Subtype") == "Widget";
        if (appearance is Dict states)
        {
            string? name = annotation.GetName("AS");
            if (name is null && isField && new FormField(XRef, annotation, null) is { IsOn: var on } field) name = on ? field.OnState : "Off";
            appearance = name is null ? null : states.Get(name);
        }

        // Signatures, and buttons that have an appearance, are left as they are.
        if (isField && (annotation.GetDict("AP")?.Get("N") is null || (context.NeedsAppearances && context.CanRedraw(annotation))))
            appearance = context.GetFieldAppearance(annotation);
        if (appearance is null && annotation.GetDict("AP") is null && annotation.GetName("Subtype") == "FreeText") appearance = context.GetTextAppearance(annotation);
        if (appearance is null && !isField && annotation.GetDict("AP") is null)
        {
            DrawPlainAnnotation(annotation);
            return;
        }

        if (appearance is not BaseStream form || !annotation.TryGetNumbers("Rect", 4, out var r)) return;

        // Fit the appearance's box, after its own matrix, into the rectangle.
        var rect = ToRect(r);
        var box = form.Dict!.TryGetNumbers("BBox", 4, out var b) ? ToRect(b) : new SKRect(0, 0, rect.Width, rect.Height);
        if (form.Dict.TryGetNumbers("Matrix", 6, out var m)) box = ToMatrix(m).MapRect(box);
        if (box.Width <= 0 || box.Height <= 0) return;
        float scaleX = rect.Width / box.Width, scaleY = rect.Height / box.Height;
        Save();
        canvas.Concat(new SKMatrix(scaleX, 0, rect.Left - box.Left * scaleX, 0, scaleY, rect.Top - box.Top * scaleY, 0, 0, 1));
        // Highlights are meant to let the text below them show.
        if (annotation.GetName("Subtype") == "Highlight" && !form.Dict.Has("Group")) state.Blend = SKBlendMode.Multiply;
        try
        {
            DrawForm(form, new Dict(XRef), state.Blend != SKBlendMode.SrcOver);
        }
        finally
        {
            Restore(saved.Count - 1);
        }
    }

    private void Save()
    {
        canvas.Save();
        saved.Push(state);
        state = state.Clone();
    }

    private void Restore(int count)
    {
        while (saved.Count > count)
        {
            canvas.Restore();
            state = saved.Pop();
        }
    }

    /// <summary>Runs a content stream. The state is put back to what it was at the end.</summary>
    public void Execute(BaseStream stream, Dict resources)
    {
        if (depth + depthOffset >= MaxDepth) throw new PdfFormatException("Content is nested too deeply");
        // Something that draws itself would otherwise multiply the work at each level.
        object id = RenderContext.GetKey(stream);
        if (!context.Active.Add(id)) throw new PdfFormatException("Content contains itself");
        depth++;
        int floor = saved.Count, marks = markedContent.Count;
        Save();
        var outerPath = path;
        path = new SKPathBuilder();
        var (outerText, outerLine, outerClip) = (textMatrix, lineMatrix, textClip);
        textClip = null;
        try
        {
            Run(stream, resources, floor + 1);
        }
        finally
        {
            path.Dispose();
            path = outerPath;
            textClip?.Dispose();
            (textMatrix, lineMatrix, textClip) = (outerText, outerLine, outerClip);
            while (markedContent.Count > marks) EndMarkedContent();
            Restore(floor);
            context.Active.Remove(id);
            depth--;
        }
    }

    private void Run(BaseStream stream, Dict resources, int floor)
    {
        var parser = new Parser(new Lexer(stream, Operators.KnownCommands), XRef);
        var operands = new List<object?>();
        int errors = 0;
        while (true)
        {
            object? obj;
            try
            {
                obj = parser.GetObj();
            }
            catch (PdfFormatException ex) when (ex is not ParserEofException && ++errors < 1000)
            {
                continue;
            }
            catch (ParserEofException)
            {
                return;
            }

            if (ReferenceEquals(obj, Primitives.Eof)) return;
            if (obj is not Cmd cmd)
            {
                if (operands.Count < MaxOperands) operands.Add(obj);
                continue;
            }

            if (!Operators.Map.TryGetValue(cmd.Value, out var info)) continue; // Keep the operands, as upstream does.
            if (!info.VariableArgs && cmd.Value is not "EI")
            {
                if (operands.Count > info.NumArgs) operands.RemoveRange(0, operands.Count - info.NumArgs);
                if (operands.Count < info.NumArgs)
                {
                    operands.Clear();
                    continue;
                }
            }

            try
            {
                RunOperator(cmd.Value, operands, resources, floor);
            }
            catch (Exception ex) when (IsContentError(ex))
            {
                context.Log?.Invoke($"{cmd.Value}: {ex.GetType().Name} {ex.Message}");
            }

            operands.Clear();
        }
    }

    private void RunOperator(string name, List<object?> operands, Dict resources, int floor)
    {
        double N(int index) => Primitives.ToNumber(XRef.FetchIfRef(operands[index]));
        float F(int index) => (float)N(index);
        switch (name)
        {
            // Graphics state
            case "q":
                Save();
                break;
            case "Q":
                if (saved.Count > floor) Restore(saved.Count - 1);
                break;
            case "cm":
                canvas.Concat(new SKMatrix(F(0), F(2), F(4), F(1), F(3), F(5), 0, 0, 1));
                break;
            case "w":
                state.LineWidth = Math.Abs(N(0));
                break;
            case "J":
                state.Cap = ToCap((int)N(0));
                break;
            case "j":
                state.Join = ToJoin((int)N(0));
                break;
            case "M":
                state.MiterLimit = N(0);
                break;
            case "d":
                SetDash(operands[0], N(1));
                break;
            case "gs":
                if (operands[0] is Name key && Resource(resources, "ExtGState", key) is Dict settings) ApplySettings(settings);
                break;

            // Paths
            case "m":
                path.MoveTo(current = new SKPoint(F(0), F(1)));
                hasPoint = true;
                break;
            case "l":
                // A path that starts without a point begins at the first one.
                if (!hasPoint) path.MoveTo(new SKPoint(F(0), F(1)));
                hasPoint = true;
                path.LineTo(current = new SKPoint(F(0), F(1)));
                break;
            case "c":
                path.CubicTo(new SKPoint(F(0), F(1)), new SKPoint(F(2), F(3)), current = new SKPoint(F(4), F(5)));
                break;
            case "v":
                path.CubicTo(current, new SKPoint(F(0), F(1)), current = new SKPoint(F(2), F(3)));
                break;
            case "y":
                path.CubicTo(new SKPoint(F(0), F(1)), new SKPoint(F(2), F(3)), current = new SKPoint(F(2), F(3)));
                break;
            case "h":
                path.Close();
                break;
            case "re":
                float x = F(0), y = F(1), w = F(2), h = F(3);
                path.MoveTo(x, y);
                path.LineTo(x + w, y);
                path.LineTo(x + w, y + h);
                path.LineTo(x, y + h);
                path.Close();
                current = new SKPoint(x, y);
                hasPoint = true;
                break;
            case "S": PaintPath(null, true); break;
            case "s": path.Close(); PaintPath(null, true); break;
            case "f" or "F": PaintPath(SKPathFillType.Winding, false); break;
            case "f*": PaintPath(SKPathFillType.EvenOdd, false); break;
            case "B": PaintPath(SKPathFillType.Winding, true); break;
            case "B*": PaintPath(SKPathFillType.EvenOdd, true); break;
            case "b": path.Close(); PaintPath(SKPathFillType.Winding, true); break;
            case "b*": path.Close(); PaintPath(SKPathFillType.EvenOdd, true); break;
            case "n": PaintPath(null, false); break;
            case "W": pendingClip = SKPathFillType.Winding; break;
            case "W*": pendingClip = SKPathFillType.EvenOdd; break;

            // Colors
            case "g": SetDeviceColor(ColorSpace.Gray, operands, false); break;
            case "G": SetDeviceColor(ColorSpace.Gray, operands, true); break;
            case "rg": SetDeviceColor(ColorSpace.Rgb, operands, false); break;
            case "RG": SetDeviceColor(ColorSpace.Rgb, operands, true); break;
            case "k": SetDeviceColor(ColorSpace.Cmyk, operands, false); break;
            case "K": SetDeviceColor(ColorSpace.Cmyk, operands, true); break;
            case "cs" or "CS":
                var space = ColorSpace.Parse(XRef, operands[0], resources);
                SetInk(name == "CS", new Ink(space, ToColor(space, space.InitialColor)));
                break;
            case "sc" or "scn": SetColor(operands, resources, false); break;
            case "SC" or "SCN": SetColor(operands, resources, true); break;
            case "sh":
                if (Skips || operands[0] is not Name shadingName) break;
                DrawShading(Resource(resources, "Shading", shadingName), resources);
                break;

            // Text
            case "BT":
                textMatrix = lineMatrix = SKMatrix.Identity;
                break;
            case "ET":
                EndText();
                break;
            case "Tc": state.CharSpacing = N(0); break;
            case "Tw": state.WordSpacing = N(0); break;
            case "Tz": state.HorizontalScale = N(0) / 100; break;
            case "TL": state.Leading = N(0); break;
            case "Ts": state.Rise = N(0); break;
            case "Tr": state.TextMode = (int)N(0); break;
            case "Tf":
                state.FontSize = N(1);
                state.Font = operands[0] is Name fontName && Resource(resources, "Font", fontName) is Dict font
                    ? context.GetFont(font)
                    : context.GetFont(context.GetStandardFont("Helvetica"));
                break;
            case "Td": MoveText(N(0), N(1)); break;
            case "TD":
                state.Leading = -N(1);
                MoveText(N(0), N(1));
                break;
            case "Tm":
                textMatrix = lineMatrix = new SKMatrix(F(0), F(2), F(4), F(1), F(3), F(5), 0, 0, 1);
                break;
            case "T*": MoveText(0, -state.Leading); break;
            case "Tj": ShowText(operands, resources); break;
            case "TJ": ShowText(XRef.FetchIfRef(operands[0]) as List<object?> ?? operands, resources); break;
            case "'":
                MoveText(0, -state.Leading);
                ShowText(operands, resources);
                break;
            case "\"":
                state.WordSpacing = N(0);
                state.CharSpacing = N(1);
                MoveText(0, -state.Leading);
                ShowText([operands[2]], resources);
                break;
            case "d1":
                state.ColorsFixed = true;
                break;

            // Objects
            case "Do":
                if (operands[0] is Name objectName && Resource(resources, "XObject", objectName) is BaseStream xobject)
                    DrawXObject(xobject, resources);
                break;
            case "EI":
                if (operands is [.., BaseStream inline]) ShowImage(inline, resources, false);
                break;

            // Marked content
            case "BMC":
                markedContent.Push((true, content));
                break;
            case "BDC":
                object? group = operands[1] is Name property ? resources.GetDict("Properties")?.GetRaw(property.Value) : operands[1];
                bool visible = !Primitives.IsName(operands[0], "OC") || context.Layers.IsVisible(group);
                markedContent.Push((visible, content));
                if ((group is Ref list ? context.XRef.Fetch(list) : group) is Dict marks && marks.Get("MCID") is int number) content = (contentStream, number);
                if (!visible) hidden++;
                break;
            case "EMC":
                EndMarkedContent();
                break;
        }
    }

    private void EndMarkedContent()
    {
        if (!markedContent.TryPop(out var mark)) return;
        if (!mark.Visible) hidden--;
        content = mark.Outer;
    }

    private static object? Resource(Dict resources, string category, Name name) => resources.GetDict(category)?.Get(name.Value);

    private static SKStrokeCap ToCap(int value) => value switch { 1 => SKStrokeCap.Round, 2 => SKStrokeCap.Square, _ => SKStrokeCap.Butt };
    private static SKStrokeJoin ToJoin(int value) => value switch { 1 => SKStrokeJoin.Round, 2 => SKStrokeJoin.Bevel, _ => SKStrokeJoin.Miter };

    private void SetDash(object? value, double phase)
    {
        var dash = (XRef.FetchIfRef(value) as List<object?> ?? []).ConvertAll(v => (float)Math.Abs(Primitives.ToNumber(XRef.FetchIfRef(v))));
        if (dash.TrueForAll(d => d == 0)) dash.Clear();
        if (dash.Count % 2 != 0) dash.AddRange(dash.ToArray());
        state.Dash = dash.ToArray();
        state.DashPhase = (float)phase;
    }

    private static SKColor ToColor(ColorSpace space, ReadOnlySpan<double> values)
    {
        Span<byte> rgb = stackalloc byte[3];
        space.ToRgb(values, rgb);
        return new SKColor(rgb[0], rgb[1], rgb[2]);
    }

    private void SetInk(bool stroke, Ink ink)
    {
        if (state.ColorsFixed) return;
        if (stroke) state.Stroke = ink;
        else state.Fill = ink;
    }

    private double[] Numbers(List<object?> operands, int count)
    {
        var values = new double[count];
        for (int i = 0; i < Math.Min(count, operands.Count); i++) values[i] = Primitives.ToNumber(XRef.FetchIfRef(operands[i]));
        return values;
    }

    private void SetDeviceColor(ColorSpace space, List<object?> operands, bool stroke) =>
        SetInk(stroke, new Ink(space, ToColor(space, Numbers(operands, space.Components))));

    private void SetColor(List<object?> operands, Dict resources, bool stroke)
    {
        var space = (stroke ? state.Stroke : state.Fill).Space;
        if (space is PatternSpace pattern)
        {
            if (operands is not [.., Name name]) return;
            var color = pattern.Underlying is { } under ? ToColor(under, Numbers(operands, under.Components)) : SKColors.Black;
            SetInk(stroke, new Ink(space, color, Resource(resources, "Pattern", name)));
            return;
        }

        if (operands.Count > 0) SetInk(stroke, new Ink(space, ToColor(space, Numbers(operands, space.Components))));
    }

    private void ApplySettings(Dict settings)
    {
        foreach (string key in settings.Keys)
        {
            var value = settings.Get(key);
            switch (key)
            {
                case "LW": state.LineWidth = Math.Abs(Primitives.ToNumber(value, 1)); break;
                case "LC": state.Cap = ToCap((int)Primitives.ToNumber(value)); break;
                case "LJ": state.Join = ToJoin((int)Primitives.ToNumber(value)); break;
                case "ML": state.MiterLimit = Primitives.ToNumber(value, 10); break;
                case "D" when value is List<object?> { Count: 2 } dash:
                    SetDash(dash[0], Primitives.ToNumber(XRef.FetchIfRef(dash[1])));
                    break;
                case "Font" when value is List<object?> { Count: 2 } font && XRef.FetchIfRef(font[0]) is Dict fontDict:
                    state.Font = context.GetFont(fontDict);
                    state.FontSize = Primitives.ToNumber(XRef.FetchIfRef(font[1]));
                    break;
                case "CA": state.StrokeAlpha = Math.Clamp(Primitives.ToNumber(value, 1), 0, 1); break;
                case "ca": state.FillAlpha = Math.Clamp(Primitives.ToNumber(value, 1), 0, 1); break;
                case "BM":
                    var names = value is List<object?> list ? list.ConvertAll(XRef.FetchIfRef) : [value];
                    state.Blend = names.OfType<Name>().Select(n => ToBlendMode(n.Value)).FirstOrDefault(b => b is not null) ?? SKBlendMode.SrcOver;
                    break;
                case "TR" when !settings.Has("TR2"):
                case "TR2":
                    state.Transfer = CreateTransfer(value);
                    break;
                case "SMask":
                    if (value is Dict mask)
                    {
                        // The mask is placed by the matrix in effect now, but may never be needed.
                        var matrix = canvas.TotalMatrix;
                        state.Mask = text is not null ? null : new Lazy<SoftMask?>(() => Try(() => CreateSoftMask(mask, matrix)));
                    }
                    else
                    {
                        state.Mask = null;
                    }

                    break;
            }
        }
    }

    private SKColorFilter? CreateTransfer(object? value)
    {
        // There is one function for all colors, or one for each.
        var items = value as List<object?> is { Count: >= 3 } list ? list.ConvertAll(XRef.FetchIfRef) : [value];
        if (items.TrueForAll(item => item is null or Name)) return null;
        var tables = items.Take(3).Select(item => CreateTable(item is null or Name ? null : PdfFunction.Parse(XRef, item))).ToArray();
        var alpha = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
        return SKColorFilter.CreateTable(alpha, tables[0], tables[^1] == tables[0] ? tables[0] : tables[1], tables[^1]);
    }

    private static byte[] CreateTable(PdfFunction? function)
    {
        var table = new byte[256];
        Span<double> result = stackalloc double[Math.Max(1, function?.Outputs ?? 1)];
        for (int i = 0; i < 256; i++)
        {
            result[0] = i / 255.0;
            function?.Evaluate([i / 255.0], result);
            table[i] = (byte)Math.Clamp(result[0] * 255 + 0.5, 0, 255);
        }

        return table;
    }

    private static SKBlendMode? ToBlendMode(string name) => name switch
    {
        "Normal" or "Compatible" => SKBlendMode.SrcOver,
        "Multiply" => SKBlendMode.Multiply,
        "Screen" => SKBlendMode.Screen,
        "Overlay" => SKBlendMode.Overlay,
        "Darken" => SKBlendMode.Darken,
        "Lighten" => SKBlendMode.Lighten,
        "ColorDodge" => SKBlendMode.ColorDodge,
        "ColorBurn" => SKBlendMode.ColorBurn,
        "HardLight" => SKBlendMode.HardLight,
        "SoftLight" => SKBlendMode.SoftLight,
        "Difference" => SKBlendMode.Difference,
        "Exclusion" => SKBlendMode.Exclusion,
        "Hue" => SKBlendMode.Hue,
        "Saturation" => SKBlendMode.Saturation,
        "Color" => SKBlendMode.Color,
        "Luminosity" => SKBlendMode.Luminosity,
        _ => null
    };

    private SoftMask? CreateSoftMask(Dict dict, SKMatrix matrix)
    {
        if (dict.Get("G") is not BaseStream group) return null;
        bool luminosity = dict.GetName("S") == "Luminosity";
        var function = dict.Get("TR") is { } tr and not Name ? PdfFunction.Parse(XRef, tr) : null;
        var transfer = CreateTable(function);
        var backdrop = SKColors.Black;
        if (luminosity && dict.Has("BC") && group.Dict!.GetDict("Group")?.GetRaw("CS") is { } cs)
        {
            var space = ColorSpace.Parse(XRef, cs, group.Dict.GetDict("Resources"));
            if (dict.TryGetNumbers("BC", space.Components, out var color)) backdrop = ToColor(space, color);
        }

        bool coversAll = transfer[luminosity ? Luminance(backdrop.Red, backdrop.Green, backdrop.Blue) : 0] != 0;
        var bounds = new SKRectI(0, 0, width, height);
        if (!coversAll && group.Dict!.TryGetNumbers("BBox", 4, out var box))
        {
            var full = group.Dict.TryGetNumbers("Matrix", 6, out var own) ? SKMatrix.Concat(matrix, ToMatrix(own)) : matrix;
            var area = full.MapRect(ToRect(box));
            if (!area.IntersectsWith(bounds)) return new SoftMask(Solid(0), new SKRectI(0, 0, 1, 1), false);
            area.Intersect(bounds);
            bounds = SKRectI.Ceiling(area, true);
            bounds.Intersect(new SKRectI(0, 0, width, height));
        }

        using var surface = CreateSurface(bounds.Width, bounds.Height);
        surface.Canvas.Clear(luminosity ? backdrop : SKColors.Transparent);
        surface.Canvas.SetMatrix(SKMatrix.Concat(SKMatrix.CreateTranslation(-bounds.Left, -bounds.Top), matrix));
        using (var renderer = new Renderer(context, surface.Canvas, bounds.Width, bounds.Height, null, depth + depthOffset + 1))
            renderer.DrawForm(group, new Dict(XRef), false, asMask: true);

        using var pixmap = surface.PeekPixels();
        var pixels = pixmap.GetPixelSpan<byte>();
        var alpha = new byte[bounds.Width * bounds.Height];
        for (int y = 0, i = 0; y < bounds.Height; y++)
        {
            var row = pixels.Slice(y * pixmap.RowBytes, bounds.Width * 4);
            for (int x = 0; x < row.Length; x += 4, i++)
                alpha[i] = transfer[luminosity ? Luminance(row[x + 2], row[x + 1], row[x]) : row[x + 3]];
        }

        return new SoftMask(SKImage.FromPixelCopy(new SKImageInfo(bounds.Width, bounds.Height, SKColorType.Alpha8, SKAlphaType.Premul), alpha),
            bounds, coversAll);
    }

    private static int Luminance(int r, int g, int b) => (r * 77 + g * 151 + b * 28) >> 8;

    private static SKImage Solid(byte alpha) =>
        SKImage.FromPixelCopy(new SKImageInfo(1, 1, SKColorType.Alpha8, SKAlphaType.Premul), new[] { alpha });

    public static SKSurface CreateSurface(int width, int height) =>
        SKSurface.Create(new SKImageInfo(Math.Max(1, width), Math.Max(1, height), SKColorType.Bgra8888, SKAlphaType.Premul))
        ?? throw new InvalidOperationException("Could not create a drawing surface");

    // Everything that counts as one object is drawn between these two, so that the soft mask applies to it as a whole.
    private bool BeginObject()
    {
        if (state.Mask?.Value is not { } mask) return false;
        canvas.Save();
        if (!mask.CoversAll)
        {
            var matrix = canvas.TotalMatrix;
            canvas.ResetMatrix();
            canvas.ClipRect(mask.Bounds);
            canvas.SetMatrix(matrix);
        }

        using var paint = new SKPaint { BlendMode = state.Blend };
        canvas.SaveLayer(paint);
        layers++;
        return true;
    }

    private void EndObject(bool began)
    {
        if (!began) return;
        var mask = state.Mask!.Value!;
        using var paint = new SKPaint { BlendMode = SKBlendMode.DstIn };
        canvas.ResetMatrix();
        canvas.DrawImage(mask.Image, mask.Bounds.Left, mask.Bounds.Top, SKSamplingOptions.Default, paint);
        canvas.Restore();
        canvas.Restore();
        layers--;
    }

    /// <summary>Creates the paint for the current color or pattern, or null if it paints nothing.</summary>
    private SKPaint? CreatePaint(bool stroke, bool inLayer)
    {
        var ink = stroke ? state.Stroke : state.Fill;
        double alpha = stroke ? state.StrokeAlpha : state.FillAlpha;
        var paint = new SKPaint
        {
            IsAntialias = true,
            Color = ink.Color.WithAlpha((byte)(alpha * 255 + 0.5)),
            BlendMode = inLayer ? SKBlendMode.SrcOver : state.Blend
        };

        paint.ColorFilter = state.Transfer;
        if (ink.Space is PatternSpace)
        {
            var shader = Try(() => CreatePatternShader(ink));
            if (shader is null)
            {
                paint.Dispose();
                return null;
            }

            paint.Color = SKColors.Black.WithAlpha(paint.Color.Alpha);
            paint.Shader = shader;
        }

        if (!stroke) return paint;
        paint.Style = SKPaintStyle.Stroke;
        paint.StrokeCap = state.Cap;
        paint.StrokeJoin = state.Join;
        paint.StrokeMiter = (float)Math.Max(1, state.MiterLimit);
        // Lines are never thinner than a pixel, which is what a width of zero means to Skia.
        var m = canvas.TotalMatrix;
        double scale = Math.Sqrt(Math.Abs((double)m.ScaleX * m.ScaleY - (double)m.SkewX * m.SkewY));
        paint.StrokeWidth = state.LineWidth * scale < 1 ? 0 : (float)state.LineWidth;
        if (state.Dash.Length > 0) paint.PathEffect = SKPathEffect.CreateDash(state.Dash, state.DashPhase);
        return paint;
    }

    private SKShader? CreatePatternShader(Ink ink)
    {
        var stream = ink.Pattern as BaseStream;
        if ((ink.Pattern as Dict ?? stream?.Dict) is not { } dict) return null;
        if (!canvas.TotalMatrix.TryInvert(out var inverse)) return null;
        var matrix = dict.TryGetNumbers("Matrix", 6, out var own) ? SKMatrix.Concat(baseMatrix, ToMatrix(own)) : baseMatrix;
        if (dict.GetInt("PatternType") == 2)
            return Shading.Create(XRef, dict.Get("Shading"), null, SKMatrix.Concat(inverse, matrix), true);
        if (stream is null) return null;

        if (!dict.TryGetNumbers("BBox", 4, out var b)) throw new PdfFormatException("Pattern has no BBox");
        var box = ToRect(b);
        float stepX = (float)Math.Abs(dict.GetNumber("XStep")), stepY = (float)Math.Abs(dict.GetNumber("YStep"));
        if (stepX == 0) stepX = box.Width;
        if (stepY == 0) stepY = box.Height;
        if (box.Width <= 0 || box.Height <= 0) return null;

        // One repeat is drawn at the size it will have on the page.
        double scaleX = Math.Sqrt((double)matrix.ScaleX * matrix.ScaleX + (double)matrix.SkewY * matrix.SkewY);
        double scaleY = Math.Sqrt((double)matrix.SkewX * matrix.SkewX + (double)matrix.ScaleY * matrix.ScaleY);
        // Repeats that are far apart are left out, as most of the tile would be empty.
        int limitX = Math.Max(MaxTileSize, width), limitY = Math.Max(MaxTileSize, height);
        var (modeX, modeY) = (SKShaderTileMode.Repeat, SKShaderTileMode.Repeat);
        if (stepX * scaleX > limitX && box.Width < stepX) (stepX, modeX) = (box.Width, SKShaderTileMode.Decal);
        if (stepY * scaleY > limitY && box.Height < stepY) (stepY, modeY) = (box.Height, SKShaderTileMode.Decal);
        int tileWidth = (int)Math.Clamp(Math.Ceiling(stepX * scaleX - 0.01), 1, limitX);
        int tileHeight = (int)Math.Clamp(Math.Ceiling(stepY * scaleY - 0.01), 1, limitY);
        bool colored = dict.GetInt("PaintType", 1) != 2;
        var key = (RenderContext.GetKey(stream), colored ? SKColor.Empty : ink.Color, tileWidth, tileHeight);
        float toTileX = tileWidth / stepX, toTileY = tileHeight / stepY;
        if (!tiles.TryGetValue(key, out var tile))
        {
            tiles[key] = null; // In case the pattern uses itself.
            tiles[key] = tile = DrawTile(stream, dict, box, stepX, stepY, tileWidth, tileHeight, colored ? null : ink);
        }

        if (tile is null) return null;
        var place = SKMatrix.Concat(SKMatrix.CreateTranslation(box.Left, box.Top), SKMatrix.CreateScale(1 / toTileX, 1 / toTileY));
        return tile.ToShader(modeX, modeY, new SKSamplingOptions(SKFilterMode.Linear),
            SKMatrix.Concat(inverse, SKMatrix.Concat(matrix, place)));
    }

    private SKImage DrawTile(BaseStream stream, Dict dict, SKRect box, float stepX, float stepY, int tileWidth, int tileHeight, Ink? ink)
    {
        using var surface = CreateSurface(tileWidth, tileHeight);
        surface.Canvas.Clear(SKColors.Transparent);
        // Cells that are larger than the step overlap their neighbours.
        int countX = Math.Clamp((int)Math.Ceiling(box.Width / stepX - 0.001), 1, 8), countY = Math.Clamp((int)Math.Ceiling(box.Height / stepY - 0.001), 1, 8);
        for (int j = countY - 1; j >= 0; j--)
        {
            for (int i = countX - 1; i >= 0; i--)
            {
                surface.Canvas.SetMatrix(SKMatrix.Concat(SKMatrix.CreateScale(tileWidth / stepX, tileHeight / stepY),
                    SKMatrix.CreateTranslation(-box.Left - i * stepX, -box.Top - j * stepY)));
                using var renderer = new Renderer(context, surface.Canvas, tileWidth, tileHeight, null, depth + depthOffset + 1);
                if (ink is not null)
                {
                    renderer.state.Fill = renderer.state.Stroke = new Ink(ColorSpace.Rgb, ink.Color);
                    renderer.state.ColorsFixed = true;
                }

                surface.Canvas.Save();
                surface.Canvas.ClipRect(box, SKClipOperation.Intersect, true);
                stream.Reset();
                renderer.Execute(stream, dict.GetDict("Resources") ?? new Dict(XRef));
                surface.Canvas.Restore();
            }
        }

        return surface.Snapshot();
    }

    private void PaintPath(SKPathFillType? fill, bool stroke)
    {
        using var shape = path.Detach();
        hasPoint = false;
        var clip = pendingClip;
        pendingClip = null;
        if (!Skips && (fill is not null || stroke) && !shape.IsEmpty && !canvas.IsClipEmpty)
        {
            if (knockout is not null && fill is not null && stroke)
            {
                // Each of the two replaces what is below it.
                PaintShape(shape, fill, false);
                PaintShape(shape, null, true);
            }
            else
            {
                PaintShape(shape, fill, stroke);
            }
        }

        if (clip is not { } clipRule) return;
        shape.FillType = clipRule;
        canvas.ClipPath(shape, SKClipOperation.Intersect, true);
    }

    private void PaintShape(SKPath shape, SKPathFillType? fill, bool stroke)
    {
        var element = BeginElement(fill is null ? state.StrokeAlpha : state.FillAlpha);
        bool began = BeginObject();
        if (fill is { } rule)
        {
            shape.FillType = rule;
            using var paint = CreatePaint(false, began);
            if (paint is not null) canvas.DrawPath(shape, paint);
        }

        if (stroke)
        {
            using var paint = CreatePaint(true, began);
            if (paint is not null) canvas.DrawPath(shape, paint);
        }

        EndObject(began);
        EndElement(element);
    }

    private void DrawShading(object? shading, Dict resources)
    {
        var element = BeginElement(state.FillAlpha);
        bool began = BeginObject();
        using var shader = Try(() => Shading.Create(XRef, shading, resources, SKMatrix.Identity, false));
        if (shader is not null)
        {
            using var paint = new SKPaint
            {
                Shader = shader, ColorFilter = state.Transfer, IsAntialias = true, BlendMode = began ? SKBlendMode.SrcOver : state.Blend,
                Color = SKColors.Black.WithAlpha((byte)(state.FillAlpha * 255 + 0.5))
            };
            canvas.DrawPaint(paint);
        }

        EndObject(began);
        EndElement(element);
    }

    private void DrawXObject(BaseStream stream, Dict resources)
    {
        var dict = stream.Dict!;
        if (!context.Layers.IsVisible(dict.GetRaw("OC"))) return;
        switch (dict.GetName("Subtype"))
        {
            case "Image":
                ShowImage(stream, resources, true);
                break;
            case "Form" or null:
                DrawForm(stream, resources, false);
                break;
        }
    }

    private void DrawForm(BaseStream stream, Dict outerResources, bool asGroup, bool asMask = false)
    {
        var dict = stream.Dict!;
        int floor = saved.Count;
        Save();
        var outerBase = baseMatrix;
        bool began = false, layer = false, wasOpaque = opaque;
        var outerKnockout = knockout;
        var outerStream = contentStream;
        contentStream = dict.ObjId;
        KnockoutElement? element = null;
        try
        {
            if (dict.TryGetNumbers("Matrix", 6, out var matrix)) canvas.Concat(ToMatrix(matrix));
            if (dict.TryGetNumbers("BBox", 4, out var box)) canvas.ClipRect(ToRect(box), SKClipOperation.Intersect, true);
            baseMatrix = canvas.TotalMatrix;

            var group = dict.GetDict("Group");
            if (!Skips && !asMask && (asGroup || group?.GetName("S") == "Transparency"))
            {
                // A group that is not isolated blends with what is below it, so it can be drawn directly if nothing applies to it as a whole.
                bool isolated = group?.Get("I") is true, knocksOut = group?.Get("K") is true;
                element = BeginElement(state.FillAlpha);
                if (knocksOut || knockout is not null || isolated || asGroup || state.FillAlpha < 1 || state.Blend != SKBlendMode.SrcOver || state.Mask is not null)
                {
                    began = BeginObject();
                    using var paint = new SKPaint
                    {
                        Color = SKColors.Black.WithAlpha((byte)(state.FillAlpha * 255 + 0.5)),
                        BlendMode = began ? SKBlendMode.SrcOver : state.Blend
                    };
                    // Where there is a solid backdrop, starting with a copy of it makes blending in the group see what is below.
                    bool copies = opaque && !began && !isolated && !asGroup && !knocksOut && knockout is null && state.Blend == SKBlendMode.SrcOver;
                    knockout = !knocksOut ? null : new KnockoutGroup(isolated || !opaque ? null : SnapshotBackdrop());
                    canvas.SaveLayer(new SKCanvasSaveLayerRec { Paint = paint, Flags = copies ? SKCanvasSaveLayerRecFlags.InitializeWithPrevious : SKCanvasSaveLayerRecFlags.None });
                    opaque = copies;
                    layer = true;
                    layers++;
                }

                Save();
                state.FillAlpha = state.StrokeAlpha = 1;
                state.Blend = SKBlendMode.SrcOver;
                state.Mask = null;
            }

            stream.Reset();
            Execute(stream, dict.GetDict("Resources") ?? outerResources);
        }
        finally
        {
            contentStream = outerStream;
            Restore(floor + 1);
            if (layer)
            {
                canvas.Restore();
                layers--;
            }

            if (knockout != outerKnockout)
            {
                knockout?.Backdrop?.Dispose();
                knockout = outerKnockout;
            }

            EndObject(began);
            EndElement(element);
            baseMatrix = outerBase;
            opaque = wasOpaque;
            Restore(floor);
        }
    }

    private void ShowImage(BaseStream stream, Dict resources, bool cache)
    {
        if (!Skips)
        {
            DrawImage(stream, resources, cache);
            return;
        }

        if (hidden > 0 || Images is null) return;
        var bounds = canvas.TotalMatrix.MapRect(new SKRect(0, 0, 1, 1));
        var clip = canvas.DeviceClipBounds;
        if (!bounds.IntersectsWith(clip)) return;
        bounds.Intersect(clip);
        Images.Add(new PlacedImage(stream, resources, canvas.TotalMatrix, bounds, stream.Dict!.Get("IM", "ImageMask") is true,
            state.Fill.Space is PatternSpace ? SKColors.Black : state.Fill.Color));
    }

    private void DrawImage(BaseStream stream, Dict resources, bool cache)
    {
        if (canvas.IsClipEmpty) return;
        var dict = stream.Dict!;
        bool stencil = dict.Get("IM", "ImageMask") is true;
        SKImage Decode() => stencil ? ImageDecoder.DecodeStencil(stream) : ImageDecoder.Decode(XRef, stream, resources);
        var image = cache ? context.GetImage(stream, Decode) : Decode();
        try
        {
            var element = BeginElement(state.FillAlpha);
            bool began = BeginObject();
            canvas.Save();
            // Images fill the unit square, with the first row at the top.
            canvas.Concat(new SKMatrix(1f / image.Width, 0, 0, 0, -1f / image.Height, 1, 0, 0, 1));
            using var paint = stencil ? CreatePaint(false, began) : new SKPaint
            {
                IsAntialias = true,
                ColorFilter = state.Transfer,
                Color = SKColors.Black.WithAlpha((byte)(state.FillAlpha * 255 + 0.5)),
                BlendMode = began ? SKBlendMode.SrcOver : state.Blend
            };
            if (paint is not null)
            {
                var m = canvas.TotalMatrix;
                double scale = Math.Max(Math.Sqrt((double)m.ScaleX * m.ScaleX + (double)m.SkewY * m.SkewY),
                    Math.Sqrt((double)m.SkewX * m.SkewX + (double)m.ScaleY * m.ScaleY));
                // Pixels that are clearly enlarged stay sharp, unless the image asks otherwise.
                bool smooth = scale <= 1.34 || dict.Get("I", "Interpolate") is true;
                var sampling = !smooth ? new SKSamplingOptions(SKFilterMode.Nearest)
                    : scale < 1 ? new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear) : new SKSamplingOptions(SKFilterMode.Linear);
                canvas.DrawImage(image, 0, 0, sampling, paint);
            }

            canvas.Restore();
            EndObject(began);
            EndElement(element);
        }
        finally
        {
            if (!cache) image.Dispose();
        }
    }
}
