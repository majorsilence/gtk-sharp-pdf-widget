/* Copyright 2012, 2016 Mozilla Foundation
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
using Majorsilence.PdfJs.Core;

namespace Majorsilence.PdfJs.Fonts;

/// <summary>A font that stands in for one that is not embedded. Its glyphs are found by character.</summary>
internal abstract class SubstituteFont : FontProgram
{
    public abstract int LookupUnicode(int code);
    public override int FindGlyph(string name) =>
        FontData.GlyphToUnicode(name) is { Length: > 0 } text ? LookupUnicode(char.ConvertToUtf32(text, 0)) : -1;
}

/// <summary>What to look for when choosing a substitute font.</summary>
internal readonly record struct FontRequest(string Name, string? StandardName, bool Bold, bool Italic, bool Serif, bool FixedPitch, string? Ordering);

/// <summary>One character of a string that is being shown.</summary>
/// <param name="Code">The character code.</param>
/// <param name="Glyph">The glyph in the font file, or -1.</param>
/// <param name="Width">The advance in thousandths of text space.</param>
/// <param name="Text">The text it stands for. Empty if that is not known.</param>
/// <param name="IsSpace">Whether word spacing applies.</param>
internal readonly record struct ShownGlyph(int Code, int Glyph, double Width, string Text, bool IsSpace)
{
    /// <summary>For vertical writing: the advance, and the origin relative to the horizontal one.</summary>
    public (double Advance, double X, double Y) Vertical { get; init; }
}

/// <summary>A character as a font's strings hold it.</summary>
internal readonly record struct EncodedCharacter(string Code, double Width, bool IsSpace, string Text);

/// <summary>A font dictionary: turns strings into glyphs, widths and text.</summary>
internal sealed class PdfFont
{
    private const int Symbolic = 4;
    private const int Nonsymbolic = 32;

    private readonly IObjectSource xref;
    private readonly Dict dict;
    private readonly CMap? cmap;
    private readonly CMap? toUnicode;
    private readonly CMap? cidToUnicode;
    private readonly Dictionary<int, double> widths = new();
    private readonly Dictionary<int, (double, double, double)> verticalMetrics = new();
    private readonly Dictionary<int, ShownGlyph> cache = new();
    private readonly double defaultWidth;
    private readonly (double Advance, double Y) defaultVertical = (-1000, 880);
    private readonly byte[]? cidToGid;
    private readonly string[] glyphNames = new string[256];
    private readonly Dictionary<int, string> differences = new();
    private readonly string? baseEncoding;
    private readonly string? standardFont;
    private readonly int flags;
    private readonly bool isTrueType, isDingbats;

    public PdfFont(IObjectSource xref, Dict dict, Func<FontRequest, SubstituteFont?> substitute)
    {
        this.xref = xref;
        this.dict = dict;
        string subtype = dict.GetName("Subtype") ?? "";
        IsType3 = subtype == "Type3";
        Dict font = dict;
        if (subtype == "Type0" || dict.Has("DescendantFonts"))
        {
            IsComposite = true;
            font = (dict.GetArray("DescendantFonts") is { Count: > 0 } list ? list[0] : dict.Get("DescendantFonts")) as Dict
                ?? throw new PdfFormatException("Composite font has no descendant font");
            subtype = font.GetName("Subtype") ?? subtype;
            cmap = CMap.Parse(dict.Get("Encoding")) ?? CMap.GetPredefined("Identity-H");
            Vertical = cmap!.Vertical;
        }

        toUnicode = Try(() => CMap.Parse(dict.Get("ToUnicode")));
        var descriptor = font.GetDict("FontDescriptor");
        (Ascent, Descent) = (descriptor?.GetNumber("Ascent") / 1000 ?? 0, -Math.Abs(descriptor?.GetNumber("Descent") / 1000 ?? 0));
        Name = StripSubset(font.GetName("BaseFont") ?? descriptor?.GetName("FontName") ?? dict.GetName("BaseFont") ?? "");
        flags = descriptor?.GetInt("Flags") ?? 0;
        standardFont = FontData.GetStandardFont(Name);
        isTrueType = subtype is "TrueType" or "CIDFontType2";
        if (Ascent == 0 && Descent == 0 && standardFont is not (null or "Symbol" or "ZapfDingbats"))
            (Ascent, Descent) = standardFont[0] switch { 'C' => (0.629, -0.157), 'H' => (0.718, -0.207), _ => (0.683, -0.217) };

        var file = new[] { "FontFile", "FontFile2", "FontFile3" }.Select(key => Try(() => descriptor?.Get(key) as BaseStream))
            .FirstOrDefault(s => s is not null);
        if (file is not null) Program = Try(() => FontProgram.Load(file.GetBytes().ToArray()));

        if (IsComposite)
        {
            defaultWidth = font.GetNumber("DW", 1000);
            ReadCidWidths(font.Get("W") as List<object?>);
            if (Vertical)
            {
                if (font.TryGetNumbers("DW2", 2, out var dw2)) defaultVertical = (dw2[1], dw2[0]);
                ReadVerticalMetrics(font.Get("W2") as List<object?>);
            }

            cidToGid = (font.Get("CIDToGIDMap") as BaseStream)?.GetBytes().ToArray();
            var info = font.GetDict("CIDSystemInfo");
            string? ordering = info?.Get("Ordering") as string;
            if (ordering is "Japan1" or "GB1" or "CNS1" or "Korea1") cidToUnicode = CMap.GetPredefined($"Adobe-{ordering}-UCS2");
            if (Program is null) Substitute = substitute(CreateRequest(descriptor, ordering));
        }
        else
        {
            isDingbats = Name.Contains("Dingbats", StringComparison.OrdinalIgnoreCase);
            baseEncoding = ReadEncoding(dict.Get("Encoding"));
            BuildGlyphNames();
            defaultWidth = descriptor?.GetNumber("MissingWidth") ?? 0;
            int first = dict.GetInt("FirstChar");
            if (dict.GetArray("Widths") is { } list)
            {
                for (int i = 0; i < list.Count; i++)
                    if (Primitives.IsNumber(list[i])) widths[first + i] = Primitives.ToNumber(list[i]);
            }
            else
            {
                ReadStandardWidths();
            }

            if (IsType3)
            {
                Matrix = dict.TryGetNumbers("FontMatrix", 6, out var matrix) ? matrix : [0.001, 0, 0, 0.001, 0, 0];
                CharProcs = dict.GetDict("CharProcs");
                Resources = dict.GetDict("Resources");
                return;
            }

            if (Program is null) Substitute = substitute(CreateRequest(descriptor, null));
        }

        Program ??= Substitute;
        Matrix = Program?.Matrix ?? [0.001, 0, 0, 0.001, 0, 0];
    }

    public string Name { get; }
    public bool IsComposite { get; }
    public bool IsType3 { get; }
    public bool Vertical { get; }
    public FontProgram? Program { get; }
    public SubstituteFont? Substitute { get; }
    public double[] Matrix { get; }

    /// <summary>How far characters reach above the line, or zero if that is not known.</summary>
    public double Ascent { get; }

    /// <summary>How far characters reach below the line. This is not positive.</summary>
    public double Descent { get; }

    /// <summary>For Type 3 fonts, the content stream of each glyph by name.</summary>
    public Dict? CharProcs { get; }
    public Dict? Resources { get; }

    public string GetGlyphName(int code) => code is >= 0 and < 256 ? glyphNames[code] : "";

    private static T? Try<T>(Func<T?> read) where T : class
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (XRef.IsRecoverable(ex))
        {
            return null;
        }
    }

    private static string StripSubset(string name) => name.Length > 7 && name[6] == '+' ? name[7..] : name;

    private FontRequest CreateRequest(Dict? descriptor, string? ordering)
    {
        string look = (standardFont ?? "") + " " + Name;
        bool Has(string word) => look.Contains(word, StringComparison.OrdinalIgnoreCase);
        bool bold = Has("Bold") || Has("Black") || Has("Heavy") || (flags & (1 << 18)) != 0 || descriptor?.GetNumber("FontWeight") >= 600;
        bool italic = Has("Italic") || Has("Oblique") || (flags & 64) != 0;
        bool serif = Has("Times") || Has("Serif") || Has("Roman") || ((flags & 2) != 0 && standardFont is null);
        return new FontRequest(Name, standardFont, bold, italic, serif, Has("Courier") || (flags & 1) != 0, ordering);
    }

    private string? ReadEncoding(object? value)
    {
        string? name = (value as Name)?.Value;
        if (value is Dict encoding)
        {
            name = encoding.GetName("BaseEncoding");
            int code = 0;
            foreach (var item in encoding.GetArray("Differences") ?? [])
            {
                if (Primitives.IsNumber(item)) code = (int)Primitives.ToNumber(item);
                else if (item is Name glyph) differences[code++] = glyph.Value;
            }
        }

        return name is "MacRomanEncoding" or "MacExpertEncoding" or "WinAnsiEncoding" ? name : null;
    }

    private void BuildGlyphNames()
    {
        bool symbolic = (flags & Symbolic) != 0;
        string fallback = isTrueType && (flags & Nonsymbolic) == 0 ? "WinAnsiEncoding" : "StandardEncoding";
        bool symbolName = Name.Contains("Symbol", StringComparison.OrdinalIgnoreCase);
        string? name = baseEncoding;
        if (Program is null && (symbolName || isDingbats)) name = symbolName ? "SymbolSetEncoding" : "ZapfDingbatsEncoding";
        else if (name is null && symbolic) fallback = "MacRomanEncoding";

        var encoding = FontData.GetEncoding(name ?? fallback)!;
        // A font's own encoding applies when the PDF does not name one.
        var builtIn = name is null ? Program switch
        {
            Type1Font type1 => type1.Encoding256,
            CffFont { IsCid: false } cff => cff.Encoding.ToDictionary(e => e.Key, e => cff.GetGlyphName(e.Value)),
            _ => null
        } : null;
        for (int code = 0; code < 256; code++)
        {
            glyphNames[code] = differences.GetValueOrDefault(code) ??
                (builtIn is { Count: > 0 } ? builtIn.GetValueOrDefault(code, "") : code < encoding.Length ? encoding[code] : "");
        }
    }

    private void ReadStandardWidths()
    {
        string font = standardFont ?? "Helvetica";
        for (int code = 0; code < 256; code++)
            if (glyphNames[code].Length > 0 && FontData.GetStandardWidth(font, glyphNames[code]) is { } width) widths[code] = width;
    }

    // Both W and W2 mix "first [values...]" with "first last values".
    private void ReadCidRanges(List<object?>? list, int size, Action<int, double[]> add)
    {
        if (list is null) return;
        for (int i = 0; i + 1 < list.Count;)
        {
            if (xref.FetchIfRef(list[i++]) is not int first) return;
            var second = xref.FetchIfRef(list[i++]);
            if (second is List<object?> values)
            {
                var numbers = values.ConvertAll(v => Primitives.ToNumber(xref.FetchIfRef(v))).ToArray();
                for (int n = 0; (n + 1) * size <= numbers.Length; n++) add(first + n, numbers.AsSpan(n * size, size).ToArray());
            }
            else if (second is int last && i + size <= list.Count)
            {
                var numbers = list.GetRange(i, size).ConvertAll(v => Primitives.ToNumber(xref.FetchIfRef(v))).ToArray();
                i += size;
                for (int cid = first; cid <= Math.Min(last, 0xffff); cid++) add(cid, numbers);
            }
            else
            {
                return;
            }
        }
    }

    private void ReadCidWidths(List<object?>? list) => ReadCidRanges(list, 1, (cid, v) => widths[cid] = v[0]);
    private void ReadVerticalMetrics(List<object?>? list) =>
        ReadCidRanges(list, 3, (cid, v) => verticalMetrics[cid] = (v[0], v[1], v[2]));

    /// <summary>Splits a string into the glyphs to show.</summary>
    public List<ShownGlyph> Decode(string text)
    {
        var result = new List<ShownGlyph>(text.Length);
        for (int i = 0; i < text.Length;)
        {
            int length = 1;
            int code = cmap is null ? text[i] : cmap.ReadCode(text, i, out length);
            int key = code ^ (length << 28);
            if (!cache.TryGetValue(key, out var glyph))
                cache[key] = glyph = IsComposite ? CreateCompositeGlyph(code, length) : CreateSimpleGlyph(code);
            result.Add(glyph);
            i += length;
        }

        return result;
    }

    private Dictionary<string, EncodedCharacter>? codes;

    /// <summary>Finds the codes for some text, or returns null if the font lacks part of it.</summary>
    public List<EncodedCharacter>? Encode(string text)
    {
        codes ??= ReadCodes();
        var result = new List<EncodedCharacter>(text.Length);
        foreach (var rune in text.EnumerateRunes())
        {
            if (!codes.TryGetValue(rune.ToString(), out var found)) return null;
            result.Add(found);
        }

        return result;
    }

    private Dictionary<string, EncodedCharacter> ReadCodes()
    {
        var result = new Dictionary<string, EncodedCharacter>();
        int missing = Math.Max(0, Program?.FindGlyph(".notdef") ?? 0);
        void Add(string code, ShownGlyph glyph)
        {
            bool drawn = glyph.Glyph >= 0 && (Substitute is not null || glyph.Glyph != missing);
            if (glyph.Text.Length > 0 && (drawn || glyph.Text == " ")) result.TryAdd(glyph.Text, new EncodedCharacter(code, glyph.Width, glyph.IsSpace || glyph.Text == " ", glyph.Text));
        }

        if (!IsComposite)
        {
            for (int code = 0; code < 256; code++) Add(((char)code).ToString(), CreateSimpleGlyph(code));
            return result;
        }

        for (int code = 1; code <= 0xffff; code++)
        {
            string text = new([(char)(code >> 8), (char)(code & 0xff)]);
            cmap!.ReadCode(text, 0, out int length);
            if (length != 2) continue;
            var glyph = CreateCompositeGlyph(code, 2);
            // Otherwise the text is only a guess.
            bool isKnown = Substitute is not null || !string.IsNullOrEmpty(toUnicode?.ToText(code)) || (Program as TrueTypeFont)?.FindCharacter(glyph.Glyph) > 0;
            if (isKnown) Add(text, glyph);
        }

        return result;
    }

    private ShownGlyph CreateCompositeGlyph(int code, int length)
    {
        int cid = cmap!.ToCid(code);
        double width = widths.GetValueOrDefault(cid, defaultWidth);
        string text = toUnicode?.ToText(code) ?? cidToUnicode?.ToText(cid) ?? "";

        int glyph;
        if (Substitute is not null)
        {
            // Without the font file, the glyph can only be found through the text.
            string shown = text.Length > 0 ? text : cidToUnicode is null && cid >= 32 ? ((char)cid).ToString() : "";
            glyph = shown.Length > 0 ? Substitute.LookupUnicode(FirstCharacter(shown)) : -1;
        }
        else
        {
            var cff = Program as CffFont ?? (Program as TrueTypeFont)?.Cff;
            if (cidToGid is not null) glyph = 2 * cid + 1 < cidToGid.Length ? (cidToGid[2 * cid] << 8) | cidToGid[2 * cid + 1] : 0;
            else glyph = cff is not null ? cff.FindCid(cid) : cid;
        }

        if (text.Length == 0)
        {
            // Ask the font, and otherwise take the code for the character, as upstream does.
            if (Substitute is null && Program is TrueTypeFont font && font.FindCharacter(glyph) is > 0 and var character) text = ((char)character).ToString();
            else if (toUnicode is null && code is >= 32 and (< 0xd800 or >= 0xf900 and < 0xfffe)) text = ((char)code).ToString();
        }

        var (advance, x, y) = verticalMetrics.GetValueOrDefault(cid, (defaultVertical.Advance, width / 2, defaultVertical.Y));
        return new ShownGlyph(code, glyph, width, Clean(text), length == 1 && code == 32) { Vertical = (advance, x, y) };
    }

    private static int FirstCharacter(string text) =>
        char.IsHighSurrogate(text[0]) && text.Length > 1 && char.IsLowSurrogate(text[1]) ? char.ConvertToUtf32(text[0], text[1]) : text[0];

    private static string Clean(string text) => text.Replace("\0", "");

    private ShownGlyph CreateSimpleGlyph(int code)
    {
        string name = glyphNames[code];
        int glyph = FindSimpleGlyph(code, name);
        double width = widths.TryGetValue(code, out double w) ? w : defaultWidth;
        if (width == 0 && !widths.ContainsKey(code) && !IsType3 && Program?.GetWidth(glyph) is { } own) width = own;

        string text = toUnicode?.ToText(code) ?? FontData.GlyphToUnicode(name, isDingbats) ?? GuessText(name);
        // Codes that nothing is known about are most often plain characters.
        if (text.Length == 0 && code >= 32) text = ((char)code).ToString();
        return new ShownGlyph(code, glyph, width, Clean(text), code == 32);
    }

    /// <summary>Finds the character in made-up glyph names, which often hold its number.</summary>
    private string GuessText(string name)
    {
        int point = name.IndexOf('.');
        if (point > 0) name = name[..point];
        int Parse(NumberStyles style) => int.TryParse(name.AsSpan(1), style, CultureInfo.InvariantCulture, out int value) ? value : 0;
        int code = name.Length == 0 ? 0 : name[0] switch
        {
            'G' when name.Length == 3 => Parse(NumberStyles.AllowHexSpecifier),
            'g' when name.Length == 5 => Parse(NumberStyles.AllowHexSpecifier),
            'C' or 'c' when name.Length is 3 or 4 => Parse(UsesHexNames ? NumberStyles.AllowHexSpecifier : NumberStyles.None),
            _ => 0
        };
        return code is > 0 and (< 0xd800 or > 0xdfff) ? char.ConvertFromUtf32(code) : "";
    }

    // One name with a letter in it shows that all are hexadecimal.
    private bool UsesHexNames => usesHexNames ??= Array.Exists(glyphNames, n => n.Length is 3 or 4 && n[0] is ('C' or 'c') &&
        n.AsSpan(1).IndexOfAnyInRange('A', 'f') >= 0 && int.TryParse(n.AsSpan(1), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out _));

    private bool? usesHexNames;

    private int FindSimpleGlyph(int code, string name)
    {
        switch (Program)
        {
            case null:
                return -1;
            case SubstituteFont font:
                string? text = FontData.GlyphToUnicode(name, isDingbats) ?? toUnicode?.ToText(code);
                return string.IsNullOrEmpty(text) ? -1 : font.LookupUnicode(FirstCharacter(text));
            case TrueTypeFont font:
                return FindTrueTypeGlyph(font, code, name);
            case CffFont cff:
                if (name.Length > 0 && cff.FindGlyph(name) is >= 0 and var found) return found;
                if (cff.Encoding.TryGetValue(code, out found) && !differences.ContainsKey(code)) return found;
                return cff.IsCid ? cff.FindCid(code) : cff.FindGlyph(".notdef");
            default:
                int glyph = Program.FindGlyph(name);
                return glyph >= 0 ? glyph : Program.FindGlyph(".notdef");
        }
    }

    // Section 9.6.6.4 of ISO 32000-1, with allowances for fonts that do not follow it.
    private int FindTrueTypeGlyph(TrueTypeFont font, int code, string name)
    {
        bool symbolic = (flags & Symbolic) != 0;
        bool hasEncoding = baseEncoding is not null || differences.Count > 0;
        int glyph;
        if (hasEncoding && (!symbolic || differences.ContainsKey(code)) && name.Length > 0)
        {
            string? text = FontData.GlyphToUnicode(name) ?? toUnicode?.ToText(code);
            if (!string.IsNullOrEmpty(text) && (glyph = font.LookupUnicode(FirstCharacter(text))) > 0) return glyph;
            if (font.HasCMap(1, 0))
            {
                int mac = Array.IndexOf(FontData.GetEncoding("MacRomanEncoding")!, name);
                if (mac >= 0 && (glyph = font.Lookup(1, 0, mac)) > 0) return glyph;
            }

            if ((glyph = font.FindGlyph(name)) > 0) return glyph;
        }

        if (font.HasCMap(3, 0))
        {
            foreach (int prefix in (ReadOnlySpan<int>)[0xf000, 0, 0xf100, 0xf200])
                if ((glyph = font.Lookup(3, 0, prefix + code)) > 0) return glyph;
        }

        if ((glyph = font.Lookup(1, 0, code)) > 0) return glyph;
        if (name.Length > 0 && FontData.GlyphToUnicode(name) is { } unicode && (glyph = font.LookupUnicode(FirstCharacter(unicode))) > 0)
            return glyph;
        if ((glyph = font.LookupUnicode(code)) > 0 || (glyph = font.LookupFirst(code)) > 0) return glyph;
        if (name.Length > 0 && (glyph = font.FindGlyph(name)) > 0) return glyph;
        // With no character map at all, codes are glyph numbers.
        return font.HasAnyCMap ? 0 : code;
    }
}
