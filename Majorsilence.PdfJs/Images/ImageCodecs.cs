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

namespace Majorsilence.PdfJs.Images;

/// <summary>Chooses the decoder for a compressed image.</summary>
internal static class ImageCodecs
{
    private const long MaxBytes = 1L << 28;

    /// <param name="stream">The compressed image.</param>
    /// <param name="dict">The image's dictionary.</param>
    /// <param name="indexed">Whether the samples are numbers of colors, which are not to be scaled.</param>
    public static RawImage Decode(EncodedImageStream stream, Dict dict, bool indexed)
    {
        var data = stream.GetBytes().ToArray();
        var parameters = stream.Parameters;
        switch (stream.Codec)
        {
            case ImageCodec.Jpeg:
                return JpegDecoder.Decode(data, parameters?.GetInt("ColorTransform", -1) ?? -1);
            case ImageCodec.Jpeg2000:
                return JpxDecoder.Decode(data, indexed);
            case ImageCodec.Jbig2:
                var globals = parameters?.Get("JBIG2Globals") as BaseStream;
                globals?.Reset();
                return Jbig2Decoder.Decode(data, globals?.GetBytes().ToArray());
            default:
                int width = (int)Primitives.ToNumber(dict.Get("W", "Width")), height = (int)Primitives.ToNumber(dict.Get("H", "Height"));
                var options = new CcittOptions
                {
                    K = (int)(parameters?.GetNumber("K") ?? 0),
                    EndOfLine = parameters?.Get("EndOfLine") is true,
                    ByteAlign = parameters?.Get("EncodedByteAlign") is true,
                    Columns = parameters?.GetInt("Columns", 1728) ?? 1728,
                    Rows = parameters?.GetInt("Rows", height) ?? height,
                    EndOfBlock = parameters?.Get("EndOfBlock") is not false,
                    BlackIs1 = parameters?.Get("BlackIs1") is true
                };
                // The lines are as wide as the filter says, whatever the image does with them.
                int stride = (options.Columns + 7) / 8;
                if (width <= 0 || height <= 0 || (long)stride * height > MaxBytes) throw new PdfFormatException("Invalid image size");
                var lines = CcittDecoder.Decode(data, options, stride * height);
                int needed = (width + 7) / 8;
                if (needed == stride) return new RawImage(width, height, 1, 1, lines);
                var rows = new byte[needed * height];
                for (int y = 0; y < height; y++) lines.AsSpan(y * stride, Math.Min(stride, needed)).CopyTo(rows.AsSpan(y * needed));
                return new RawImage(width, height, 1, 1, rows);
        }
    }
}
