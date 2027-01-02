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
using System.Globalization;
using System.Text;

namespace Majorsilence.PdfJs.Core;

/// <summary>Converts between text and the strings of a PDF, and writes values in the syntax of content streams.</summary>
internal static class PdfText
{
    // PDFDocEncoding, where it differs from Latin 1.
    private const string Low = "\u02d8\u02c7\u02c6\u02d9\u02dd\u02db\u02da\u02dc";
    private const string High = "\u2022\u2020\u2021\u2026\u2014\u2013\u0192\u2044\u2039\u203a\u2212\u2030\u201e\u201c\u201d\u2018" +
        "\u2019\u201a\u2122\ufb01\ufb02\u0141\u0152\u0160\u0178\u017d\u0131\u0142\u0153\u0161\u017e\0\u20ac";

    /// <summary>Reads a text string, which may be in one of several encodings.</summary>
    public static string Decode(string value)
    {
        Encoding? encoding = null;
        int mark = 2;
        if (value.StartsWith("\u00fe\u00ff", StringComparison.Ordinal)) encoding = Encoding.BigEndianUnicode;
        else if (value.StartsWith("\u00ff\u00fe", StringComparison.Ordinal)) encoding = Encoding.Unicode;
        else if (value.StartsWith("\u00ef\u00bb\u00bf", StringComparison.Ordinal)) (encoding, mark) = (Encoding.UTF8, 3);

        string text;
        if (encoding is not null)
        {
            var bytes = Encoding.Latin1.GetBytes(value);
            int length = bytes.Length - mark;
            if (mark == 2) length &= ~1;
            text = encoding.GetString(bytes, mark, length);
        }
        else
        {
            var builder = new StringBuilder(value.Length);
            foreach (char c in value)
            {
                char mapped = c is >= '\u0018' and <= '\u001f' && c != '\u001b' ? Low[c - 0x18] : c is >= '\u0080' and <= '\u00a0' ? High[c - 0x80] : c;
                builder.Append(mapped == '\0' && c != '\0' ? c : mapped);
            }

            text = builder.ToString();
        }

        if (!text.Contains('\u001b')) return text;
        // Escape characters enclose language codes.
        var parts = text.Split('\u001b');
        return string.Concat(parts.Where((_, i) => i % 2 == 0));
    }

    /// <summary>Writes a text string, as ASCII if possible and as UTF-16 otherwise.</summary>
    public static string Encode(string text) =>
        text.All(c => c is '\t' or '\n' or '\r' or (>= ' ' and <= '~')) ? text : "\u00fe\u00ff" + Encoding.Latin1.GetString(Encoding.BigEndianUnicode.GetBytes(text));

    public static string Number(double value)
    {
        if (!double.IsFinite(value)) return "0";
        string text = value.ToString("0.##########", CultureInfo.InvariantCulture);
        return text == "-0" ? "0" : text;
    }

    public static string Name(string name)
    {
        var builder = new StringBuilder("/");
        foreach (char c in name)
        {
            if (c is > ' ' and <= '~' and not ('#' or '(' or ')' or '<' or '>' or '[' or ']' or '{' or '}' or '/' or '%')) builder.Append(c);
            else builder.Append('#').Append(((byte)c).ToString("X2", CultureInfo.InvariantCulture));
        }

        return builder.ToString();
    }

    public static string Literal(string value) =>
        "(" + value.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)").Replace("\n", "\\n").Replace("\r", "\\r") + ")";
}
