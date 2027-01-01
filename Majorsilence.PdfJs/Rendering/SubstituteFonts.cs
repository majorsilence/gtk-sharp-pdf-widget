/* Copyright 2015, 2023 Mozilla Foundation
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

using Majorsilence.PdfJs.Fonts;
using SkiaSharp;

namespace Majorsilence.PdfJs.Rendering;

/// <summary>
/// The fonts used when a PDF does not include its own: the free ones that pdf.js comes with for the 14 standard fonts
/// and everything that looks like them, and the system's for characters those do not have.
/// </summary>
internal sealed class SubstituteFonts : IDisposable
{
    private readonly Dictionary<string, FontProgram?> bundled = new();
    private readonly Dictionary<(string, bool, bool), Font> fonts = new();

    public SubstituteFont Get(FontRequest request)
    {
        string family = FamilyOf(request);
        var key = (family == "System" ? "System:" + request.Name : family, request.Bold, request.Italic);
        if (fonts.TryGetValue(key, out var font)) return font;
        string style = (request.Bold, request.Italic) switch
        {
            (true, true) => "BoldItalic", (true, false) => "Bold", (false, true) => "Italic", _ => ""
        };
        string? file = family switch
        {
            "Sans" => $"LiberationSans-{(style.Length == 0 ? "Regular" : style)}.ttf",
            "Serif" or "Fixed" => $"Foxit{family}{style}.pfb",
            "Symbol" or "Dingbats" => $"Foxit{family}.pfb",
            _ => null
        };
        return fonts[key] = new Font(file is null ? null : Load(file), request);
    }

    private static string FamilyOf(FontRequest request)
    {
        string name = request.Name;
        if (request.StandardName is "Symbol" or "ZapfDingbats") return request.StandardName == "Symbol" ? "Symbol" : "Dingbats";
        if (name.Contains("Dingbats", StringComparison.OrdinalIgnoreCase)) return "Dingbats";
        if (name.StartsWith("Symbol", StringComparison.OrdinalIgnoreCase)) return "Symbol";
        if (request.Ordering is "Japan1" or "GB1" or "CNS1" or "Korea1") return "System";
        return request.FixedPitch ? "Fixed" : request.Serif ? "Serif" : "Sans";
    }

    private FontProgram? Load(string file)
    {
        if (bundled.TryGetValue(file, out var program)) return program;
        using var resource = FontData.OpenStandardFont(file);
        using var buffer = new MemoryStream();
        resource?.CopyTo(buffer);
        return bundled[file] = FontProgram.Load(buffer.ToArray());
    }

    public void Dispose()
    {
        foreach (var font in fonts.Values) font.Dispose();
        fonts.Clear();
    }

    /// <summary>Glyph numbers hold the font they are from in the upper bits: 0 is the bundled one.</summary>
    private sealed class Font(FontProgram? bundled, FontRequest request) : SubstituteFont, IDisposable
    {
        private const int UnitsPerEm = 1000;

        private readonly Dictionary<int, int> glyphs = new();
        private readonly List<SKFont> system = [];
        private bool triedFamily;

        public override int GlyphCount => int.MaxValue;
        public override double[] Matrix { get; protected set; } = DefaultMatrix;

        public override int LookupUnicode(int code)
        {
            if (glyphs.TryGetValue(code, out int glyph)) return glyph;
            return glyphs[code] = Find(code);
        }

        public override int FindGlyph(string name) =>
            bundled is not null && bundled.FindGlyph(name) is > 0 and var glyph ? glyph : base.FindGlyph(name);

        private int Find(int code)
        {
            if (code is 0xa0 or 0xad) code = code == 0xa0 ? ' ' : '-';
            int glyph = bundled switch
            {
                TrueTypeFont font => font.LookupUnicode(code),
                null => 0,
                _ => FindByName(code)
            };
            if (glyph > 0) return glyph;

            for (int i = 0; i < system.Count; i++)
                if (system[i].GetGlyph(code) is > 0 and var found) return ((i + 1) << 16) | found;

            var style = new SKFontStyle(request.Bold ? SKFontStyleWeight.Bold : SKFontStyleWeight.Normal, SKFontStyleWidth.Normal,
                request.Italic ? SKFontStyleSlant.Italic : SKFontStyleSlant.Upright);
            if (bundled is null && !triedFamily)
            {
                triedFamily = true;
                if (Add(SKFontManager.Default.MatchFamily(request.Name.Split(',', '-')[0], style), code) is > 0 and var own) return own;
            }

            string[] languages = request.Ordering switch
            {
                "Japan1" => ["ja"], "GB1" => ["zh-Hans"], "CNS1" => ["zh-Hant"], "Korea1" => ["ko"], _ => []
            };
            return Add(SKFontManager.Default.MatchCharacter(null, style, languages, code), code);
        }

        private int Add(SKTypeface? typeface, int code)
        {
            if (typeface is null || system.Count >= 255) return -1;
            var font = new SKFont(typeface, UnitsPerEm) { Hinting = SKFontHinting.None, LinearMetrics = true };
            int glyph = font.GetGlyph(code);
            if (glyph == 0)
            {
                font.Dispose();
                return -1;
            }

            system.Add(font);
            return (system.Count << 16) | glyph;
        }

        private Dictionary<int, int>? byCharacter;

        private int FindByName(int code)
        {
            if (byCharacter is null)
            {
                byCharacter = new Dictionary<int, int>();
                for (int i = bundled!.GlyphCount - 1; i > 0; i--)
                {
                    string name = bundled is CffFont cff ? cff.GetGlyphName(i) : ((Type1Font)bundled).GetGlyphName(i);
                    string? text = FontData.GlyphToUnicode(name, request.StandardName == "ZapfDingbats" ||
                        request.Name.Contains("Dingbats", StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(text)) byCharacter[char.ConvertToUtf32(text, 0)] = i;
                }
            }

            return byCharacter.GetValueOrDefault(code);
        }

        public override double? GetWidth(int glyph)
        {
            if (glyph < 0) return null;
            if (glyph >> 16 == 0) return bundled?.GetWidth(glyph);
            ushort[] one = [(ushort)glyph];
            return system[(glyph >> 16) - 1].GetGlyphWidths(one)[0];
        }

        protected override GlyphPath ReadOutline(int glyph)
        {
            var path = new GlyphPath();
            if (glyph >> 16 == 0)
            {
                if (bundled is null) return path;
                // Everything here is in thousandths.
                double scale = bundled.Matrix[0] * 1000;
                path.Append(bundled.GetOutline(glyph), scale, 0, 0, scale, 0, 0);
                return path;
            }

            using var outline = system[(glyph >> 16) - 1].GetGlyphPath((ushort)glyph);
            if (outline is null) return path;
            var points = new SKPoint[4];
            using var iterator = outline.CreateRawIterator();
            SKPathVerb verb;
            while ((verb = iterator.Next(points)) != SKPathVerb.Done)
            {
                // Skia's y axis points down.
                switch (verb)
                {
                    case SKPathVerb.Move: path.MoveTo(points[0].X, -points[0].Y); break;
                    case SKPathVerb.Line: path.LineTo(points[1].X, -points[1].Y); break;
                    case SKPathVerb.Quad or SKPathVerb.Conic:
                        path.QuadTo(points[1].X, -points[1].Y, points[2].X, -points[2].Y);
                        break;
                    case SKPathVerb.Cubic:
                        path.CubicTo(points[1].X, -points[1].Y, points[2].X, -points[2].Y, points[3].X, -points[3].Y);
                        break;
                    case SKPathVerb.Close: path.Close(); break;
                }
            }

            return path;
        }

        public void Dispose()
        {
            foreach (var font in system)
            {
                font.Typeface?.Dispose();
                font.Dispose();
            }
        }
    }
}
