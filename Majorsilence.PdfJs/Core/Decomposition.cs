/* This file is part of Majorsilence.PdfJs, which is licensed under the Apache License, Version 2.0. */
using System.Globalization;
using System.Text;
using Majorsilence.PdfJs.Fonts;

namespace Majorsilence.PdfJs.Core;

/// <summary>
/// Takes letters apart into plain letters and accents, and replaces ligatures and the like by what they stand for.
/// .NET does this as well, but not in programs that were built without the data for it, and then without saying so.
/// </summary>
internal static class Decomposition
{
    private static readonly Lazy<Dictionary<char, string>> Table = new(() =>
    {
        var table = new Dictionary<char, string>();
        foreach (string line in FontData.ReadLines("decompositions.txt"))
        {
            var codes = line.Split(' ').Select(code => (char)int.Parse(code, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToArray();
            table[codes[0]] = new string(codes, 1, codes.Length - 1);
        }

        return table;
    });

    /// <summary>Gets what a character stands for, or null if that is only itself.</summary>
    public static string? Get(char c) => c < '\u00a0' ? null : Table.Value.GetValueOrDefault(c);

    /// <summary>Takes a text apart.</summary>
    public static string Apply(string text)
    {
        if (!text.Any(c => Get(c) is not null)) return text;
        var result = new StringBuilder(text.Length + 8);
        foreach (char c in text)
        {
            if (Get(c) is { } parts) result.Append(parts);
            else result.Append(c);
        }

        return result.ToString();
    }
}
