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
using SkiaSharp;

namespace Majorsilence.PdfJs.Rendering;

internal sealed partial class Renderer
{
    // How far a character's box reaches above and below the line, in text space.
    private const float Ascent = 0.8f, Descent = -0.2f;

    private void MoveText(double x, double y) =>
        textMatrix = lineMatrix = SKMatrix.Concat(lineMatrix, SKMatrix.CreateTranslation((float)x, (float)y));

    private void EndText()
    {
        if (textClip is null) return;
        using var clip = textClip.Detach();
        textClip.Dispose();
        textClip = null;
        canvas.ClipPath(clip, SKClipOperation.Intersect, true);
    }

    private void ShowText(List<object?> items, Dict resources)
    {
        if (state.Font is not { } font) return;
        // Modes 0 to 3 fill, stroke, do both or do neither. Adding 4 also clips.
        int mode = state.TextMode & 3;
        bool fill = mode is 0 or 2, stroke = mode is 1 or 2, clip = (state.TextMode & 4) != 0;
        bool draws = !Skips && (fill || stroke) && !canvas.IsClipEmpty;
        // Text is one object, even in a knockout group.
        var element = draws ? BeginElement(fill ? state.FillAlpha : state.StrokeAlpha) : null;
        bool began = draws && !font.IsType3 && BeginObject();
        using var fillPaint = draws && fill && !font.IsType3 ? CreatePaint(false, began) : null;
        using var strokePaint = draws && stroke && !font.IsType3 ? CreatePaint(true, began) : null;
        double size = state.FontSize, scale = state.HorizontalScale;
        try
        {
            foreach (var raw in items)
            {
                var item = XRef.FetchIfRef(raw);
                if (Primitives.IsNumber(item))
                {
                    double shift = -Primitives.ToNumber(item) / 1000 * size;
                    Advance(font.Vertical ? 0 : shift * scale, font.Vertical ? shift : 0);
                    continue;
                }

                if (item is not string s) continue;
                foreach (var glyph in font.Decode(s))
                {
                    double w = font.IsType3 ? glyph.Width * font.Matrix[0] : glyph.Width / 1000;
                    var place = SKMatrix.Concat(textMatrix,
                        new SKMatrix((float)(size * scale), 0, 0, 0, (float)size, (float)state.Rise, 0, 0, 1));
                    if (font.Vertical)
                        place = SKMatrix.Concat(place, SKMatrix.CreateTranslation((float)(-glyph.Vertical.X / 1000), (float)(-glyph.Vertical.Y / 1000)));

                    if (text is not null)
                    {
                        if (hidden == 0) AddCharacter(font, glyph, place, (float)w);
                    }
                    else if (font.IsType3)
                    {
                        if (draws) DrawType3Glyph(font, glyph, place, resources);
                    }
                    else if (font.Program is not null && glyph.Glyph >= 0 && (draws || clip))
                    {
                        DrawGlyph(font, glyph, place, fillPaint, strokePaint, clip);
                    }

                    double spacing = state.CharSpacing + (glyph.IsSpace ? state.WordSpacing : 0);
                    if (font.Vertical) Advance(0, glyph.Vertical.Advance / 1000 * size + spacing);
                    else Advance((w * size + spacing) * scale, 0);
                }
            }
        }
        finally
        {
            EndObject(began);
            EndElement(element);
        }
    }

    private void Advance(double x, double y) =>
        textMatrix = SKMatrix.Concat(textMatrix, SKMatrix.CreateTranslation((float)x, (float)y));

    private void DrawGlyph(PdfFont font, ShownGlyph glyph, SKMatrix place, SKPaint? fill, SKPaint? stroke, bool clip)
    {
        var outline = context.GetGlyph(font, glyph.Glyph);
        if (outline.IsEmpty) return;
        var matrix = SKMatrix.Concat(place, ToMatrix(font.Matrix));
        // A substitute font's characters are fitted into the widths the document expects.
        if (font.Substitute is not null && glyph.Width > 0 && font.Substitute.GetWidth(glyph.Glyph) is > 0 and var actual && !font.Vertical)
        {
            double fit = glyph.Width / actual;
            if (fit < 1) matrix = SKMatrix.Concat(matrix, SKMatrix.CreateScale((float)fit, 1));
            else if (fit > 1.001) matrix = SKMatrix.Concat(matrix, SKMatrix.CreateTranslation((float)((glyph.Width - actual) / 2), 0));
        }

        if (stroke is null && !clip && fill is not null && fill.Shader is null)
        {
            canvas.Save();
            canvas.Concat(matrix);
            canvas.DrawPath(outline, fill);
            canvas.Restore();
            return;
        }

        // Line widths and patterns belong to user space, so bring the outline there instead.
        using var shape = new SKPath(outline);
        shape.Transform(matrix);
        if (fill is not null) canvas.DrawPath(shape, fill);
        if (stroke is not null) canvas.DrawPath(shape, stroke);
        if (clip) (textClip ??= new SKPathBuilder()).AddPath(shape);
    }

    private void DrawType3Glyph(PdfFont font, ShownGlyph glyph, SKMatrix place, Dict resources)
    {
        if (font.CharProcs?.Get(font.GetGlyphName(glyph.Code)) is not BaseStream procedure) return;
        int floor = saved.Count;
        Save();
        try
        {
            canvas.Concat(SKMatrix.Concat(place, ToMatrix(font.Matrix)));
            // What is drawn uses the fill color throughout, and does not inherit the text settings.
            state.Stroke = state.Fill;
            state.TextMode = 0;
            (state.CharSpacing, state.WordSpacing, state.HorizontalScale, state.Rise) = (0, 0, 1, 0);
            procedure.Reset();
            Execute(procedure, font.Resources ?? resources);
        }
        finally
        {
            Restore(floor);
        }
    }

    private void AddCharacter(PdfFont font, ShownGlyph glyph, SKMatrix place, float advance)
    {
        var full = SKMatrix.Concat(canvas.TotalMatrix, place);
        bool vertical = font.Vertical;
        SKRect box;
        SKPoint start, end;
        if (vertical)
        {
            float top = (float)(glyph.Vertical.Y / 1000), x = (float)(glyph.Vertical.X / 1000);
            float length = (float)(glyph.Vertical.Advance / 1000);
            box = new SKRect(0, Math.Min(top, top + length), 2 * x, Math.Max(top, top + length));
            (start, end) = (full.MapPoint(x, top), full.MapPoint(x, top + length));
        }
        else
        {
            box = new SKRect(Math.Min(0, advance), Descent, Math.Max(0, advance), Ascent);
            (start, end) = (full.MapPoint(0, 0), full.MapPoint(advance, 0));
        }

        var up = full.MapVector(0, 1);
        text!.Add(new TextCharacter(glyph.Text, start, end, full.MapRect(box), up.Length) { Content = content });
    }
}
