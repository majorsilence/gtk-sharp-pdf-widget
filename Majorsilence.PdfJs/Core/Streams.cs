/* Copyright 2012, 2021 Mozilla Foundation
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

internal abstract class BaseStream
{
    public int Pos { get; set; }
    public Dict? Dict { get; set; }

    /// <summary>The raw length where known, otherwise a hint. Zero means unknown.</summary>
    public abstract int LengthHint { get; }
    public virtual bool IsImageStream => false;

    /// <summary>Reads one byte, or -1 at the end.</summary>
    public abstract int GetByte();

    /// <summary>Reads everything that is left.</summary>
    public abstract ReadOnlySpan<byte> GetBytes();

    /// <summary>Reads up to <paramref name="length"/> bytes.</summary>
    public abstract ReadOnlySpan<byte> GetBytes(int length);

    public abstract void Reset();
    public abstract Stream MakeSubStream(int start, int length, Dict? dict = null);

    public int PeekByte()
    {
        int value = GetByte();
        if (value != -1) Pos--;
        return value;
    }

    public ReadOnlySpan<byte> PeekBytes(int length)
    {
        var bytes = GetBytes(length);
        Pos -= bytes.Length;
        return bytes;
    }

    public int GetUint16()
    {
        int b0 = GetByte(), b1 = GetByte();
        return b0 == -1 || b1 == -1 ? -1 : (b0 << 8) + b1;
    }

    public int GetInt32()
    {
        int b0 = GetByte(), b1 = GetByte(), b2 = GetByte(), b3 = GetByte();
        return (b0 << 24) + (b1 << 16) + (b2 << 8) + b3;
    }

    public string GetString(int length) => Encoding.Latin1.GetString(GetBytes(length));

    public void Skip(int count = 1) => Pos += count;
}

/// <summary>A window on a byte array.</summary>
internal sealed class Stream : BaseStream
{
    public Stream(byte[] bytes, int start, int length, Dict? dict = null)
    {
        Bytes = bytes;
        Start = Math.Clamp(start, 0, bytes.Length);
        End = (int)Math.Clamp((long)Start + length, Start, bytes.Length);
        Pos = Start;
        Dict = dict;
    }

    public Stream(byte[] bytes, Dict? dict = null) : this(bytes, 0, bytes.Length, dict)
    {
    }

    public byte[] Bytes { get; }
    public int Start { get; private set; }
    public int End { get; }
    public int Length => End - Start;
    public override int LengthHint => Length;

    public override int GetByte() => Pos >= End || Pos < 0 ? -1 : Bytes[Pos++];

    public override ReadOnlySpan<byte> GetBytes() => GetBytes(int.MaxValue);

    public override ReadOnlySpan<byte> GetBytes(int length)
    {
        int pos = Math.Clamp(Pos, 0, End);
        int end = (int)Math.Min((long)pos + length, End);
        Pos = end;
        return Bytes.AsSpan(pos, end - pos);
    }

    public ReadOnlySpan<byte> GetByteRange(int begin, int end)
    {
        end = Math.Min(end, End);
        begin = Math.Clamp(begin, 0, end);
        return Bytes.AsSpan(begin, end - begin);
    }

    public override void Reset() => Pos = Start;

    public void MoveStart() => Start = Pos;

    public override Stream MakeSubStream(int start, int length, Dict? dict = null) => new(Bytes, start, length, dict);
}

/// <summary>Base class for filters, which decode into a growing buffer as it is read.</summary>
internal abstract class DecodeStream(int lengthHint = 0) : BaseStream
{
    private int minBufferLength = 512;

    protected byte[] Buffer = [];
    protected int BufferLength;
    protected bool AtEnd;

    public override int LengthHint { get; } = lengthHint;

    /// <summary>Decodes some more data, or sets <see cref="AtEnd"/>.</summary>
    protected abstract void ReadBlock();

    protected byte[] EnsureBuffer(int requested)
    {
        if (requested <= Buffer.Length) return Buffer;

        while (minBufferLength < LengthHint && minBufferLength < 1 << 30) minBufferLength *= 2;
        long size = minBufferLength;
        while (size < requested) size *= 2;
        Array.Resize(ref Buffer, (int)Math.Min(size, Array.MaxLength));
        return Buffer;
    }

    public override int GetByte()
    {
        while (BufferLength <= Pos)
        {
            if (AtEnd) return -1;
            ReadBlock();
        }

        return Buffer[Pos++];
    }

    public override ReadOnlySpan<byte> GetBytes() => GetBytes(int.MaxValue);

    public override ReadOnlySpan<byte> GetBytes(int length)
    {
        long wanted = (long)Pos + length;
        while (!AtEnd && BufferLength < wanted) ReadBlock();

        int start = Math.Min(Pos, BufferLength);
        int end = (int)Math.Min(wanted, BufferLength);
        Pos = end;
        return Buffer.AsSpan(start, end - start);
    }

    public override void Reset() => Pos = 0;

    public override Stream MakeSubStream(int start, int length, Dict? dict = null)
    {
        while (!AtEnd && BufferLength <= (long)start + length) ReadBlock();
        return new Stream(Buffer, start, Math.Min(length, Math.Max(0, BufferLength - start)), dict);
    }
}

/// <summary>Joins the content streams of a page.</summary>
internal sealed class StreamsSequenceStream : DecodeStream
{
    private readonly Queue<BaseStream> streams;

    public StreamsSequenceStream(IEnumerable<BaseStream> streams) =>
        this.streams = new Queue<BaseStream>(streams.Where(s => !s.IsImageStream));

    protected override void ReadBlock()
    {
        if (!streams.TryDequeue(out var stream))
        {
            AtEnd = true;
            return;
        }

        var chunk = stream.GetBytes();
        // A line feed after each stream keeps a token or comment from running into the next one.
        int length = BufferLength + chunk.Length + 1;
        chunk.CopyTo(EnsureBuffer(length).AsSpan(BufferLength));
        Buffer[length - 1] = 0x0a;
        BufferLength = length;
    }
}
