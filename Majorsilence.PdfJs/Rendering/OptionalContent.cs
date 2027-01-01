/* Copyright 2020 Mozilla Foundation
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

namespace Majorsilence.PdfJs.Rendering;

/// <summary>Works out which layers of a document are shown.</summary>
internal sealed class OptionalContent
{
    private const int MaxNesting = 20;

    private readonly IObjectSource xref;
    private readonly HashSet<Ref> hidden = [];

    public OptionalContent(XRef xref)
    {
        this.xref = xref;
        try
        {
            if (xref.Root.GetDict("OCProperties") is not { } properties || properties.GetDict("D") is not { } config) return;
            if (config.GetName("BaseState") == "OFF") hidden.UnionWith(Refs(properties.Get("OCGs")));
            hidden.ExceptWith(Refs(config.Get("ON")));
            hidden.UnionWith(Refs(config.Get("OFF")));
        }
        catch (Exception ex) when (XRef.IsRecoverable(ex))
        {
            // Show everything.
        }
    }

    private static IEnumerable<Ref> Refs(object? value) => (value as List<object?>)?.OfType<Ref>() ?? [];

    /// <summary>Whether content that belongs to a group, or to a membership dictionary, is shown.</summary>
    public bool IsVisible(object? group)
    {
        if (hidden.Count == 0 || group is null) return true;
        if (group is Ref reference && hidden.Contains(reference)) return false;
        if (xref.FetchIfRef(group) is not Dict dict || dict.GetName("Type") != "OCMD") return true;
        if (dict.Get("VE") is List<object?> expression) return Evaluate(expression, 0);

        var groups = dict.GetRaw("OCGs") is Ref single && xref.FetchIfRef(single) is Dict
            ? [single]
            : Refs(dict.Get("OCGs")).ToList();
        if (groups.Count == 0) return true;
        return dict.GetName("P") switch
        {
            "AllOn" => !groups.Exists(hidden.Contains),
            "AnyOff" => groups.Exists(hidden.Contains),
            "AllOff" => groups.TrueForAll(hidden.Contains),
            _ => !groups.TrueForAll(hidden.Contains)
        };
    }

    private bool Evaluate(List<object?> expression, int depth)
    {
        if (depth > MaxNesting || expression.Count < 2) return true;
        string? operation = (xref.FetchIfRef(expression[0]) as Name)?.Value;
        var values = expression.Skip(1).Select(e =>
            xref.FetchIfRef(e) is List<object?> nested ? Evaluate(nested, depth + 1) : e is not Ref r || !hidden.Contains(r));
        return operation switch { "And" => values.All(v => v), "Or" => values.Any(v => v), "Not" => !values.First(), _ => true };
    }
}
