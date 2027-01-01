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

using System.Text;

namespace Majorsilence.PdfJs.Core;

/// <summary>Thrown when a PDF is malformed in a way that cannot be worked around.</summary>
public class PdfFormatException(string message) : Exception(message);

/// <summary>Input ended in the middle of an object.</summary>
internal sealed class ParserEofException(string message) : PdfFormatException(message);

/// <summary>Splits a stream into PDF tokens.</summary>
internal sealed class Lexer
{
    private readonly StringBuilder text = new();
    private readonly IReadOnlySet<string>? knownCommands;
    private int current;

    /// <param name="stream">The data to read.</param>
    /// <param name="knownCommands">
    /// Valid commands and their prefixes, used to split commands that are glued together such as "q1".
    /// </param>
    public Lexer(BaseStream stream, IReadOnlySet<string>? knownCommands = null)
    {
        Stream = stream;
        this.knownCommands = knownCommands;
        NextChar();
    }

    public BaseStream Stream { get; }
    public int BeginInlineImagePos { get; private set; } = -1;

    public int NextChar() => current = Stream.GetByte();

    public static bool IsWhiteSpace(int ch) => ch is 0x20 or 0x09 or 0x0d or 0x0a;

    // What separates tokens also includes NUL and form feed.
    private static bool IsSeparator(int ch) => ch is 0 or 0x09 or 0x0a or 0x0c or 0x0d or 0x20;

    // '%' '(' ')' '/' '<' '>' '[' ']' '{' '}'
    private static bool IsSpecial(int ch) =>
        IsSeparator(ch) || ch is 0x25 or 0x28 or 0x29 or 0x2f or 0x3c or 0x3e or 0x5b or 0x5d or 0x7b or 0x7d;

    public static int ToHexDigit(int ch) => ch switch
    {
        >= '0' and <= '9' => ch & 0x0f,
        >= 'A' and <= 'F' or >= 'a' and <= 'f' => (ch & 0x0f) + 9,
        _ => -1
    };

    private object GetNumber()
    {
        int ch = current;
        double divideBy = 0; // Not 0 once past a decimal point.
        int sign = 1;

        if (ch == '-')
        {
            sign = -1;
            ch = NextChar();
            if (ch == '-') ch = NextChar(); // Adobe Reader ignores a double negative.
        }
        else if (ch == '+')
        {
            ch = NextChar();
        }

        while (ch is 0x0a or 0x0d) ch = NextChar();

        if (ch == '.')
        {
            divideBy = 10;
            ch = NextChar();
        }

        if (ch is < '0' or > '9')
        {
            if (IsWhiteSpace(ch) || ch is '(' or '<' or -1) return 0; // As Adobe Reader does.
            throw new PdfFormatException($"Invalid number: character code {ch}");
        }

        double value = ch - '0';
        while ((ch = NextChar()) >= 0)
        {
            if (ch is >= '0' and <= '9')
            {
                if (divideBy != 0) divideBy *= 10;
                value = value * 10 + (ch - '0');
            }
            else if (ch == '.')
            {
                if (divideBy != 0) break; // A number has only one point.
                divideBy = 1;
            }
            else if (ch != '-') // Adobe ignores a minus sign in the middle.
            {
                break;
            }
        }

        if (divideBy != 0) value /= divideBy;
        value *= sign;
        if (value is >= int.MinValue and <= int.MaxValue && value == Math.Floor(value)) return (int)value;
        return value;
    }

    private string GetString()
    {
        int depth = 1;
        text.Clear();

        int ch = NextChar();
        while (ch >= 0)
        {
            switch (ch)
            {
                case '(':
                    depth++;
                    text.Append('(');
                    break;
                case ')':
                    if (--depth == 0)
                    {
                        NextChar();
                        return text.ToString();
                    }

                    text.Append(')');
                    break;
                case '\\':
                    ch = NextChar();
                    if (ch is >= '0' and <= '7')
                    {
                        int code = 0;
                        for (int i = 0; i < 3 && ch is >= '0' and <= '7'; i++)
                        {
                            code = (code << 3) + (ch & 0x0f);
                            ch = NextChar();
                        }

                        text.Append((char)(code & 0xff));
                        continue; // The next character is already read.
                    }

                    switch (ch)
                    {
                        case -1: return text.ToString();
                        case 'n': text.Append('\n'); break;
                        case 'r': text.Append('\r'); break;
                        case 't': text.Append('\t'); break;
                        case 'b': text.Append('\b'); break;
                        case 'f': text.Append('\f'); break;
                        case 0x0a: break; // A line continuation.
                        case 0x0d:
                            if (Stream.PeekByte() == 0x0a) NextChar();
                            break;
                        default: text.Append((char)ch); break;
                    }

                    break;
                default:
                    text.Append((char)ch);
                    break;
            }

            ch = NextChar();
        }

        return text.ToString();
    }

    private Name GetName()
    {
        text.Clear();
        int ch;
        while ((ch = NextChar()) >= 0 && !IsSpecial(ch))
        {
            if (ch != '#')
            {
                text.Append((char)ch);
                continue;
            }

            ch = NextChar();
            if (ch < 0 || IsSpecial(ch))
            {
                text.Append('#');
                break;
            }

            int high = ToHexDigit(ch);
            if (high == -1)
            {
                text.Append('#').Append((char)ch);
                continue;
            }

            int previous = ch;
            ch = NextChar();
            int low = ToHexDigit(ch);
            if (low != -1)
            {
                text.Append((char)((high << 4) | low));
                continue;
            }

            text.Append('#').Append((char)previous);
            if (ch < 0 || IsSpecial(ch)) break;
            text.Append((char)ch);
        }

        return new Name(text.ToString());
    }

    private string GetHexString()
    {
        text.Clear();
        int first = -1;
        for (int ch = current; ch >= 0; ch = NextChar())
        {
            if (ch == '>')
            {
                NextChar();
                break;
            }

            int digit = ToHexDigit(ch);
            if (digit == -1) continue;
            if (first == -1)
            {
                first = digit;
            }
            else
            {
                text.Append((char)((first << 4) | digit));
                first = -1;
            }
        }

        // A missing final digit is taken to be 0.
        if (first != -1) text.Append((char)(first << 4));
        return text.ToString();
    }

    /// <summary>Reads the next token, or <see cref="Primitives.Eof"/>.</summary>
    public object? GetObj()
    {
        bool comment = false;
        int ch = current;
        while (true)
        {
            if (ch < 0) return Primitives.Eof;
            if (comment)
            {
                if (ch is 0x0a or 0x0d) comment = false;
            }
            else if (ch == '%')
            {
                comment = true;
            }
            else if (!IsSeparator(ch))
            {
                break;
            }

            ch = NextChar();
        }

        switch (ch)
        {
            case >= '0' and <= '9' or '+' or '-' or '.':
                return GetNumber();
            case '(':
                return GetString();
            case '/':
                return GetName();
            case '[' or ']' or '{' or '}':
                NextChar();
                return new Cmd(((char)ch).ToString());
            case '<':
                if (NextChar() != '<') return GetHexString();
                NextChar();
                return new Cmd("<<");
            case '>':
                if (NextChar() != '>') return new Cmd(">");
                NextChar();
                return new Cmd(">>");
            case ')':
                NextChar(); // Consumed, so that a caller that retries cannot loop forever.
                throw new PdfFormatException("Illegal character: )");
        }

        string str = ((char)ch).ToString();
        // A command cannot start with a non-visible character, but the next one may start a command.
        if (ch is < 0x20 or > 0x7f && Stream.PeekByte() is >= 0x20 and <= 0x7f)
        {
            NextChar();
            return new Cmd(str);
        }

        bool known = knownCommands?.Contains(str) == true;
        while ((ch = NextChar()) >= 0 && !IsSpecial(ch))
        {
            string longer = str + (char)ch;
            if (known && !knownCommands!.Contains(longer)) break;
            if (str.Length == 128) throw new PdfFormatException("Command token too long");
            str = longer;
            known = knownCommands?.Contains(str) == true;
        }

        switch (str)
        {
            case "true": return true;
            case "false": return false;
            case "null": return null;
            case "BI":
                BeginInlineImagePos = Stream.Pos;
                break;
        }

        return new Cmd(str);
    }

    public void SkipToNextLine()
    {
        for (int ch = current; ch >= 0; ch = NextChar())
        {
            if (ch == 0x0d)
            {
                if (NextChar() == 0x0a) NextChar();
                return;
            }

            if (ch == 0x0a)
            {
                NextChar();
                return;
            }
        }
    }
}
