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
/* Copyright 1996-2003 Glyph & Cog, LLC
 *
 * The CCITT stream implementation contained in this file is a C# port of pdf.js's port
 * of XPDF's implementation, made available under the Apache 2.0 open source license.
 */

using Majorsilence.PdfJs.Core;

namespace Majorsilence.PdfJs.Images;

/// <summary>Settings of the CCITT fax filter.</summary>
internal sealed record CcittOptions
{
    public int K { get; init; }
    public bool EndOfLine { get; init; }
    public bool ByteAlign { get; init; }
    public int Columns { get; init; } = 1728;
    public int Rows { get; init; }
    public bool EndOfBlock { get; init; } = true;
    public bool BlackIs1 { get; init; }
}

/// <summary>Decodes Group 3 and Group 4 fax data.</summary>
internal sealed class CcittDecoder
{
    private const int Eof = -2;
    private const int Pass = 0, Horizontal = 1, Vertical0 = 2, VerticalR1 = 3, VerticalL1 = 4, VerticalR2 = 5, VerticalL2 = 6,
        VerticalR3 = 7, VerticalL3 = 8;

    private readonly byte[] data;
    private readonly int end, columns;
    private readonly CcittOptions options;
    // Where the color changes on each line, starting with white.
    private readonly int[] codingLine, refLine;
    private int codingPos, row, inputBits, outputBits;
    private uint inputBuffer;
    private bool nextLine2D, rowsDone, eof, error;

    public CcittDecoder(byte[] data, int start, int end, CcittOptions options)
    {
        this.data = data;
        this.end = end;
        this.options = options;
        Position = start;
        columns = options.Columns;
        if (columns is < 1 or > 1 << 20) throw new PdfFormatException("Invalid CCITT Columns");
        codingLine = new int[columns + 2];
        refLine = new int[columns + 3];
        codingLine[0] = columns;
        nextLine2D = options.K < 0;

        int code;
        while ((code = LookBits(12)) == 0) EatBits(1);
        if (code == 1) EatBits(12);
        if (options.K > 0)
        {
            nextLine2D = LookBits(1) == 0;
            EatBits(1);
        }
    }

    /// <summary>Where the next byte will be read from.</summary>
    public int Position { get; private set; }

    /// <summary>Reads eight pixels, or returns -1 at the end.</summary>
    public int ReadByte()
    {
        if (eof) return -1;
        if (outputBits == 0)
        {
            if (rowsDone) eof = true;
            if (eof) return -1;
            error = false;
            if (nextLine2D) ReadLine2D();
            else ReadLine1D();
            if (!FinishLine()) return -1;
            outputBits = codingLine[0] > 0 ? codingLine[codingPos = 0] : codingLine[codingPos = 1];
            row++;
        }

        int c = 0, bits = 8;
        while (bits > 0)
        {
            int take = Math.Min(outputBits, bits);
            c <<= take;
            if ((codingPos & 1) == 0) c |= 0xff >> (8 - take);
            bits -= take;
            outputBits -= take;
            if (outputBits > 0) continue;
            if (codingLine[codingPos] < columns)
            {
                codingPos++;
                outputBits = codingLine[codingPos] - codingLine[codingPos - 1];
            }
            else
            {
                c <<= bits;
                bits = 0;
            }
        }

        return options.BlackIs1 ? c ^ 0xff : c;
    }

    private void ReadLine1D()
    {
        codingLine[0] = 0;
        codingPos = 0;
        int black = 0;
        while (codingLine[codingPos] < columns)
        {
            AddPixels(codingLine[codingPos] + ReadRun(black), black);
            black ^= 1;
        }
    }

    private int ReadRun(int black)
    {
        int length = 0, code;
        do
        {
            length += code = black != 0 ? GetBlackCode() : GetWhiteCode();
        } while (code >= 64);
        return length;
    }

    private void ReadLine2D()
    {
        int i = 0;
        for (; codingLine[i] < columns; i++) refLine[i] = codingLine[i];
        refLine[i++] = columns;
        refLine[i] = columns;
        codingLine[0] = 0;
        codingPos = 0;
        int refPos = 0, black = 0;

        void SkipPassed()
        {
            while (refLine[refPos] <= codingLine[codingPos] && refLine[refPos] < columns) refPos += 2;
        }

        while (codingLine[codingPos] < columns)
        {
            int code = GetTwoDimCode();
            switch (code)
            {
                case Pass:
                    AddPixels(refLine[refPos + 1], black);
                    if (refLine[refPos + 1] < columns) refPos += 2;
                    break;
                case Horizontal:
                    int first = ReadRun(black), second = ReadRun(black ^ 1);
                    AddPixels(codingLine[codingPos] + first, black);
                    if (codingLine[codingPos] < columns) AddPixels(codingLine[codingPos] + second, black ^ 1);
                    SkipPassed();
                    break;
                case Vertical0 or VerticalR1 or VerticalR2 or VerticalR3:
                    AddPixels(refLine[refPos] + code switch { Vertical0 => 0, VerticalR1 => 1, VerticalR2 => 2, _ => 3 }, black);
                    black ^= 1;
                    if (codingLine[codingPos] < columns)
                    {
                        refPos++;
                        SkipPassed();
                    }

                    break;
                case VerticalL1 or VerticalL2 or VerticalL3:
                    AddPixelsBack(refLine[refPos] - code switch { VerticalL1 => 1, VerticalL2 => 2, _ => 3 }, black);
                    black ^= 1;
                    if (codingLine[codingPos] < columns)
                    {
                        if (refPos > 0) refPos--;
                        else refPos++;
                        SkipPassed();
                    }

                    break;
                default:
                    AddPixels(columns, 0);
                    if (code == Eof) eof = true;
                    else error = true;
                    break;
            }
        }
    }

    // Deals with what may come between lines. Returns false if nothing more can be read.
    private bool FinishLine()
    {
        bool gotEol = false;
        if (options.ByteAlign) inputBits &= ~7;
        int code;
        if (!options.EndOfBlock && row == options.Rows - 1)
        {
            rowsDone = true;
        }
        else
        {
            code = LookBits(12);
            while (options.EndOfLine ? code != Eof && code != 1 : code == 0)
            {
                EatBits(1);
                code = LookBits(12);
            }

            if (code == 1)
            {
                EatBits(12);
                gotEol = true;
            }
            else if (code == Eof)
            {
                eof = true;
            }
        }

        if (!eof && options.K > 0 && !rowsDone)
        {
            nextLine2D = LookBits(1) == 0;
            EatBits(1);
        }

        if (options.EndOfBlock && gotEol && options.ByteAlign)
        {
            if (LookBits(12) != 1) return true;
            EatBits(12);
            if (options.K > 0) EatBits(1);
            for (int i = 0; i < 4 && options.K >= 0; i++)
            {
                LookBits(12);
                EatBits(12);
                if (options.K > 0)
                {
                    LookBits(1);
                    EatBits(1);
                }
            }

            eof = true;
        }
        else if (error && options.EndOfLine)
        {
            while (true)
            {
                code = LookBits(13);
                if (code == Eof)
                {
                    eof = true;
                    return false;
                }

                if (code >> 1 == 1) break;
                EatBits(1);
            }

            EatBits(12);
            if (options.K > 0)
            {
                EatBits(1);
                nextLine2D = (code & 1) == 0;
            }
        }

        return true;
    }

    private void AddPixels(int position, int black)
    {
        if (position <= codingLine[codingPos]) return;
        if (position > columns)
        {
            error = true;
            position = columns;
        }

        if (((codingPos & 1) ^ black) != 0) codingPos++;
        codingLine[codingPos] = position;
    }

    private void AddPixelsBack(int position, int black)
    {
        if (position >= codingLine[codingPos])
        {
            AddPixels(position, black);
            return;
        }

        if (position < 0)
        {
            error = true;
            position = 0;
        }

        while (codingPos > 0 && position < codingLine[codingPos - 1]) codingPos--;
        codingLine[codingPos] = position;
    }

    private bool FindCode(int start, int last, ReadOnlySpan<short> table, int limit, out int value)
    {
        for (int i = start; i <= last; i++)
        {
            int code = LookBits(i);
            if (code == Eof)
            {
                value = 1;
                return true;
            }

            code <<= last - i;
            if (limit != 0 && code < limit) continue;
            int index = (code - limit) * 2;
            if (index + 1 >= table.Length || table[index] != i) continue;
            EatBits(i);
            value = table[index + 1];
            return true;
        }

        value = 0;
        return false;
    }

    private bool Take(ReadOnlySpan<short> table, int index, out int value)
    {
        value = 0;
        if (index * 2 + 1 >= table.Length || table[index * 2] <= 0) return false;
        EatBits(table[index * 2]);
        value = table[index * 2 + 1];
        return true;
    }

    private int GetTwoDimCode()
    {
        int value;
        if (options.EndOfBlock)
        {
            int code = LookBits(7);
            if (code >= 0 && Take(CcittTables.TwoDimTable, code, out value)) return value;
        }
        else if (LookBits(1) != Eof && FindCode(1, 7, CcittTables.TwoDimTable, 0, out value))
        {
            return value;
        }

        return Eof;
    }

    private int GetWhiteCode()
    {
        int value;
        if (options.EndOfBlock)
        {
            int code = LookBits(12);
            if (code == Eof) return 1;
            if (code >> 5 == 0 ? Take(CcittTables.WhiteTable1, code, out value) : Take(CcittTables.WhiteTable2, code >> 3, out value))
                return value;
        }
        else if (FindCode(1, 9, CcittTables.WhiteTable2, 0, out value) || FindCode(11, 12, CcittTables.WhiteTable1, 0, out value))
        {
            return value;
        }

        EatBits(1);
        return 1;
    }

    private int GetBlackCode()
    {
        int value;
        if (options.EndOfBlock)
        {
            int code = LookBits(13);
            if (code == Eof) return 1;
            bool found = code >> 7 == 0 ? Take(CcittTables.BlackTable1, code, out value)
                : code >> 9 == 0 ? Take(CcittTables.BlackTable2, (code >> 1) - 64, out value)
                : Take(CcittTables.BlackTable3, code >> 7, out value);
            if (found) return value;
        }
        else if (FindCode(2, 6, CcittTables.BlackTable3, 0, out value) || FindCode(7, 12, CcittTables.BlackTable2, 64, out value) ||
                 FindCode(10, 13, CcittTables.BlackTable1, 0, out value))
        {
            return value;
        }

        EatBits(1);
        return 1;
    }

    private int LookBits(int count)
    {
        while (inputBits < count)
        {
            if (Position >= end)
            {
                if (inputBits == 0) return Eof;
                return (int)((inputBuffer << (count - inputBits)) & (0xffffu >> (16 - count)));
            }

            inputBuffer = (inputBuffer << 8) | data[Position++];
            inputBits += 8;
        }

        return (int)((inputBuffer >> (inputBits - count)) & (0xffffu >> (16 - count)));
    }

    private void EatBits(int count) => inputBits = Math.Max(0, inputBits - count);

    /// <summary>Decodes a whole image into rows of 1-bit pixels.</summary>
    public static byte[] Decode(byte[] data, CcittOptions options, int size)
    {
        var decoder = new CcittDecoder(data, 0, data.Length, options);
        var result = new byte[size];
        for (int i = 0; i < size; i++)
        {
            int b = decoder.ReadByte();
            if (b < 0)
            {
                // What is missing is left white.
                result.AsSpan(i).Fill(options.BlackIs1 ? (byte)0 : (byte)0xff);
                break;
            }

            result[i] = (byte)b;
        }

        return result;
    }
}
