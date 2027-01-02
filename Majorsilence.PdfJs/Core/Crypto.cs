/* Copyright 2012, 2026 Mozilla Foundation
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

using System.Security.Cryptography;
using System.Text;

namespace Majorsilence.PdfJs.Core;

/// <summary>The PDF is encrypted and the password is missing or wrong.</summary>
public sealed class PdfPasswordException(string message) : Exception(message);

/// <summary>Derives the file key from a password and makes the decryptor for each object.</summary>
internal sealed class CipherFactory
{
    private static readonly byte[] Padding =
    [
        0x28, 0xbf, 0x4e, 0x5e, 0x4e, 0x75, 0x8a, 0x41, 0x64, 0x00, 0x4e, 0x56, 0xff, 0xfa, 0x01, 0x08,
        0x2e, 0x2e, 0x00, 0xb6, 0xd0, 0x68, 0x3e, 0x80, 0x2f, 0x0c, 0xa9, 0xfe, 0x64, 0x53, 0x69, 0x7a
    ];

    private readonly int algorithm;
    private readonly Dict? cryptFilters;
    private readonly byte[]? key;

    public CipherFactory(Dict dict, string fileId, string? password)
    {
        if (dict.GetName("Filter") != "Standard") throw new PdfFormatException("Unknown encryption method");
        algorithm = dict.GetInt("V", -1);
        if (algorithm is not (1 or 2 or 4 or 5)) throw new PdfFormatException("Unsupported encryption algorithm");

        if (algorithm >= 4)
        {
            cryptFilters = dict.GetDict("CF");
            // Its strings are not encrypted, and decrypting them would need this object.
            if (cryptFilters is not null) cryptFilters.SuppressEncryption = true;
            StreamFilter = dict.GetName("StmF") ?? "Identity";
            StringFilter = dict.GetName("StrF") ?? "Identity";
            EmbeddedFilter = dict.GetName("EFF") ?? StreamFilter;
        }

        int keyLength = dict.GetInt("Length");
        if (keyLength == 0)
        {
            keyLength = algorithm <= 3 ? 40 : cryptFilters?.GetDict(StreamFilter)?.GetInt("Length") ?? 128;
            if (keyLength == 0) keyLength = 128;
            if (keyLength < 40) keyLength <<= 3; // Some writers give bytes instead of bits.
        }

        if (keyLength < 40 || keyLength % 8 != 0) throw new PdfFormatException("Invalid key length");

        var owner = Bytes(dict.Get("O"));
        var user = Bytes(dict.Get("U"));
        int revision = dict.GetInt("R");
        if (algorithm == 5)
        {
            key = FindKey256(dict, owner, user, revision, password);
        }
        else
        {
            int flags = unchecked((int)(long)dict.GetNumber("P"));
            bool clearMetadata = algorithm == 4 && dict.Get("EncryptMetadata") is false;
            var id = Encoding.Latin1.GetBytes(fileId);
            var bytes = Encoding.Latin1.GetBytes(password ?? "");
            owner = Head(owner, 32);
            user = Head(user, 32);
            int length = Math.Min(keyLength >> 3, 16);
            key = CheckKey(id, bytes, owner, user, flags, revision, length, clearMetadata);
            if (key is null && password is not null)
            {
                bytes = UserPasswordFromOwner(bytes, owner, revision, length);
                key = CheckKey(id, bytes, owner, user, flags, revision, length, clearMetadata);
            }

            // Undocumented, but keys are extended to at least 16 bytes here.
            if (algorithm == 4 && key?.Length < 16) Array.Resize(ref key, 16);
        }

        // With nothing but attachments encrypted, the document itself can still be read.
        if (key is null && !(algorithm >= 4 && StreamFilter == "Identity" && StringFilter == "Identity"))
            throw new PdfPasswordException(password is null ? "The PDF needs a password." : "Incorrect password.");
    }

    public string StreamFilter { get; } = "";
    public string StringFilter { get; } = "";
    public string EmbeddedFilter { get; } = "";

    private static byte[] Bytes(object? value) => value is string s ? Encoding.Latin1.GetBytes(s) : [];
    private static byte[] Head(byte[] data, int length) => data.AsSpan(0, Math.Min(length, data.Length)).ToArray();

    private static byte[] PadPassword(byte[] password)
    {
        var padded = new byte[32];
        int n = Math.Min(32, password.Length);
        password.AsSpan(0, n).CopyTo(padded);
        Padding.AsSpan(0, 32 - n).CopyTo(padded.AsSpan(n));
        return padded;
    }

    private static byte[] XorKey(byte[] key, int value) => Array.ConvertAll(key, b => (byte)(b ^ value));

    private static byte[]? CheckKey(byte[] fileId, byte[] password, byte[] owner, byte[] user, int flags, int revision,
        int length, bool clearMetadata)
    {
        byte[] data =
        [
            .. PadPassword(password), .. owner, (byte)flags, (byte)(flags >> 8), (byte)(flags >> 16), (byte)(flags >> 24),
            .. fileId, .. revision >= 4 && clearMetadata ? new byte[] { 255, 255, 255, 255 } : []
        ];
        var hash = MD5.HashData(data);
        if (revision >= 3)
            for (int i = 0; i < 50; i++) hash = MD5.HashData(hash.AsSpan(0, length));
        var key = Head(hash, length);

        byte[] check;
        if (revision >= 3)
        {
            check = Rc4(key, MD5.HashData([.. Padding, .. fileId]));
            for (int i = 1; i <= 19; i++) check = Rc4(XorKey(key, i), check);
        }
        else
        {
            check = Rc4(key, Padding);
        }

        return user.AsSpan().StartsWith(check) ? key : null;
    }

    private static byte[] UserPasswordFromOwner(byte[] password, byte[] owner, int revision, int length)
    {
        var hash = MD5.HashData(PadPassword(password));
        if (revision < 3) return Rc4(Head(hash, length), owner);

        for (int i = 0; i < 50; i++) hash = MD5.HashData(hash);
        var key = Head(hash, length);
        var result = owner;
        for (int i = 19; i >= 0; i--) result = Rc4(XorKey(key, i), result);
        return result;
    }

    // The mapping and normalization steps of SASLprep (RFC 4013).
    private static string PreparePassword(string password)
    {
        var mapped = new StringBuilder();
        foreach (char c in password)
        {
            if (c is '\u00ad' or '\u034f' or '\u1806' or (>= '\u180b' and <= '\u180d') or (>= '\u200b' and <= '\u200d') or '\u2060'
                or (>= '\ufe00' and <= '\ufe0f') or '\ufeff') continue;
            mapped.Append(char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.SpaceSeparator ? ' ' : c);
        }

        return mapped.ToString().Normalize(NormalizationForm.FormKC);
    }

    private static byte[]? FindKey256(Dict dict, byte[] owner, byte[] user, int revision, string? password)
    {
        if (owner.Length < 48 || user.Length < 48) throw new PdfFormatException("Invalid encryption dictionary");
        var userData = Head(user, 48);
        var candidates = new List<string> { password ?? "" };
        if (revision == 6 && password is not null)
        {
            try
            {
                candidates.Insert(0, PreparePassword(password));
            }
            catch (ArgumentException)
            {
                // Not valid Unicode; use it as it is.
            }
        }

        byte[] Hash(byte[] text, ReadOnlySpan<byte> salt, byte[] extra)
        {
            byte[] input = [.. text, .. salt, .. extra];
            return revision == 6 ? Hash20(text, input, extra) : SHA256.HashData(input);
        }

        foreach (string candidate in candidates.Distinct())
        {
            var text = Head(Encoding.UTF8.GetBytes(candidate), 127);
            if (Hash(text, user.AsSpan(32, 8), []).AsSpan().SequenceEqual(user.AsSpan(0, 32)))
                return AesCbc(Hash(text, user.AsSpan(40, 8), []), new byte[16], Bytes(dict.Get("UE")));
            if (text.Length > 0 && Hash(text, owner.AsSpan(32, 8), userData).AsSpan().SequenceEqual(owner.AsSpan(0, 32)))
                return AesCbc(Hash(text, owner.AsSpan(40, 8), userData), new byte[16], Bytes(dict.Get("OE")));
        }

        return null;
    }

    // Algorithm 2.B of ISO 32000-2.
    private static byte[] Hash20(byte[] password, byte[] input, byte[] userBytes)
    {
        var k = SHA256.HashData(input);
        byte last = 0;
        for (int i = 0; i < 64 || last > i - 32; i++)
        {
            byte[] block = [.. password, .. k, .. userBytes];
            var repeated = new byte[block.Length * 64];
            for (int j = 0; j < 64; j++) block.CopyTo(repeated, j * block.Length);

            using var aes = Aes.Create();
            aes.Key = k.AsSpan(0, 16).ToArray();
            var e = aes.EncryptCbc(repeated, k.AsSpan(16, 16), PaddingMode.None);
            int remainder = 0;
            for (int j = 0; j < 16; j++) remainder += e[j];
            k = (remainder % 3) switch
            {
                0 => SHA256.HashData(e),
                1 => SHA384.HashData(e),
                _ => SHA512.HashData(e)
            };
            last = e[^1];
        }

        return Head(k, 32);
    }

    private static byte[] AesCbc(byte[] key, ReadOnlySpan<byte> iv, ReadOnlySpan<byte> data)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        return aes.DecryptCbc(data[..(data.Length & ~15)], iv, PaddingMode.None);
    }

    private static byte[] DecryptAes(byte[] key, ReadOnlySpan<byte> data)
    {
        if (data.Length < 32) return [];
        var plain = AesCbc(key, data[..16], data[16..]);
        // Damaged padding is left in place rather than losing the data.
        int pad = plain[^1];
        if (pad is < 1 or > 16 || plain.AsSpan(plain.Length - pad).ContainsAnyExcept((byte)pad)) return plain;
        return Head(plain, plain.Length - pad);
    }

    private static byte[] Rc4(byte[] key, ReadOnlySpan<byte> data)
    {
        var s = new byte[256];
        for (int i = 0; i < 256; i++) s[i] = (byte)i;
        for (int i = 0, j = 0; i < 256; i++)
        {
            j = (j + s[i] + key[i % key.Length]) & 0xff;
            (s[i], s[j]) = (s[j], s[i]);
        }

        var result = new byte[data.Length];
        for (int n = 0, a = 0, b = 0; n < data.Length; n++)
        {
            a = (a + 1) & 0xff;
            b = (b + s[a]) & 0xff;
            (s[a], s[b]) = (s[b], s[a]);
            result[n] = (byte)(data[n] ^ s[(s[a] + s[b]) & 0xff]);
        }

        return result;
    }

    private static byte[] EncryptAes(byte[] key, ReadOnlySpan<byte> data)
    {
        using var aes = Aes.Create();
        aes.Key = key;
        var iv = RandomNumberGenerator.GetBytes(16);
        return [.. iv, .. aes.EncryptCbc(data, iv, PaddingMode.PKCS7)];
    }

    /// <summary>Encrypts data that belongs to an object, using the named crypt filter.</summary>
    public byte[] Encrypt(ReadOnlySpan<byte> data, int num, int gen, string filter)
    {
        // This cipher is its own opposite.
        if (algorithm < 4) return Rc4(ObjectKey(num, gen, false), data);

        string? method = cryptFilters?.GetDict(filter)?.GetName("CFM");
        if (method is null or "None") return data.ToArray();
        if (key is null) throw new PdfPasswordException("The PDF needs a password.");
        if (algorithm == 5 || method == "AESV3") return EncryptAes(key, data);
        return method switch
        {
            "V2" => Rc4(ObjectKey(num, gen, false), data),
            "AESV2" => EncryptAes(ObjectKey(num, gen, true), data),
            _ => throw new PdfFormatException("Unknown crypto method")
        };
    }

    private byte[] ObjectKey(int num, int gen, bool aes)
    {
        byte[] data =
        [
            .. key!, (byte)num, (byte)(num >> 8), (byte)(num >> 16), (byte)gen, (byte)(gen >> 8),
            .. aes ? "sAlT"u8 : []
        ];
        return Head(MD5.HashData(data), Math.Min(key!.Length + 5, 16));
    }

    /// <summary>Decrypts data that belongs to an object, using the named crypt filter.</summary>
    public byte[] Decrypt(ReadOnlySpan<byte> data, int num, int gen, string filter)
    {
        if (algorithm < 4) return Rc4(ObjectKey(num, gen, false), data);

        string? method = cryptFilters?.GetDict(filter)?.GetName("CFM");
        if (method is null or "None") return data.ToArray();
        if (key is null) throw new PdfPasswordException("The PDF needs a password.");
        // V=5 always uses the file key, whatever the filter says.
        if (algorithm == 5 || method == "AESV3") return DecryptAes(key, data);
        return method switch
        {
            "V2" => Rc4(ObjectKey(num, gen, false), data),
            "AESV2" => DecryptAes(ObjectKey(num, gen, true), data),
            _ => throw new PdfFormatException("Unknown crypto method")
        };
    }
}

/// <summary>Decrypts the strings and streams of one object.</summary>
internal sealed class CipherTransform(CipherFactory factory, int num, int gen)
{
    public string DecryptString(string value) =>
        Encoding.Latin1.GetString(factory.Decrypt(Encoding.Latin1.GetBytes(value), num, gen, factory.StringFilter));

    public string EncryptString(string value) =>
        Encoding.Latin1.GetString(factory.Encrypt(Encoding.Latin1.GetBytes(value), num, gen, factory.StringFilter));

    public byte[] EncryptStream(byte[] data) => factory.Encrypt(data, num, gen, factory.StreamFilter);

    public BaseStream CreateStream(BaseStream source, int lengthHint, string? filter = null)
    {
        filter ??= Primitives.IsDict(source.Dict, "EmbeddedFile") ? factory.EmbeddedFilter : factory.StreamFilter;
        return new DeferredStream(() => factory.Decrypt(source.GetBytes(), num, gen, filter), lengthHint) { Dict = source.Dict };
    }
}
