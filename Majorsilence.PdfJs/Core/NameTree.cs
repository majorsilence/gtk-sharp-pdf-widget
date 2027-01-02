/* Copyright 2021 Mozilla Foundation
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
namespace Majorsilence.PdfJs.Core;

/// <summary>Reads the trees in which PDFs keep sorted names or numbers.</summary>
internal static class NameTree
{
    /// <summary>Gets everything in a tree of names.</summary>
    public static List<(string Key, object? Value)> ReadNames(XRef xref, object? root) =>
        Read(xref, root, "Names").Where(e => e.Key is string).Select(e => ((string)e.Key!, e.Value)).ToList();

    /// <summary>Gets everything in a tree of numbers.</summary>
    public static List<(int Key, object? Value)> ReadNumbers(XRef xref, object? root) =>
        Read(xref, root, "Nums").Where(e => e.Key is int).Select(e => ((int)e.Key!, e.Value)).ToList();

    // The values are not dereferenced.
    private static IEnumerable<(object? Key, object? Value)> Read(XRef xref, object? root, string key)
    {
        var seen = new HashSet<Ref>();
        var queue = new Queue<object?>([root]);
        while (queue.TryDequeue(out var raw))
        {
            if (raw is Ref reference && !seen.Add(reference)) continue;
            Dict? node;
            List<object?> kids, entries;
            try
            {
                node = xref.FetchIfRef(raw) as Dict;
                kids = node?.Get("Kids") as List<object?> ?? [];
                entries = node?.Get(key) as List<object?> ?? [];
            }
            catch (Exception ex) when (XRef.IsRecoverable(ex))
            {
                continue;
            }

            foreach (var kid in kids) queue.Enqueue(kid);
            for (int i = 0; i + 1 < entries.Count; i += 2) yield return (xref.FetchIfRef(entries[i]), entries[i + 1]);
        }
    }
}
