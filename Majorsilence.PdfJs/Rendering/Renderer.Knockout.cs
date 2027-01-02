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
using SkiaSharp;

namespace Majorsilence.PdfJs.Rendering;

/// <summary>A group in which each object replaces what the group drew before, rather than covering it.</summary>
/// <param name="Backdrop">What was below the group, if its objects blend with that.</param>
internal sealed record KnockoutGroup(SKImage? Backdrop);

/// <summary>An object of a knockout group, which is drawn by itself first.</summary>
internal sealed record KnockoutElement(SKSurface Surface, SKCanvas Canvas, KnockoutGroup Group, double Alpha, SKBlendMode Blend, int Layers, bool Opaque);

internal sealed partial class Renderer
{
    // Only what is not inside a layer can be read back.
    private SKImage? SnapshotBackdrop() => layers == 0 ? canvas.Surface?.Snapshot() : null;

    private KnockoutElement? BeginElement(double alpha)
    {
        // Where nothing shows through, replacing is the same as covering.
        if (knockout is null || Skips || (alpha >= 1 && state.Blend == SKBlendMode.SrcOver)) return null;
        var surface = CreateSurface(width, height);
        surface.Canvas.Clear(SKColors.Transparent);
        surface.Canvas.SetMatrix(canvas.TotalMatrix);
        var element = new KnockoutElement(surface, canvas, knockout, alpha, state.Blend, layers, opaque);
        canvas = surface.Canvas;
        state.Blend = SKBlendMode.SrcOver;
        (layers, knockout, opaque) = (0, null, false);
        return element;
    }

    private void EndElement(KnockoutElement? element)
    {
        if (element is null) return;
        canvas = element.Canvas;
        (layers, knockout, opaque, state.Blend) = (element.Layers, element.Group, element.Opaque, element.Blend);
        using var surface = element.Surface;
        using var image = surface.Snapshot();
        // What the object covers, whatever its opacity, is where the group is cleared first.
        float scale = (float)(element.Alpha > 0 ? 1 / element.Alpha : 1);
        using var toShape = SKColorFilter.CreateColorMatrix([1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, scale, 0]);
        canvas.Save();
        canvas.ResetMatrix();
        using (var erase = new SKPaint { BlendMode = SKBlendMode.DstOut, ColorFilter = toShape }) canvas.DrawImage(image, 0, 0, SKSamplingOptions.Default, erase);
        using var add = new SKPaint { BlendMode = SKBlendMode.Plus };
        if (element.Blend == SKBlendMode.SrcOver || element.Group.Backdrop is not { } backdrop)
        {
            canvas.DrawImage(image, 0, 0, SKSamplingOptions.Default, add);
        }
        else
        {
            canvas.SaveLayer(add);
            canvas.DrawImage(backdrop, 0, 0, SKSamplingOptions.Default);
            using (var blend = new SKPaint { BlendMode = element.Blend, ColorFilter = toShape }) canvas.DrawImage(image, 0, 0, SKSamplingOptions.Default, blend);
            using (var keep = new SKPaint { BlendMode = SKBlendMode.DstIn }) canvas.DrawImage(image, 0, 0, SKSamplingOptions.Default, keep);
            canvas.Restore();
        }

        canvas.Restore();
    }
}
