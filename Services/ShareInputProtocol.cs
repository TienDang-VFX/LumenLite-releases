// Shared mouse and keyboard between LumenLite machines on the same network.
//
// Based on the ideas of Mouse Without Borders in Microsoft PowerToys (https://github.com/microsoft/PowerToys,
// src/modules/MouseWithoutBorders), Copyright (c) Microsoft Corporation, MIT License: the edge crossing, the
// low-level hooks that hold local input back while another machine has it, and SendInput replay on the other side.
// The wire format is LumenLite's own and does not talk to Mouse Without Borders. Unlike its AES-CBC stream, every
// frame here is AES-GCM, so a changed or replayed frame is refused rather than replayed as input.
//
// Mouse Without Borders / PowerToys license:
//   MIT License. Copyright (c) Microsoft Corporation. All rights reserved.
//   Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
//   documentation files (the "Software"), to deal in the Software without restriction, including without limitation
//   the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to
//   permit persons to whom the Software is furnished to do so, subject to the following conditions:
//   The above copyright notice and this permission notice shall be included in all copies or substantial portions of
//   the Software.
//   THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO
//   THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
//   AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT,
//   TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
//   SOFTWARE.

using System;
using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace LumenLite;

internal enum ShareInputMessage : byte
{
    Hello = 1, HelloAck = 2, Ping = 3, Enter = 4, Leave = 5, Move = 6, Button = 7, Wheel = 8, Key = 9, ReleaseAll = 10, Clipboard = 11, Layout = 12,
}

/// <summary>Which edge of a screen: where the other machine sits, and where the pointer comes in.</summary>
internal enum ShareInputEdge : byte { Left = 0, Right = 1, Top = 2, Bottom = 3 }

/// <summary>
/// Frames and keys for the shared input link. Each frame is [length u32][nonce 12][AES-GCM ciphertext][tag 16].
/// A nonce is a random 4-byte prefix chosen per connection and side, then an 8-byte counter that must rise: a frame
/// from another connection, an old frame sent again, or a frame changed on the way fails and closes the link.
/// </summary>
internal sealed class ShareInputCipher : IDisposable
{
    public const int MaxPlain = 1 << 20;
    private static readonly byte[] Salt = Encoding.UTF8.GetBytes("LumenLite share-input v1");
    private readonly AesGcm _aes;
    private readonly byte[] _prefix = RandomNumberGenerator.GetBytes(4);
    private ulong _sent;
    private byte[]? _peerPrefix;
    private ulong _received;

    public ShareInputCipher(byte[] key) => _aes = new AesGcm(key, 16);

    /// <summary>The 32-byte key both machines derive from the pairing key the person typed on each.</summary>
    public static byte[] DeriveKey(string pairingKey)
    {
        if (string.IsNullOrWhiteSpace(pairingKey) || pairingKey.Trim().Length < 12)
            throw new ArgumentException("Mã ghép cần ít nhất 12 ký tự.");
        return Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(pairingKey.Trim()), Salt, 200_000, HashAlgorithmName.SHA256, 32);
    }

    /// <summary>
    /// A new pairing key to copy to both machines: four groups of five letters and digits (about 100 bits), without
    /// look-alikes such as 0/O and 1/l/I, so it can also be read out and typed by hand.
    /// </summary>
    public static string NewKey()
    {
        const string alphabet = "abcdefghjkmnpqrstuvwxyz23456789";
        var groups = new string[4];
        for (var g = 0; g < groups.Length; g++)
        {
            var chars = new char[5];
            for (var i = 0; i < chars.Length; i++) chars[i] = alphabet[RandomNumberGenerator.GetInt32(alphabet.Length)];
            groups[g] = new string(chars);
        }
        return string.Join("-", groups);
    }

    public byte[] Seal(ReadOnlySpan<byte> plain)
    {
        if (plain.Length > MaxPlain) throw new InvalidDataException("frame too large");
        var frame = new byte[4 + 12 + plain.Length + 16];
        BinaryPrimitives.WriteInt32LittleEndian(frame, frame.Length - 4);
        var nonce = frame.AsSpan(4, 12);
        _prefix.CopyTo(nonce);
        BinaryPrimitives.WriteUInt64LittleEndian(nonce[4..], ++_sent);
        _aes.Encrypt(nonce, plain, frame.AsSpan(16, plain.Length), frame.AsSpan(16 + plain.Length, 16));
        return frame;
    }

    /// <summary>Opens one frame body (without its length). Throws on a wrong key, a change or a replay.</summary>
    public byte[] Open(ReadOnlySpan<byte> body)
    {
        if (body.Length < 12 + 1 + 16) throw new InvalidDataException("frame too short");
        var nonce = body[..12];
        var counter = BinaryPrimitives.ReadUInt64LittleEndian(nonce[4..]);
        if (_peerPrefix == null) _peerPrefix = nonce[..4].ToArray();
        else if (!nonce[..4].SequenceEqual(_peerPrefix)) throw new InvalidDataException("frame from another connection");
        if (counter <= _received) throw new InvalidDataException("frame replayed");
        var plain = new byte[body.Length - 12 - 16];
        _aes.Decrypt(nonce, body.Slice(12, plain.Length), body[^16..], plain);  // throws on a wrong key or a change
        _received = counter;
        return plain;
    }

    public void Dispose() => _aes.Dispose();
}

/// <summary>Builds and reads the plain messages inside the frames.</summary>
internal static class ShareInputCodec
{
    public const byte Version = 1;

    public static byte[] Hello(string machine, byte[] challenge)
    {
        var name = Encoding.UTF8.GetBytes(machine.Length > 64 ? machine[..64] : machine);
        var m = new byte[2 + 16 + name.Length];
        m[0] = (byte)ShareInputMessage.Hello;
        m[1] = Version;
        challenge.CopyTo(m, 2);
        name.CopyTo(m, 18);
        return m;
    }

    public static (byte Version, byte[] Challenge, string Machine) ReadHello(byte[] m) =>
        (m[1], m[2..18], Encoding.UTF8.GetString(m, 18, m.Length - 18));

    public static byte[] HelloAck(byte[] challenge)
    {
        var m = new byte[17];
        m[0] = (byte)ShareInputMessage.HelloAck;
        challenge.CopyTo(m, 1);
        return m;
    }

    public static byte[] Simple(ShareInputMessage type) => new[] { (byte)type };

    /// <summary>"I sit on this edge of you": the other machine sets its own side to match.</summary>
    public static byte[] Layout(ShareInputEdge yourEdge) => new[] { (byte)ShareInputMessage.Layout, (byte)yourEdge };

    /// <summary>The pointer crosses at <paramref name="along"/> (0..1 along the edge) and comes in at <paramref name="edge"/>.</summary>
    public static byte[] Cross(ShareInputMessage type, ShareInputEdge edge, float along)
    {
        var m = new byte[6];
        m[0] = (byte)type;
        m[1] = (byte)edge;
        BinaryPrimitives.WriteSingleLittleEndian(m.AsSpan(2), Math.Clamp(along, 0f, 1f));
        return m;
    }

    public static (ShareInputEdge Edge, float Along) ReadCross(byte[] m) =>
        ((ShareInputEdge)m[1], Math.Clamp(BinaryPrimitives.ReadSingleLittleEndian(m.AsSpan(2)), 0f, 1f));

    public static byte[] Move(int dx, int dy)
    {
        var m = new byte[5];
        m[0] = (byte)ShareInputMessage.Move;
        BinaryPrimitives.WriteInt16LittleEndian(m.AsSpan(1), (short)Math.Clamp(dx, short.MinValue, short.MaxValue));
        BinaryPrimitives.WriteInt16LittleEndian(m.AsSpan(3), (short)Math.Clamp(dy, short.MinValue, short.MaxValue));
        return m;
    }

    public static (int Dx, int Dy) ReadMove(byte[] m) =>
        (BinaryPrimitives.ReadInt16LittleEndian(m.AsSpan(1)), BinaryPrimitives.ReadInt16LittleEndian(m.AsSpan(3)));

    /// <summary>0 left, 1 right, 2 middle, 3 X1, 4 X2.</summary>
    public static byte[] Button(byte button, bool down) => new[] { (byte)ShareInputMessage.Button, button, (byte)(down ? 1 : 0) };

    public static byte[] Wheel(short delta, bool horizontal)
    {
        var m = new byte[4];
        m[0] = (byte)ShareInputMessage.Wheel;
        BinaryPrimitives.WriteInt16LittleEndian(m.AsSpan(1), delta);
        m[3] = (byte)(horizontal ? 1 : 0);
        return m;
    }

    public static byte[] Key(ushort vk, ushort scan, bool up, bool extended)
    {
        var m = new byte[6];
        m[0] = (byte)ShareInputMessage.Key;
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(1), vk);
        BinaryPrimitives.WriteUInt16LittleEndian(m.AsSpan(3), scan);
        m[5] = (byte)((up ? 1 : 0) | (extended ? 2 : 0));
        return m;
    }

    public static (ushort Vk, ushort Scan, bool Up, bool Extended) ReadKey(byte[] m) =>
        (BinaryPrimitives.ReadUInt16LittleEndian(m.AsSpan(1)), BinaryPrimitives.ReadUInt16LittleEndian(m.AsSpan(3)), (m[5] & 1) != 0, (m[5] & 2) != 0);

    public static byte[] Clipboard(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var m = new byte[1 + bytes.Length];
        m[0] = (byte)ShareInputMessage.Clipboard;
        bytes.CopyTo(m, 1);
        return m;
    }

    public static string ReadClipboard(byte[] m) => Encoding.UTF8.GetString(m, 1, m.Length - 1);

    /// <summary>The edge a pointer leaving through <paramref name="edge"/> comes in at on the other side.</summary>
    public static ShareInputEdge Opposite(ShareInputEdge edge) => edge switch
    {
        ShareInputEdge.Left => ShareInputEdge.Right,
        ShareInputEdge.Right => ShareInputEdge.Left,
        ShareInputEdge.Top => ShareInputEdge.Bottom,
        _ => ShareInputEdge.Top,
    };
}
