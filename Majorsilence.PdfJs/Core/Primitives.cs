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

using System.Diagnostics.CodeAnalysis;

namespace Majorsilence.PdfJs.Core;

// PDF objects are held as plain objects: null, bool, int or double, string (one char per
// byte), Name, Cmd, Ref, Dict, List<object?> for arrays, and BaseStream.

internal sealed record Name(string Value)
{
    public override string ToString() => Value;
}

internal sealed record Cmd(string Value)
{
    public override string ToString() => Value;
}

internal sealed record Ref(int Num, int Gen)
{
    /// <summary>Reads what <see cref="ToString"/> writes.</summary>
    public static Ref? Parse(string? text)
    {
        if (text?.IndexOf('R') is not (> 0 and var end) || !int.TryParse(text.AsSpan(0, end), out int num)) return null;
        return end == text.Length - 1 ? new Ref(num, 0) : int.TryParse(text.AsSpan(end + 1), out int gen) ? new Ref(num, gen) : null;
    }

    public override string ToString() => Gen == 0 ? $"{Num}R" : $"{Num}R{Gen}";
}

/// <summary>Resolves indirect references.</summary>
internal interface IObjectSource
{
    object? Fetch(Ref reference, bool suppressEncryption = false);
}

internal static class Primitives
{
    public static readonly object Eof = new();

    public static bool IsName(object? value, string name) => value is Name n && n.Value == name;

    public static bool IsCmd(object? value, string cmd) => value is Cmd c && c.Value == cmd;

    public static bool IsDict(object? value, string type) => value is Dict d && IsName(d.Get("Type"), type);

    public static bool IsNumber(object? value) => value is int or double;

    public static double ToNumber(object? value, double fallback = 0) => value switch
    {
        int i => i,
        double d => d,
        _ => fallback
    };

    public static object? FetchIfRef(this IObjectSource? source, object? value) =>
        value is Ref r && source is not null ? source.Fetch(r) : value;
}

internal sealed class Dict(IObjectSource? xref = null)
{
    private readonly Dictionary<string, object?> map = new();

    public IObjectSource? Xref { get; set; } = xref;
    public string? ObjId { get; set; }
    public bool SuppressEncryption { get; set; }

    public int Count => map.Count;
    public IEnumerable<string> Keys => map.Keys;
    public IEnumerable<KeyValuePair<string, object?>> RawEntries => map;

    private object? Resolve(object? value) =>
        value is Ref r && Xref is not null ? Xref.Fetch(r, SuppressEncryption) : value;

    /// <summary>Gets a value, following an indirect reference.</summary>
    public object? Get(string key) => Resolve(map.GetValueOrDefault(key));

    /// <summary>Gets a value by its abbreviated or full name, as inline images allow either.</summary>
    public object? Get(string key, string alternative) =>
        Resolve(map.TryGetValue(key, out var value) ? value : map.GetValueOrDefault(alternative));

    /// <summary>Gets an array with its elements dereferenced too, or null when the value is not one.</summary>
    public List<object?>? GetArray(string key, string? alternative = null)
    {
        var value = alternative is null ? Get(key) : Get(key, alternative);
        return (value as List<object?>)?.ConvertAll(Resolve);
    }

    public object? GetRaw(string key) => map.GetValueOrDefault(key);
    public bool Has(string key) => map.ContainsKey(key);
    public void Set(string key, object? value) => map[key] = value;
    public void Remove(string key) => map.Remove(key);
    public void SetIfNotExists(string key, object? value) => map.TryAdd(key, value);

    public double GetNumber(string key, double fallback = 0) => Primitives.ToNumber(Get(key), fallback);
    public int GetInt(string key, int fallback = 0) => Get(key) is int i ? i : fallback;
    public string? GetName(string key) => (Get(key) as Name)?.Value;
    public Dict? GetDict(string key) => Get(key) as Dict;

    public bool TryGetNumbers(string key, int count, [NotNullWhen(true)] out double[]? numbers)
    {
        numbers = null;
        var array = GetArray(key);
        if (array is null || array.Count != count || !array.TrueForAll(Primitives.IsNumber)) return false;
        numbers = array.ConvertAll(v => Primitives.ToNumber(v)).ToArray();
        return true;
    }

    public Dict Clone()
    {
        var copy = new Dict(Xref) { ObjId = ObjId, SuppressEncryption = SuppressEncryption };
        foreach (var (key, value) in map) copy.map[key] = value;
        return copy;
    }

    /// <summary>Merges dictionaries; earlier ones win. Optionally merges nested dictionaries one level down.</summary>
    public static Dict Merge(IObjectSource? xref, IEnumerable<Dict?> dicts, bool mergeSubDicts = false)
    {
        var merged = new Dict(xref);
        var owned = new HashSet<string>();
        foreach (var dict in dicts)
        {
            if (dict is null) continue;
            foreach (var (key, value) in dict.map)
            {
                if (merged.map.TryAdd(key, value)) continue;
                if (!mergeSubDicts || value is not Dict sub || merged.map[key] is not Dict target) continue;

                // Copy before adding to it, as the first one belongs to the document.
                if (owned.Add(key)) merged.map[key] = target = target.Clone();
                foreach (var (subKey, subValue) in sub.map) target.map.TryAdd(subKey, subValue);
            }
        }

        return merged;
    }
}
