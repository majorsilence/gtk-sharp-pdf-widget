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
using Majorsilence.PdfJs.Graphics;
using SkiaSharp;

namespace Majorsilence.PdfJs.Rendering;

/// <summary>A color or pattern to paint with.</summary>
internal sealed record Ink(ColorSpace Space, SKColor Color, object? Pattern = null)
{
    public static readonly Ink Black = new(ColorSpace.Gray, SKColors.Black);
}

/// <summary>How much of what is painted shows through, in the pixels of the surface.</summary>
/// <param name="Image">The opacity of each pixel in the bounds.</param>
/// <param name="Bounds">The area that the image covers.</param>
/// <param name="CoversAll">False if nothing outside the bounds shows.</param>
internal sealed record SoftMask(SKImage Image, SKRectI Bounds, bool CoversAll);

/// <summary>The part of the graphics state that q and Q save, apart from what the canvas keeps.</summary>
internal sealed class GraphicsState
{
    public Ink Fill = Ink.Black, Stroke = Ink.Black;
    public double FillAlpha = 1, StrokeAlpha = 1;
    public SKBlendMode Blend = SKBlendMode.SrcOver;
    public Lazy<SoftMask?>? Mask;

    /// <summary>Changes colors as transfer functions say.</summary>
    public SKColorFilter? Transfer;

    public double LineWidth = 1, MiterLimit = 10;
    public SKStrokeCap Cap = SKStrokeCap.Butt;
    public SKStrokeJoin Join = SKStrokeJoin.Miter;
    public float[] Dash = [];
    public float DashPhase;

    public PdfFont? Font;
    public double FontSize, CharSpacing, WordSpacing, HorizontalScale = 1, Leading, Rise;
    public int TextMode;

    /// <summary>Set inside uncolored patterns and glyphs, which are not allowed to choose colors.</summary>
    public bool ColorsFixed;

    public GraphicsState Clone() => (GraphicsState)MemberwiseClone();
}
