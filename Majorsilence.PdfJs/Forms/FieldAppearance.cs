/* Copyright 2017 Mozilla Foundation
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
using System.Text;
using Majorsilence.PdfJs.Core;
using Majorsilence.PdfJs.Fonts;
using Majorsilence.PdfJs.Rendering;

namespace Majorsilence.PdfJs.Forms;

/// <summary>Writes the content that shows a form field's value.</summary>
internal sealed class FieldAppearance
{
    private const double LineFactor = 1.35, LineDescentFactor = 0.35, BaselineFactor = LineDescentFactor / LineFactor;
    private const double Padding = 1, HorizontalPadding = 2;

    private readonly RenderContext context;
    private readonly FormField field;
    private readonly double width, height, fieldWidth, fieldHeight;
    private readonly int rotation;
    private readonly string defaultAppearance, color;
    private string fontName;
    private double fontSize;
    private Dict? fontDict;
    private object? rawFont;
    private PdfFont? font;

    private FieldAppearance(RenderContext context, FormField field)
    {
        this.context = context;
        this.field = field;
        if (!field.Widget.TryGetNumbers("Rect", 4, out var r)) throw new PdfFormatException("Form field has no place");
        (fieldWidth, fieldHeight) = (Math.Abs(r[2] - r[0]), Math.Abs(r[3] - r[1]));
        int angle = field.Widget.GetDict("MK")?.GetInt("R") ?? 0;
        rotation = angle % 90 == 0 ? (angle % 360 + 360) % 360 : 0;
        (width, height) = rotation % 180 == 0 ? (fieldWidth, fieldHeight) : (fieldHeight, fieldWidth);

        defaultAppearance = field.Inherited("DA") as string ?? field.AcroForm.Get("DA") as string ?? "";
        (fontName, fontSize, color) = ReadDefaultAppearance(defaultAppearance, field.XRef);
    }

    /// <summary>Whether the last font was made up because the field's own lacks some characters.</summary>
    private bool isFallback;

    /// <summary>Creates a form that draws the field, or returns null if there is nothing to draw.</summary>
    /// <param name="context">The fonts of the document.</param>
    /// <param name="field">The field.</param>
    /// <param name="on">For check boxes and radio buttons, whether to draw the mark.</param>
    /// <param name="isPortable">False if the result relies on fonts that the file does not have.</param>
    public static BaseStream? Create(RenderContext context, FormField field, bool on, out bool isPortable)
    {
        var writer = new FieldAppearance(context, field);
        string? content = field.Kind switch
        {
            FieldKind.Text or FieldKind.ComboBox => writer.WriteText(),
            FieldKind.ListBox => writer.WriteList(),
            FieldKind.CheckBox or FieldKind.RadioButton => writer.WriteMark(on),
            FieldKind.PushButton => writer.WriteCaption(),
            _ => null
        };
        isPortable = !writer.isFallback;
        return content is null ? null : writer.CreateForm(content);
    }

    private Core.Stream CreateForm(string content)
    {
        var dict = new Dict(field.XRef);
        dict.Set("Type", new Name("XObject"));
        dict.Set("Subtype", new Name("Form"));
        dict.Set("BBox", new List<object?> { 0, 0, width, height });
        if (rotation != 0)
        {
            dict.Set("Matrix", rotation switch
            {
                90 => new List<object?> { 0, 1, -1, 0, fieldWidth, 0 },
                180 => [-1, 0, 0, -1, fieldWidth, fieldHeight],
                _ => [0, -1, 1, 0, 0, fieldHeight]
            });
        }

        var resources = new Dict(field.XRef);
        if (rawFont is not null)
        {
            var fonts = new Dict(field.XRef);
            fonts.Set(fontName, rawFont);
            resources.Set("Font", fonts);
        }

        dict.Set("Resources", resources);
        return new Core.Stream(Encoding.Latin1.GetBytes(content), dict);
    }

    private static string N(double value) => PdfText.Number(Math.Round(value, 4));

    /// <summary>Gets the font, its size, and the operators that set the color.</summary>
    private static (string Font, double Size, string Color) ReadDefaultAppearance(string text, XRef xref)
    {
        var (font, size, color) = ("", 0.0, "0 g");
        var parser = new Parser(new Lexer(new Core.Stream(Encoding.Latin1.GetBytes(text))), xref);
        var operands = new List<object?>();
        try
        {
            while (parser.GetObj() is var obj && !ReferenceEquals(obj, Primitives.Eof) && operands.Count < 100)
            {
                if (obj is not Cmd command)
                {
                    operands.Add(obj);
                    continue;
                }

                if (command.Value == "Tf" && operands is [.., Name name, var number])
                    (font, size) = (name.Value, Math.Max(0, Primitives.ToNumber(number)));
                int count = command.Value switch { "g" => 1, "rg" => 3, "k" => 4, _ => 0 };
                if (count > 0 && operands.Count >= count)
                    color = string.Join(' ', operands.TakeLast(count).Select(v => N(Primitives.ToNumber(v)))) + " " + command.Value;
                operands.Clear();
            }
        }
        catch (Exception ex) when (XRef.IsRecoverable(ex))
        {
            // What was read so far will do.
        }

        return (font, size, color);
    }

    private PdfFont LoadFont()
    {
        if (font is not null) return font;
        var sources = new[]
        {
            field.Inherited("DR") as Dict, (field.Widget.GetDict("AP")?.Get("N") as BaseStream)?.Dict?.GetDict("Resources"), field.AcroForm.GetDict("DR")
        };
        foreach (var fonts in sources.Select(source => source?.GetDict("Font")))
        {
            if (fontName.Length == 0 || fonts?.Get(fontName) is not Dict found) continue;
            (fontDict, rawFont) = (found, fonts.GetRaw(fontName));
            font = context.GetFont(found);
            break;
        }

        if (font is null || font.IsType3) UseFont("Helvetica", "Helv");
        return font!;
    }

    private void UseFont(string standardName, string name)
    {
        fontName = name;
        rawFont = fontDict = context.GetStandardFont(standardName);
        font = context.GetFont(fontDict);
    }

    // Encodes text with the field's font, or with one that has every character if that one lacks some.
    private List<List<EncodedCharacter>> Encode(IReadOnlyList<string> lines)
    {
        lines = lines.Select(ArabicForms.Shape).ToList();
        var encoded = lines.Select(LoadFont().Encode).ToList();
        if (!encoded.Contains(null)) return encoded!;

        if (font!.Name != "Helvetica")
        {
            var (oldName, oldRaw, oldDict, oldFont) = (fontName, rawFont, fontDict, font);
            UseFont("Helvetica", "Helv");
            encoded = lines.Select(font.Encode).ToList();
            if (!encoded.Contains(null)) return encoded!;
            (fontName, rawFont, fontDict, font) = (oldName, oldRaw, oldDict, oldFont);
        }

        isFallback = true;
        fontName = "AnyText";
        rawFont = fontDict = context.CreateTextFont(string.Concat(lines));
        font = context.GetFont(fontDict)!;
        return lines.Select(line => font.Encode(new string(line.Where(c => !char.IsSurrogate(c)).ToArray())) ?? []).ToList();
    }

    private static double WidthOf(IEnumerable<EncodedCharacter> text) => text.Sum(c => c.Width) / 1000;
    private static string Write(IEnumerable<EncodedCharacter> text) => PdfText.Literal(string.Concat(text.Select(c => c.Code))) + " Tj";
    private string Show(List<EncodedCharacter> text) => Write(Arrange(text));

    // From the order that it is read in to the order that it is written in, which differ for Hebrew, Arabic and the like.
    private List<EncodedCharacter> Arrange(List<EncodedCharacter> text)
    {
        if (!text.Exists(c => Bidi.IsRightToLeft(c.Text))) return text;
        return Bidi.Reorder(text.ConvertAll(c => c.Text), false)
            .ConvertAll(c => c.Text != text[c.Index].Text && font!.Encode(c.Text) is [var turned] ? turned : text[c.Index]);
    }

    // Keeps what else the default appearance sets, if it can be used as it is.
    private string SetFont(double size) =>
        size == fontSize && defaultAppearance.Contains("/" + fontName + " ", StringComparison.Ordinal) ? defaultAppearance : $"{PdfText.Name(fontName)} {N(size)} Tf {color}";

    private static string? WriteColor(List<object?>? values, bool fill) => values switch
    {
        { Count: 1 } => N(Primitives.ToNumber(values[0])) + (fill ? " g" : " G"),
        { Count: 3 } => string.Join(' ', values.Select(v => N(Primitives.ToNumber(v)))) + (fill ? " rg" : " RG"),
        { Count: 4 } => string.Join(' ', values.Select(v => N(Primitives.ToNumber(v)))) + (fill ? " k" : " K"),
        _ => null
    };

    private string WriteBackground(bool isCircle = false)
    {
        var look = field.Widget.GetDict("MK");
        string? background = WriteColor(look?.GetArray("BG"), true), border = WriteColor(look?.GetArray("BC"), false);
        if (background is null && border is null) return "";

        var style = AnnotationBorder.Read(field.Widget);
        // A color without a width gets a line of one point.
        double line = border is null ? 0 : style.Width > 0 || style.IsSet ? style.Width : 1;
        string path;
        if (isCircle)
        {
            double radius = (Math.Min(width, height) - line) / 2, k = radius * 4 / 3 * Math.Tan(Math.PI / 8), x = width / 2, y = height / 2;
            string P(double dx, double dy) => $"{N(x + dx)} {N(y + dy)}";
            path = $"{P(radius, 0)} m {P(radius, k)} {P(k, radius)} {P(0, radius)} c {P(-k, radius)} {P(-radius, k)} {P(-radius, 0)} c " +
                $"{P(-radius, -k)} {P(-k, -radius)} {P(0, -radius)} c {P(k, -radius)} {P(radius, -k)} {P(radius, 0)} c h";
        }
        else
        {
            path = $"{N(line / 2)} {N(line / 2)} {N(width - line)} {N(height - line)} re";
        }

        var result = new StringBuilder();
        if (background is not null) result.Append($"{background} {(isCircle ? path : $"0 0 {N(width)} {N(height)} re")} f ");
        if (line > 0 && border is not null)
        {
            if (style.Kind == 'U') path = $"0 {N(line / 2)} m {N(width)} {N(line / 2)} l";
            string dash = style.Kind == 'D' ? $"[{string.Join(' ', style.Dash.Select(d => N(d)))}] 0 d " : "";
            result.Append($"{N(line)} w {dash}{border} {path} S ");
        }

        return result.ToString();
    }

    private string WriteText()
    {
        string background = WriteBackground();
        string value = string.Concat(field.Values.Take(1)).TrimEnd();
        if (field.Kind == FieldKind.ComboBox && field.SelectedIndices is [var chosen, ..] && field.Options[chosen] is var option && option.Value == value) value = option.Label;
        if (field.Has(FormField.Flags.Password) && field.Kind == FieldKind.Text) value = new string('*', value.Length);
        bool multiline = field.Kind == FieldKind.Text && field.Has(FormField.Flags.Multiline);
        string empty = $"/Tx BMC q {background}Q EMC";
        if (value.Length == 0 || (fontSize == 0 && (width <= 2 * HorizontalPadding || height <= 2 * Padding))) return empty;

        value = value.ReplaceLineEndings("\n").Replace('\t', ' ');
        try
        {
            value = value.Normalize(NormalizationForm.FormC);
        }
        catch (ArgumentException)
        {
            // Not valid Unicode; use it as it is.
        }

        var lines = Encode(multiline ? value.Split('\n') : [value.Replace("\n", "")]);
        var (size, lineHeight) = ComputeFontSize(lines, height - 2 * Padding, width - 2 * HorizontalPadding, width - HorizontalPadding, multiline);
        var (ascent, descent) = font!.Ascent == 0 && font.Descent == 0 ? (LineFactor - LineDescentFactor, LineDescentFactor) : (font.Ascent, -font.Descent);
        int alignment = field.Inherited("Q") is int q and >= 0 and <= 2 ? q : field.AcroForm.GetInt("Q") is var all and >= 0 and <= 2 ? all : 0;
        string start = $"/Tx BMC q {background}BT {SetFont(size)} ";
        double baseline = (height - (ascent + descent) * size) / 2 + descent * size;
        if (multiline)
        {
            double top = Math.Min(Math.Floor((height - size) / 2), Padding);
            double below = Math.Max(BaselineFactor * lineHeight, -font.Descent * size);
            return $"{start}1 0 0 1 0 {N(height)} Tm {WriteLines(lines, size, alignment, top + lineHeight - below, lineHeight)} ET Q EMC";
        }

        if (field.IsComb) return $"{start}{WriteComb(lines[0], size, alignment, baseline)} ET Q EMC";
        return $"{start}1 0 0 1 {N(Shift(lines[0], size, alignment, HorizontalPadding))} {N(baseline)} Tm {Show(lines[0])} ET Q EMC";
    }

    private double Shift(List<EncodedCharacter> text, double size, int alignment, double padding) => alignment switch
    {
        1 => (width - WidthOf(text) * size) / 2,
        2 => width - WidthOf(text) * size - padding,
        _ => padding
    };

    private (double Size, double LineHeight) ComputeFontSize(List<List<EncodedCharacter>> lines, double space, double lineWidth, double maxWidth, bool multiline)
    {
        double count = Math.Max(1, Math.Round(space / ((fontSize > 0 ? fontSize : 12) * LineFactor)));
        if (fontSize > 0) return (fontSize, space / count);

        // With no size given, the text is made to fit.
        static double Round(double value) => Math.Floor(value * 100) / 100;
        if (!multiline)
        {
            double textWidth = WidthOf(lines[0]);
            return (Round(textWidth > 0 ? Math.Min(space / LineFactor, lineWidth / textWidth) : space / LineFactor), space);
        }

        double SizeFor(double n) => Round(space / n / LineFactor);
        bool IsTooBig(double size)
        {
            double total = 0;
            foreach (var line in lines)
            {
                total += Split(line, size, lineWidth, maxWidth).Count * size;
                if (total > space) return true;
            }

            return false;
        }

        count = Math.Max(count, lines.Count);
        if (space > 0 && IsTooBig(SizeFor(count)))
        {
            double low = count, high = 2 * count;
            while (IsTooBig(SizeFor(high))) (low, high) = (high, 2 * high);
            while (high - low > 1)
            {
                double middle = Math.Floor((low + high) / 2);
                if (IsTooBig(SizeFor(middle))) low = middle;
                else high = middle;
            }

            count = high;
        }

        return (SizeFor(count), space / count);
    }

    /// <summary>Breaks a line at spaces, or inside words that are too long for a line of their own.</summary>
    private static List<List<EncodedCharacter>> Split(List<EncodedCharacter> line, double size, double lineWidth, double maxWidth)
    {
        if (line.Count <= 1 || WidthOf(line) * size <= maxWidth) return [line];
        var result = new List<List<EncodedCharacter>>();
        int start = 0, space = -1;
        double used = 0;
        for (int i = 0; i < line.Count; i++)
        {
            double advance = line[i].Width / 1000 * size;
            if (used + advance <= lineWidth || i == start)
            {
                used += advance;
                if (line[i].IsSpace) space = i;
                continue;
            }

            int end = line[i].IsSpace || space < 0 ? i : space + 1;
            result.Add(line.GetRange(start, end - start));
            start = end;
            space = -1;
            used = 0;
            i = start - 1;
        }

        if (start < line.Count) result.Add(line.GetRange(start, line.Count - start));
        return result;
    }

    private string WriteLines(List<List<EncodedCharacter>> lines, double size, int alignment, double firstDrop, double lineHeight)
    {
        var result = new StringBuilder();
        double at = 0, drop = firstDrop;
        foreach (var line in lines)
        {
            var parts = Split(line, size, width - 2 * HorizontalPadding, width - HorizontalPadding);
            double padding = parts.Count == 1 && WidthOf(line) * size > width - 2 * HorizontalPadding ? HorizontalPadding / 2 : HorizontalPadding;
            foreach (var part in parts)
            {
                double x = Shift(part, size, alignment, padding);
                result.Append($"{N(x - at)} {N(-drop)} Td {Show(part)}\n");
                (at, drop) = (x, lineHeight);
            }
        }

        return result.ToString();
    }

    private string WriteComb(List<EncodedCharacter> text, double size, int alignment, double baseline)
    {
        double cell = width / field.MaxLength, free = width - cell * text.Count;
        double x = alignment switch { 1 => Math.Floor(free / (2 * cell)) * cell, 2 => free, _ => 0 };
        var result = new StringBuilder($"1 0 0 1 {N(x)} {N(baseline)} Tm ");
        double previous = 0;
        text = Arrange(text);
        for (int i = 0; i < text.Count; i++)
        {
            double own = text[i].Width / 1000 * size;
            result.Append($"{N(i == 0 ? (cell - own) / 2 : cell + (previous - own) / 2)} 0 Td {Write([text[i]])} ");
            previous = own;
        }

        return result.ToString();
    }

    private string WriteList()
    {
        string background = WriteBackground();
        var options = field.Options;
        if (options.Count == 0) options = field.Values.ConvertAll(v => (v, v));
        if (options.Count == 0) return $"/Tx BMC q {background}Q EMC";
        var chosen = field.SelectedIndices;
        var lines = Encode(options.ConvertAll(o => o.Label));
        double size = fontSize;
        if (size == 0)
        {
            var longest = lines.MaxBy(WidthOf)!;
            size = Math.Min(12, ComputeFontSize([longest], (height - Padding) / lines.Count, width - 2 * HorizontalPadding, 0, false).Size);
        }

        double lineHeight = size * LineFactor;
        int visible = Math.Max(1, (int)(height / lineHeight));
        int first = chosen.Count == 0 ? field.Inherited("TI") is int top ? Math.Clamp(top, 0, options.Count - 1) : 0
            : Math.Clamp(chosen.Max() - visible + 1, 0, chosen.Min());
        int end = Math.Min(first + visible + 1, options.Count);
        var result = new StringBuilder($"/Tx BMC q {background}1 1 {N(width - 2)} {N(height - 2)} re W n ");
        foreach (int index in chosen.Where(i => i >= first && i < end))
            result.Append($"0.600006 0.756866 0.854904 rg 1 {N(height - (index - first + 1) * lineHeight)} {N(width)} {N(lineHeight)} re f ");
        result.Append($"BT {SetFont(size)} 1 0 0 1 {N(HorizontalPadding)} {N(height + (lineHeight - size) / 2)} Tm ");
        for (int i = first; i < end; i++) result.Append($"0 {N(-lineHeight)} Td {Show(lines[i])} ");
        return result.Append("ET Q EMC").ToString();
    }

    private string WriteMark(bool on)
    {
        // The caption is the code of a character in Zapf Dingbats.
        var names = FontData.GetEncoding("ZapfDingbatsEncoding")!;
        int? WidthOfMark(char c) => c < names.Length ? FontData.GetStandardWidth("ZapfDingbats", names[c]) : null;
        char mark = field.Widget.GetDict("MK")?.Get("CA") is string { Length: > 0 } caption && WidthOfMark(caption[0]) is > 0 && caption[0] > ' '
            ? caption[0] : field.Kind == FieldKind.RadioButton ? 'l' : '3';
        string background = WriteBackground(field.Kind == FieldKind.RadioButton && mark == 'l');
        if (!on) return $"q {background}Q";

        double size = fontSize > 0 ? fontSize : Math.Min(width, height) * 0.8;
        UseFont("ZapfDingbats", "ZaDb");
        double x = (width - WidthOfMark(mark)!.Value / 1000.0 * size) / 2, y = (height - 0.705 * size) / 2;
        return $"q {background}BT /{fontName} {N(size)} Tf {color} {N(x)} {N(y)} Td {PdfText.Literal(mark.ToString())} Tj ET Q";
    }

    private string WriteCaption()
    {
        string background = WriteBackground();
        string caption = field.Widget.GetDict("MK")?.Get("CA") is string text ? PdfText.Decode(text).ReplaceLineEndings(" ") : "";
        if (caption.Length == 0) return $"q {background}Q";
        var line = Encode([caption])[0];
        double size = fontSize > 0 ? fontSize : Math.Min(12, ComputeFontSize([line], height - 2 * Padding, width - 2 * HorizontalPadding, 0, false).Size);
        var (ascent, descent) = font!.Ascent == 0 ? (1, LineDescentFactor) : (font.Ascent, -font.Descent);
        return $"q {background}BT {SetFont(size)} 1 0 0 1 {N(Shift(line, size, 1, 0))} {N((height - (ascent + descent) * size) / 2 + descent * size)} Tm {Show(line)} ET Q";
    }
}

/// <summary>The line around an annotation.</summary>
/// <param name="Width">Its width in points. Zero means there is none.</param>
/// <param name="Kind">S for solid, D for dashed, B for beveled, I for inset and U for underlined.</param>
/// <param name="Dash">The lengths of dashes and gaps.</param>
/// <param name="IsSet">Whether the annotation says anything about it.</param>
internal sealed record AnnotationBorder(double Width, char Kind, double[] Dash, bool IsSet)
{
    public static AnnotationBorder Read(Dict annotation)
    {
        static double[]? ReadDash(List<object?>? dash)
        {
            var lengths = dash?.ConvertAll(d => Primitives.ToNumber(d, -1)).ToArray();
            return lengths is null || lengths.Any(d => d < 0) || lengths.All(d => d == 0) ? null : lengths;
        }

        double limit = annotation.TryGetNumbers("Rect", 4, out var r) ? Math.Min(Math.Abs(r[2] - r[0]), Math.Abs(r[3] - r[1])) / 2 : 0;
        double Limit(double width) => limit > 0 && width > limit ? 1 : Math.Max(0, width);
        if (annotation.Has("BS"))
        {
            var style = annotation.GetDict("BS");
            double width = style is null || !style.Has("W") ? 1 : Limit(style.GetNumber("W"));
            return new AnnotationBorder(width, style?.GetName("S") is { Length: > 0 } kind ? kind[0] : 'S', ReadDash(style?.GetArray("D")) ?? [3], true);
        }

        // Without either, other viewers draw nothing, whatever the specification says.
        if (annotation.GetArray("Border") is not { } border) return new AnnotationBorder(0, 'S', [3], annotation.Has("Border"));
        if (border.Count < 3) return new AnnotationBorder(border.Count == 0 ? 0 : 1, 'S', [3], true);
        if (border.Count == 3) return new AnnotationBorder(Limit(Primitives.ToNumber(border[2])), 'S', [3], true);
        var list = border[3] as List<object?>;
        var dashes = ReadDash(list);
        return new AnnotationBorder(list is { Count: > 0 } && dashes is null ? 0 : Limit(Primitives.ToNumber(border[2])), dashes is null ? 'S' : 'D', dashes ?? [3], true);
    }
}
