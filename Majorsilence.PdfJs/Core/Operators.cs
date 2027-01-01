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

namespace Majorsilence.PdfJs.Core;

/// <summary>The content stream operators and how many operands each takes.</summary>
internal static class Operators
{
    public readonly record struct Info(int NumArgs, bool VariableArgs);

    public static readonly IReadOnlyDictionary<string, Info> Map = Create();

    /// <summary>The operators, and the prefixes of literals that start with one.</summary>
    public static readonly IReadOnlySet<string> KnownCommands = new HashSet<string>(Map.Keys)
    {
        "BM", "BD", "true", "fa", "fal", "fals", "false", "nu", "nul", "null"
    };

    private static Dictionary<string, Info> Create()
    {
        var map = new Dictionary<string, Info>();
        void Add(int count, string names, bool variable = false)
        {
            foreach (string name in names.Split(' ')) map[name] = new Info(count, variable);
        }

        Add(0, "q Q h S s f F f* B B* b b* n W W* BT ET T* BI ID EI EMC BX EX");
        Add(1, "w J j M ri i gs Tc Tw Tz TL Tr Ts Tj TJ ' CS cs G g sh Do MP BMC");
        Add(2, "d m l Td TD Tf d0 DP BDC");
        Add(3, "\" RG rg");
        Add(4, "v y re K k SC sc");
        Add(6, "cm c Tm d1");
        Add(4, "SC sc", variable: true);
        Add(33, "SCN scn", variable: true);
        return map;
    }
}
