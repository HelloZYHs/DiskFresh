using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace ColdDataRefresher.Core;

/// <summary>
/// 零依赖标准 XXHash64 流式实现：64 位校验空间远优于 32 位 CRC32，且在 64 位 CPU 上具备数 GB/s 吞吐。
/// </summary>
public sealed class FastXxHash64
{
    private const ulong Prime64_1 = 0x9E3779B185EBCA87UL;
    private const ulong Prime64_2 = 0xC2B2AE3D27D4EB4FUL;
    private const ulong Prime64_3 = 0x165667B19E3779F9UL;
    private const ulong Prime64_4 = 0x85EBCA77C2B2AE63UL;
    private const ulong Prime64_5 = 0x27D4EB2F165667C5UL;

    private readonly ulong _seed;
    private ulong _v1;
    private ulong _v2;
    private ulong _v3;
    private ulong _v4;
    private ulong _totalLength;
    private readonly byte[] _memory = new byte[32];
    private int _memSize;

    public FastXxHash64(ulong seed = 0)
    {
        _seed = seed;
        Reset();
    }

    public void Reset()
    {
        _v1 = _seed + Prime64_1 + Prime64_2;
        _v2 = _seed + Prime64_2;
        _v3 = _seed;
        _v4 = _seed - Prime64_1;
        _totalLength = 0;
        _memSize = 0;
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        int len = data.Length;
        if (len == 0) return;

        _totalLength += (ulong)len;
        int offset = 0;

        if (_memSize > 0)
        {
            int need = 32 - _memSize;
            if (len < need)
            {
                data.CopyTo(_memory.AsSpan(_memSize));
                _memSize += len;
                return;
            }

            data.Slice(0, need).CopyTo(_memory.AsSpan(_memSize));
            ProcessStripe(_memory);
            offset += need;
            _memSize = 0;
        }

        while (offset + 32 <= len)
        {
            ProcessStripe(data.Slice(offset, 32));
            offset += 32;
        }

        if (offset < len)
        {
            int rem = len - offset;
            data.Slice(offset, rem).CopyTo(_memory);
            _memSize = rem;
        }
    }

    public ulong GetHashUInt64AndReset()
    {
        ulong h64;
        if (_totalLength >= 32)
        {
            h64 = BitOperations.RotateLeft(_v1, 1)
                + BitOperations.RotateLeft(_v2, 7)
                + BitOperations.RotateLeft(_v3, 12)
                + BitOperations.RotateLeft(_v4, 18);
            h64 = MergeRound(h64, _v1);
            h64 = MergeRound(h64, _v2);
            h64 = MergeRound(h64, _v3);
            h64 = MergeRound(h64, _v4);
        }
        else
        {
            h64 = _seed + Prime64_5;
        }

        h64 += _totalLength;

        ReadOnlySpan<byte> rem = _memory.AsSpan(0, _memSize);
        int i = 0;
        while (i + 8 <= rem.Length)
        {
            ulong k1 = Round(0, BinaryPrimitives.ReadUInt64LittleEndian(rem.Slice(i, 8)));
            h64 ^= k1;
            h64 = BitOperations.RotateLeft(h64, 27) * Prime64_1 + Prime64_4;
            i += 8;
        }

        if (i + 4 <= rem.Length)
        {
            h64 ^= BinaryPrimitives.ReadUInt32LittleEndian(rem.Slice(i, 4)) * Prime64_1;
            h64 = BitOperations.RotateLeft(h64, 23) * Prime64_2 + Prime64_3;
            i += 4;
        }

        while (i < rem.Length)
        {
            h64 ^= rem[i] * Prime64_5;
            h64 = BitOperations.RotateLeft(h64, 11) * Prime64_1;
            i++;
        }

        h64 ^= h64 >> 33;
        h64 *= Prime64_2;
        h64 ^= h64 >> 29;
        h64 *= Prime64_3;
        h64 ^= h64 >> 32;

        Reset();
        return h64;
    }

    public string GetHexHashAndReset() => GetHashUInt64AndReset().ToString("X16");

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void ProcessStripe(ReadOnlySpan<byte> stripe)
    {
        _v1 = Round(_v1, BinaryPrimitives.ReadUInt64LittleEndian(stripe.Slice(0, 8)));
        _v2 = Round(_v2, BinaryPrimitives.ReadUInt64LittleEndian(stripe.Slice(8, 8)));
        _v3 = Round(_v3, BinaryPrimitives.ReadUInt64LittleEndian(stripe.Slice(16, 8)));
        _v4 = Round(_v4, BinaryPrimitives.ReadUInt64LittleEndian(stripe.Slice(24, 8)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong Round(ulong acc, ulong input)
    {
        acc += input * Prime64_2;
        acc = BitOperations.RotateLeft(acc, 31);
        acc *= Prime64_1;
        return acc;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ulong MergeRound(ulong acc, ulong val)
    {
        val = Round(0, val);
        acc ^= val;
        acc = acc * Prime64_1 + Prime64_4;
        return acc;
    }
}
