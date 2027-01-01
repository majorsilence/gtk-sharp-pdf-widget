/* Copyright 2012, 2015 Mozilla Foundation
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

using System.Globalization;
using System.Reflection;

namespace Majorsilence.PdfJs.Fonts;

/// <summary>Encodings, glyph names and metrics, loaded from embedded tables when first used.</summary>
internal static class FontData
{
    private static readonly Lazy<Dictionary<string, string[]>> Tables = new(() => ReadLines("encodings.txt")
        .Select(line => line.Split('\t'))
        .ToDictionary(p => p[0], p => p[1].Split(' ').Select(n => n == "-" ? "" : n).ToArray()));

    private static readonly Lazy<Dictionary<string, int>> Glyphs = new(() => ReadGlyphs("glyphlist.txt"));
    private static readonly Lazy<Dictionary<string, int>> Dingbats = new(() => ReadGlyphs("dingbats.txt"));
    private static readonly Lazy<Dictionary<string, Dictionary<string, int>>> Widths = new(ReadMetrics);
    private static readonly Lazy<Dictionary<string, string>> Aliases = new(() => ReadLines("standardfonts.txt")
        .Select(line => line.Split('\t')).ToDictionary(p => p[0], p => p[1]));

    public static string[] StandardEncoding => Tables.Value["StandardEncoding"];
    public static string[] ExpertEncoding => Tables.Value["ExpertEncoding"];
    public static string[] CffStrings => Tables.Value["CFFStandardStrings"];
    public static string[] MacGlyphOrder => Tables.Value["MacStandardGlyphOrdering"];

    /// <summary>Gets a named encoding, or null if there is none by that name.</summary>
    public static string[]? GetEncoding(string? name) => name switch
    {
        "WinAnsiEncoding" or "StandardEncoding" or "MacRomanEncoding" or "SymbolSetEncoding" or "ZapfDingbatsEncoding" or
            "ExpertEncoding" or "MacExpertEncoding" => Tables.Value[name],
        _ => null
    };

    /// <summary>The glyph names of a predefined CFF charset.</summary>
    public static string[] GetCffCharset(int id) =>
        Tables.Value[id switch { 0 => "ISOAdobeCharset", 1 => "ExpertCharset", _ => "ExpertSubsetCharset" }];

    public static System.IO.Stream? OpenCMap(string name) => Open("CMaps." + name + ".bcmap.br");

    public static System.IO.Stream? OpenStandardFont(string file) => Open("Standard." + file);

    private static System.IO.Stream? Open(string name) =>
        Assembly.GetExecutingAssembly().GetManifestResourceStream("Majorsilence.PdfJs.Data." + name);

    private static IEnumerable<string> ReadLines(string name)
    {
        using var reader = new StreamReader(Open(name) ?? throw new InvalidOperationException($"Missing resource {name}"));
        while (reader.ReadLine() is { } line)
            if (line.Length > 0) yield return line;
    }

    private static Dictionary<string, int> ReadGlyphs(string file)
    {
        var map = new Dictionary<string, int>();
        foreach (string line in ReadLines(file))
        {
            int space = line.IndexOf(' ');
            map[line[..space]] = int.Parse(line.AsSpan(space + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }

        return map;
    }

    private static Dictionary<string, Dictionary<string, int>> ReadMetrics()
    {
        var fonts = new Dictionary<string, Dictionary<string, int>>();
        var current = new Dictionary<string, int>();
        foreach (string line in ReadLines("metrics.txt"))
        {
            var parts = line.Split(' ');
            if (line[0] == '@')
            {
                current = fonts[parts[0][1..]] = new Dictionary<string, int>();
                if (parts.Length > 1) current[""] = int.Parse(parts[1], CultureInfo.InvariantCulture); // Every glyph's width.
            }
            else
            {
                current[parts[0]] = int.Parse(parts[1], CultureInfo.InvariantCulture);
            }
        }

        return fonts;
    }

    /// <summary>Maps a font name to one of the 14 standard fonts, or null.</summary>
    public static string? GetStandardFont(string name) =>
        Aliases.Value.GetValueOrDefault(name.Replace(' ', '-').Replace(',', '-').Replace('_', '-')) ??
        Aliases.Value.GetValueOrDefault(name.Replace(" ", "").Replace(',', '-'));

    public static int? GetStandardWidth(string font, string glyph)
    {
        if (!Widths.Value.TryGetValue(font, out var widths)) return null;
        return widths.TryGetValue("", out int all) || widths.TryGetValue(glyph, out all) ? all : null;
    }

    /// <summary>Converts a glyph name to text, or null if the name has no meaning.</summary>
    public static string? GlyphToUnicode(string name, bool dingbats = false)
    {
        if (name.Length == 0 || name == ".notdef") return null;
        if (dingbats && Dingbats.Value.TryGetValue(name, out int code)) return char.ConvertFromUtf32(code);
        if (Glyphs.Value.TryGetValue(name, out code)) return char.ConvertFromUtf32(code);

        int dot = name.IndexOf('.');
        if (dot > 0) return GlyphToUnicode(name[..dot], dingbats);
        if (name.Contains('_'))
        {
            var parts = name.Split('_').Select(p => GlyphToUnicode(p, dingbats)).ToList();
            return parts.Contains(null) ? null : string.Concat(parts);
        }

        // uniXXXX (possibly several) and uXXXX to uXXXXXX.
        if (name.StartsWith("uni", StringComparison.Ordinal) && name.Length >= 7 && (name.Length - 3) % 4 == 0)
        {
            var chars = new char[(name.Length - 3) / 4];
            for (int i = 0; i < chars.Length; i++)
            {
                if (!ushort.TryParse(name.AsSpan(3 + i * 4, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out ushort unit))
                    return null;
                chars[i] = (char)unit;
            }

            return new string(chars);
        }

        if (name[0] == 'u' && name.Length is >= 5 and <= 7 &&
            int.TryParse(name.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out code) &&
            code <= 0x10ffff && code is < 0xd800 or > 0xdfff)
        {
            return char.ConvertFromUtf32(code);
        }

        return null;
    }
}
