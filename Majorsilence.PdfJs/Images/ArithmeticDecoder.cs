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

namespace Majorsilence.PdfJs.Images;

/// <summary>The adaptive arithmetic decoder that JPEG 2000 and JBIG2 share.</summary>
internal sealed class ArithmeticDecoder
{
    private static readonly (ushort Qe, byte NextMps, byte NextLps, bool Switch)[] States =
    [
        (0x5601, 1, 1, true),
        (0x3401, 2, 6, false),
        (0x1801, 3, 9, false),
        (0x0ac1, 4, 12, false),
        (0x0521, 5, 29, false),
        (0x0221, 38, 33, false),
        (0x5601, 7, 6, true),
        (0x5401, 8, 14, false),
        (0x4801, 9, 14, false),
        (0x3801, 10, 14, false),
        (0x3001, 11, 17, false),
        (0x2401, 12, 18, false),
        (0x1c01, 13, 20, false),
        (0x1601, 29, 21, false),
        (0x5601, 15, 14, true),
        (0x5401, 16, 14, false),
        (0x5101, 17, 15, false),
        (0x4801, 18, 16, false),
        (0x3801, 19, 17, false),
        (0x3401, 20, 18, false),
        (0x3001, 21, 19, false),
        (0x2801, 22, 19, false),
        (0x2401, 23, 20, false),
        (0x2201, 24, 21, false),
        (0x1c01, 25, 22, false),
        (0x1801, 26, 23, false),
        (0x1601, 27, 24, false),
        (0x1401, 28, 25, false),
        (0x1201, 29, 26, false),
        (0x1101, 30, 27, false),
        (0x0ac1, 31, 28, false),
        (0x09c1, 32, 29, false),
        (0x08a1, 33, 30, false),
        (0x0521, 34, 31, false),
        (0x0441, 35, 32, false),
        (0x02a1, 36, 33, false),
        (0x0221, 37, 34, false),
        (0x0141, 38, 35, false),
        (0x0111, 39, 36, false),
        (0x0085, 40, 37, false),
        (0x0049, 41, 38, false),
        (0x0025, 42, 39, false),
        (0x0015, 43, 40, false),
        (0x0009, 44, 41, false),
        (0x0005, 45, 42, false),
        (0x0001, 45, 43, false),
        (0x5601, 46, 46, false)
    ];

    private readonly byte[] data;
    private readonly int end;
    private int position, high, low, count, a;

    public ArithmeticDecoder(byte[] data, int start, int end)
    {
        this.data = data;
        this.end = end;
        position = start;
        high = At(start);
        ReadByte();
        high = ((high << 7) & 0xffff) | ((low >> 9) & 0x7f);
        low = (low << 7) & 0xffff;
        count -= 7;
        a = 0x8000;
    }

    private int At(int index) => index < end ? data[index] : 0xff;

    private void ReadByte()
    {
        if (At(position) == 0xff)
        {
            if (At(position + 1) > 0x8f)
            {
                low += 0xff00;
                count = 8;
            }
            else
            {
                position++;
                low += At(position) << 9;
                count = 7;
            }
        }
        else
        {
            position++;
            low += position < end ? data[position] << 8 : 0xff00;
            count = 8;
        }

        if (low > 0xffff)
        {
            high += low >> 16;
            low &= 0xffff;
        }
    }

    /// <summary>Decodes a bit. Each context holds its state in the upper seven bits and the likelier bit in the lowest.</summary>
    public int ReadBit(byte[] contexts, int index)
    {
        int context = contexts[index], likely = context & 1, bit;
        ref readonly var state = ref States[context >> 1];
        int qe = state.Qe, next;
        a -= qe;
        bool less;
        if (high < qe)
        {
            less = a >= qe;
            a = qe;
        }
        else
        {
            high -= qe;
            if ((a & 0x8000) != 0) return likely;
            less = a < qe;
        }

        if (less)
        {
            bit = likely ^ 1;
            if (state.Switch) likely = bit;
            next = state.NextLps;
        }
        else
        {
            bit = likely;
            next = state.NextMps;
        }

        do
        {
            if (count == 0) ReadByte();
            a <<= 1;
            high = ((high << 1) & 0xffff) | ((low >> 15) & 1);
            low = (low << 1) & 0xffff;
            count--;
        } while ((a & 0x8000) == 0);

        contexts[index] = (byte)((next << 1) | likely);
        return bit;
    }
}
