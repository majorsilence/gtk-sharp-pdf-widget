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

using Majorsilence.PdfJs.Core;

namespace Majorsilence.PdfJs.Graphics;

/// <summary>A PDF function, which maps input numbers to output numbers.</summary>
internal abstract class PdfFunction(int inputs, int outputs)
{
    private const int MaxDepth = 16;

    public int Inputs => inputs;
    public int Outputs => outputs;

    public abstract void Evaluate(ReadOnlySpan<double> input, Span<double> output);

    public static PdfFunction Parse(IObjectSource xref, object? value, int depth = 0)
    {
        if (depth > MaxDepth) throw new PdfFormatException("Functions are nested too deeply");
        value = xref.FetchIfRef(value);
        if (value is List<object?> list)
        {
            var parts = list.ConvertAll(item => Parse(xref, item, depth + 1));
            if (parts.Count == 1) return parts[0];
            if (parts.Count == 0 || parts.Exists(p => p.Outputs != 1 || p.Inputs != parts[0].Inputs))
                throw new PdfFormatException("Invalid array of functions");
            return new JoinedFunction(parts);
        }

        var dict = value as Dict ?? (value as BaseStream)?.Dict ?? throw new PdfFormatException("Invalid function");
        return dict.GetInt("FunctionType", -1) switch
        {
            0 => new SampledFunction(value as BaseStream ?? throw new PdfFormatException("Invalid sampled function"), dict),
            2 => new ExponentialFunction(dict),
            3 => new StitchedFunction(dict, GetFunctions(xref, dict, depth)),
            4 => new PostScriptFunction(value as BaseStream ?? throw new PdfFormatException("Invalid function"), dict),
            var type => throw new PdfFormatException($"Unknown function type: {type}")
        };
    }

    private static List<PdfFunction> GetFunctions(IObjectSource xref, Dict dict, int depth) =>
        (dict.Get("Functions") as List<object?>)?.ConvertAll(f => Parse(xref, f, depth + 1)) ?? [];

    protected static double[]? Numbers(Dict dict, string key) =>
        dict.GetArray(key)?.ConvertAll(v => Primitives.ToNumber(v)).ToArray();

    protected static double[] Required(Dict dict, string key) =>
        Numbers(dict, key) is { Length: > 1 } numbers && numbers.Length % 2 == 0
            ? numbers
            : throw new PdfFormatException($"Function has no valid {key}");

    protected static double Interpolate(double x, double xMin, double xMax, double yMin, double yMax) =>
        xMin == xMax ? yMin : yMin + (x - xMin) * ((yMax - yMin) / (xMax - xMin));

    // Unlike Math.Clamp, this accepts limits that are the wrong way round.
    protected static double Limit(double value, double min, double max) => Math.Min(Math.Max(value, min), max);
}

internal sealed class JoinedFunction(List<PdfFunction> parts) : PdfFunction(parts[0].Inputs, parts.Count)
{
    public override void Evaluate(ReadOnlySpan<double> input, Span<double> output)
    {
        for (int i = 0; i < parts.Count; i++) parts[i].Evaluate(input, output.Slice(i, 1));
    }
}

internal sealed class SampledFunction : PdfFunction
{
    private const int MaxInputs = 12;
    private const long MaxSamples = 1 << 26;

    private readonly double[] domain, range, encode, decode, samples;
    private readonly int[] size;

    public SampledFunction(BaseStream stream, Dict dict)
        : base(Required(dict, "Domain").Length / 2, Required(dict, "Range").Length / 2)
    {
        domain = Required(dict, "Domain");
        range = Required(dict, "Range");
        size = (Numbers(dict, "Size") ?? []).Select(s => (int)s).ToArray();
        if (size.Length < Inputs || Inputs > MaxInputs || size.Any(s => s < 1))
            throw new PdfFormatException("Invalid sampled function size");
        encode = Numbers(dict, "Encode") is { } e && e.Length >= Inputs * 2
            ? e
            : size.SelectMany(s => new[] { 0.0, s - 1 }).ToArray();
        decode = Numbers(dict, "Decode") is { } d && d.Length >= Outputs * 2 ? d : range;

        int bits = dict.GetInt("BitsPerSample");
        long count = Outputs;
        for (int i = 0; i < Inputs; i++) count = Math.Min(count * size[i], MaxSamples + 1);
        if (bits is < 1 or > 32 || count > MaxSamples) throw new PdfFormatException("Invalid sampled function");

        samples = new double[count];
        double scale = 1 / (Math.Pow(2, bits) - 1);
        ulong buffer = 0;
        int available = 0;
        for (int i = 0; i < samples.Length; i++)
        {
            while (available < bits)
            {
                buffer = (buffer << 8) | (uint)Math.Max(0, stream.GetByte());
                available += 8;
            }

            available -= bits;
            samples[i] = (buffer >> available) * scale;
            buffer &= (1UL << available) - 1;
        }
    }

    public override void Evaluate(ReadOnlySpan<double> input, Span<double> output)
    {
        int vertexCount = 1 << Inputs;
        Span<int> vertices = vertexCount <= 64 ? stackalloc int[vertexCount] : new int[vertexCount];
        Span<double> weights = vertexCount <= 64 ? stackalloc double[vertexCount] : new double[vertexCount];
        vertices[0] = 0;
        weights[0] = 1;
        int used = 1, step = Outputs;
        for (int i = 0; i < Inputs; i++)
        {
            double x = Limit(input[i], domain[2 * i], domain[2 * i + 1]);
            double e = Interpolate(x, domain[2 * i], domain[2 * i + 1], encode[2 * i], encode[2 * i + 1]);
            e = Limit(double.IsFinite(e) ? e : 0, 0, size[i] - 1);
            int floor = (int)e;
            double fraction = e - floor;
            for (int j = 0; j < used; j++) vertices[j] += floor * step;
            // Nothing to interpolate when the input falls exactly on a sample.
            if (fraction > 0)
            {
                for (int j = 0; j < used; j++)
                {
                    vertices[used + j] = vertices[j] + step;
                    weights[used + j] = weights[j] * fraction;
                    weights[j] *= 1 - fraction;
                }

                used *= 2;
            }

            step *= size[i];
        }

        for (int j = 0; j < Outputs; j++)
        {
            double sum = 0;
            for (int i = 0; i < used; i++) sum += samples[vertices[i] + j] * weights[i];
            output[j] = Limit(Interpolate(sum, 0, 1, decode[2 * j], decode[2 * j + 1]), range[2 * j], range[2 * j + 1]);
        }
    }
}

internal sealed class ExponentialFunction(Dict dict) : PdfFunction(1, (Numbers(dict, "C0") ?? [0]).Length)
{
    private readonly double[] c0 = Numbers(dict, "C0") ?? [0];
    private readonly double[] c1 = Numbers(dict, "C1") ?? [1];
    private readonly double exponent = dict.GetNumber("N", 1);

    public override void Evaluate(ReadOnlySpan<double> input, Span<double> output)
    {
        double x = exponent == 1 ? input[0] : Math.Pow(input[0], exponent);
        for (int i = 0; i < c0.Length; i++) output[i] = c0[i] + x * ((i < c1.Length ? c1[i] : c0[i]) - c0[i]);
    }
}

internal sealed class StitchedFunction : PdfFunction
{
    private readonly List<PdfFunction> parts;
    private readonly double[] domain, bounds, encode;

    public StitchedFunction(Dict dict, List<PdfFunction> parts) : base(1, parts.Count > 0 ? parts[0].Outputs : 0)
    {
        this.parts = parts;
        domain = Required(dict, "Domain");
        bounds = Numbers(dict, "Bounds") ?? [];
        encode = Numbers(dict, "Encode") ?? [];
        if (parts.Count == 0 || parts.Exists(p => p.Inputs != 1 || p.Outputs != Outputs) ||
            bounds.Length < parts.Count - 1 || encode.Length < parts.Count * 2)
        {
            throw new PdfFormatException("Invalid stitched function");
        }
    }

    public override void Evaluate(ReadOnlySpan<double> input, Span<double> output)
    {
        double value = Limit(input[0], domain[0], domain[1]);
        int i = 0;
        while (i < parts.Count - 1 && value >= bounds[i]) i++;
        double min = i > 0 ? bounds[i - 1] : domain[0], max = i < parts.Count - 1 ? bounds[i] : domain[1];
        Span<double> mapped = [Interpolate(value, min, max, encode[2 * i], encode[2 * i + 1])];
        parts[i].Evaluate(mapped, output);
    }
}

/// <summary>A PostScript calculator function, run by a small stack machine.</summary>
internal sealed class PostScriptFunction : PdfFunction
{
    private const int StackSize = 100;

    private readonly double[] domain, range;
    private readonly List<object> program;

    public PostScriptFunction(BaseStream stream, Dict dict)
        : base(Required(dict, "Domain").Length / 2, Required(dict, "Range").Length / 2)
    {
        domain = Required(dict, "Domain");
        range = Required(dict, "Range");
        var lexer = new Lexer(new Core.Stream(stream.GetBytes().ToArray()));
        if (!Primitives.IsCmd(lexer.GetObj(), "{")) throw new PdfFormatException("Invalid PostScript function");
        program = ParseBlock(lexer, 0);
    }

    private static List<object> ParseBlock(Lexer lexer, int depth)
    {
        if (depth > 32) throw new PdfFormatException("PostScript function is nested too deeply");
        var block = new List<object>();
        while (true)
        {
            switch (lexer.GetObj())
            {
                case int i: block.Add((double)i); break;
                case double d: block.Add(d); break;
                case bool b: block.Add(b ? 1.0 : 0.0); break;
                case Cmd { Value: "{" }: block.Add(ParseBlock(lexer, depth + 1)); break;
                case Cmd { Value: "}" }: return block;
                case Cmd cmd: block.Add(cmd.Value); break;
                default: throw new PdfFormatException("Invalid PostScript function");
            }
        }
    }

    private ref struct Machine(Span<double> stack)
    {
        private readonly Span<double> stack = stack;
        public int Count;

        public void Push(double value)
        {
            if (Count >= stack.Length) throw new PdfFormatException("PostScript function stack overflow");
            stack[Count++] = value;
        }

        public double Pop() => Count > 0 ? stack[--Count] : throw new PdfFormatException("PostScript function stack underflow");

        public void Run(List<object> block)
        {
            for (int i = 0; i < block.Count; i++)
            {
                switch (block[i])
                {
                    case double number:
                        Push(number);
                        break;
                    case List<object> first when i + 1 < block.Count && block[i + 1] is "if":
                        i++;
                        if (Pop() != 0) Run(first);
                        break;
                    case List<object> first when i + 2 < block.Count && block[i + 1] is List<object> second && block[i + 2] is "ifelse":
                        i += 2;
                        Run(Pop() != 0 ? first : second);
                        break;
                    case string name:
                        Execute(name);
                        break;
                    default:
                        throw new PdfFormatException("Invalid PostScript function");
                }
            }
        }

        private void Execute(string name)
        {
            double a, b;
            switch (name)
            {
                case "abs": Push(Math.Abs(Pop())); break;
                case "neg": Push(-Pop()); break;
                case "ceiling": Push(Math.Ceiling(Pop())); break;
                case "floor": Push(Math.Floor(Pop())); break;
                case "round": Push(Math.Floor(Pop() + 0.5)); break;
                case "truncate" or "cvi": Push(Math.Truncate(Pop())); break;
                case "cvr": break;
                case "sqrt": Push(Math.Sqrt(Math.Max(0, Pop()))); break;
                case "ln": Push(Math.Log(Pop())); break;
                case "log": Push(Math.Log10(Pop())); break;
                case "sin": Push(Math.Sin(Pop() % 360 * Math.PI / 180)); break;
                case "cos": Push(Math.Cos(Pop() % 360 * Math.PI / 180)); break;
                case "add": b = Pop(); Push(Pop() + b); break;
                case "sub": b = Pop(); Push(Pop() - b); break;
                case "mul": b = Pop(); Push(Pop() * b); break;
                case "div": b = Pop(); a = Pop(); Push(b == 0 ? 0 : a / b); break;
                case "idiv": b = Math.Truncate(Pop()); a = Math.Truncate(Pop()); Push(b == 0 ? 0 : Math.Truncate(a / b)); break;
                case "mod": b = Pop(); a = Pop(); Push(b == 0 ? 0 : a % b); break;
                case "exp": b = Pop(); Push(Math.Pow(Pop(), b)); break;
                case "atan":
                    b = Pop();
                    a = Math.Atan2(Pop(), b) * 180 / Math.PI;
                    Push(a < 0 ? a + 360 : a);
                    break;
                case "eq": b = Pop(); Push(Pop() == b ? 1 : 0); break;
                case "ne": b = Pop(); Push(Pop() != b ? 1 : 0); break;
                case "gt": b = Pop(); Push(Pop() > b ? 1 : 0); break;
                case "ge": b = Pop(); Push(Pop() >= b ? 1 : 0); break;
                case "lt": b = Pop(); Push(Pop() < b ? 1 : 0); break;
                case "le": b = Pop(); Push(Pop() <= b ? 1 : 0); break;
                case "and": b = Pop(); Push((int)Pop() & (int)b); break;
                case "or": b = Pop(); Push((int)Pop() | (int)b); break;
                case "xor": b = Pop(); Push((int)Pop() ^ (int)b); break;
                case "not": a = Pop(); Push(a is 0 or 1 ? 1 - a : ~(int)a); break;
                case "bitshift":
                    int shift = (int)Pop();
                    int bits = (int)Pop();
                    Push(shift >= 0 ? bits << shift : bits >> -shift);
                    break;
                case "true": Push(1); break;
                case "false": Push(0); break;
                case "pop": Pop(); break;
                case "dup": a = Pop(); Push(a); Push(a); break;
                case "exch": b = Pop(); a = Pop(); Push(b); Push(a); break;
                case "copy":
                    int count = (int)Pop();
                    if (count < 0 || count > Count) throw new PdfFormatException("Invalid copy in PostScript function");
                    for (int i = 0, start = Count - count; i < count; i++) Push(stack[start + i]);
                    break;
                case "index":
                    int index = (int)Pop();
                    if (index < 0 || index >= Count) throw new PdfFormatException("Invalid index in PostScript function");
                    Push(stack[Count - 1 - index]);
                    break;
                case "roll":
                    int by = (int)Pop(), size = (int)Pop();
                    if (size < 0 || size > Count) throw new PdfFormatException("Invalid roll in PostScript function");
                    if (size == 0) break;
                    by = (by % size + size) % size;
                    var window = stack.Slice(Count - size, size);
                    window.Reverse();
                    window[..by].Reverse();
                    window[by..].Reverse();
                    break;
                default: throw new PdfFormatException($"Unknown PostScript operator: {name}");
            }
        }
    }

    public override void Evaluate(ReadOnlySpan<double> input, Span<double> output)
    {
        var machine = new Machine(stackalloc double[StackSize]);
        for (int i = 0; i < Inputs; i++) machine.Push(Limit(input[i], domain[2 * i], domain[2 * i + 1]));
        machine.Run(program);
        for (int i = Outputs - 1; i >= 0; i--)
        {
            double value = machine.Pop();
            output[i] = Limit(double.IsNaN(value) ? 0 : value, range[2 * i], range[2 * i + 1]);
        }
    }
}
