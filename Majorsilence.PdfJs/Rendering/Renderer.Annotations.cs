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
using Majorsilence.PdfJs.Forms;
using Majorsilence.PdfJs.Graphics;
using SkiaSharp;

namespace Majorsilence.PdfJs.Rendering;

internal sealed partial class Renderer
{
    private SKColor? GetColor(Dict annotation, string key)
    {
        if (annotation.GetArray(key) is not { Count: 1 or 3 or 4 } values) return null;
        var space = values.Count switch { 1 => ColorSpace.Gray, 3 => ColorSpace.Rgb, _ => ColorSpace.Cmyk };
        return ToColor(space, Numbers(values, values.Count));
    }

    private static List<SKPoint> ToPoints(double[] numbers)
    {
        var points = new List<SKPoint>();
        for (int i = 0; i + 1 < numbers.Length; i += 2) points.Add(new SKPoint((float)numbers[i], (float)numbers[i + 1]));
        return points;
    }

    /// <summary>Draws markup that does not come with an appearance of its own.</summary>
    private void DrawPlainAnnotation(Dict annotation)
    {
        if (text is not null || !annotation.TryGetNumbers("Rect", 4, out var r)) return;
        string? type = annotation.GetName("Subtype");
        var rect = ToRect(r);
        double width = annotation.GetDict("BS") is { } style && style.Has("W") ? style.GetNumber("W")
            : annotation.GetArray("Border") is { Count: >= 3 } border ? Primitives.ToNumber(XRef.FetchIfRef(border[2])) : 1;
        double opacity = Math.Clamp(annotation.Has("CA") ? annotation.GetNumber("CA") : 1, 0, 1);
        var (color, interior) = (GetColor(annotation, "C"), GetColor(annotation, "IC"));

        using var builder = new SKPathBuilder();
        bool filled = false;
        float[] dash = [];
        void AddLines(List<SKPoint> points, bool close)
        {
            if (points.Count < 2) return;
            builder.MoveTo(points[0]);
            foreach (var point in points.Skip(1)) builder.LineTo(point);
            if (close) builder.Close();
        }

        List<SKPoint> Read(string key) => annotation.GetArray(key) is { } list ? ToPoints(Numbers(list, list.Count)) : [];
        switch (type)
        {
            case "Highlight" or "Underline" or "StrikeOut" or "Squiggly":
                color ??= SKColors.Black;
                var quads = Read("QuadPoints");
                if (quads.Count < 4) quads = [new(rect.Left, rect.Bottom), new(rect.Right, rect.Bottom), new(rect.Left, rect.Top), new(rect.Right, rect.Top)];
                // The corners of each are the top left, top right, bottom left and bottom right.
                for (int i = 0; i + 3 < quads.Count; i += 4)
                {
                    var (topLeft, topRight, left, right) = (quads[i], quads[i + 1], quads[i + 2], quads[i + 3]);
                    if (type == "Highlight")
                    {
                        AddLines([topLeft, topRight, right, left], true);
                    }
                    else if (type == "Underline")
                    {
                        AddLines([new(left.X, left.Y + 1.3f), new(right.X, right.Y + 1.3f)], false);
                    }
                    else if (type == "StrikeOut")
                    {
                        AddLines([new((topLeft.X + left.X) / 2, (topLeft.Y + left.Y) / 2), new((topRight.X + right.X) / 2, (topRight.Y + right.Y) / 2)], false);
                    }
                    else
                    {
                        float step = Math.Max(0.5f, (topLeft.Y - left.Y) / 6);
                        var zigzag = new List<SKPoint>();
                        for (float x = left.X, n = 0; x < right.X && n < 10000; x += 2, n++) zigzag.Add(new SKPoint(x, left.Y + (n % 2 == 0 ? step : 0)));
                        AddLines(zigzag, false);
                    }
                }

                if (type == "Highlight") (filled, interior, color) = (true, color, null);
                else width = 1;
                break;
            case "Square" or "Circle":
                filled = true;
                if (annotation.TryGetNumbers("RD", 4, out var inset))
                    rect = new SKRect(rect.Left + (float)inset[0], rect.Top + (float)inset[1], rect.Right - (float)inset[2], rect.Bottom - (float)inset[3]);
                rect.Inflate((float)-width / 2, (float)-width / 2);
                if (rect.Width <= 0 || rect.Height <= 0) return;
                if (type == "Square") builder.AddRect(rect);
                else builder.AddOval(rect);
                break;
            case "Line" or "PolyLine":
                AddLines(Read(type == "Line" ? "L" : "Vertices"), false);
                break;
            case "Polygon":
                filled = true;
                AddLines(Read("Vertices"), true);
                break;
            case "Ink":
                foreach (var stroke in annotation.GetArray("InkList") ?? [])
                    if (XRef.FetchIfRef(stroke) is List<object?> list) AddLines(ToPoints(Numbers(list, list.Count)), false);
                break;
            case "Link":
                // The line is inside the rectangle, and only there if it has a color.
                var line = AnnotationBorder.Read(annotation);
                width = line.Width;
                if (width <= 0 || color is null) return;
                if (line.Kind == 'D') dash = [.. line.Dash.Select(d => (float)d), .. line.Dash.Length % 2 == 0 ? [] : line.Dash.Select(d => (float)d)];
                rect.Inflate((float)-width / 2, (float)-width / 2);
                if (line.Kind == 'U') AddLines([new(rect.Left, rect.Top), new(rect.Right, rect.Top)], false);
                else builder.AddRect(rect);
                break;
            default:
                return;
        }

        using var shape = builder.Detach();
        using var paint = new SKPaint { IsAntialias = true, BlendMode = type == "Highlight" ? SKBlendMode.Multiply : SKBlendMode.SrcOver };
        byte alpha = (byte)(opacity * 255 + 0.5);
        if (filled && interior is { } inside)
        {
            paint.Color = inside.WithAlpha(alpha);
            canvas.DrawPath(shape, paint);
        }

        if (color is not { } outline || width <= 0) return;
        paint.Color = outline.WithAlpha(alpha);
        paint.Style = SKPaintStyle.Stroke;
        paint.StrokeWidth = (float)width;
        if (dash.Any(d => d > 0)) paint.PathEffect = SKPathEffect.CreateDash(dash, 0);
        canvas.DrawPath(shape, paint);
    }
}
