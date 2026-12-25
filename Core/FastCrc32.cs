using System.Buffers.Binary;

namespace ColdDataRefresher.Core;

/// <summary>
/// 高性能 Slicing-by-8 IEEE 802.3 CRC32 实现（一维扁平查表 + BinaryPrimitives 零移位开销），零外部依赖。
/// </summary>
public sealed class FastCrc32
{
    private const uint Polynomial = 0xEDB88320u;
    private static readonly uint[] Tables = BuildTables();

    private uint _crc = 0xFFFFFFFFu;

    private static uint[] BuildTables()
    {
        var tables = new uint[8 * 256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? (Polynomial ^ (c >> 1)) : (c >> 1);
            }
            tables[i] = c;
        }

        for (int t = 1; t < 8; t++)
        {
            int prevOffset = (t - 1) * 256;
            int currOffset = t * 256;
            for (int i = 0; i < 256; i++)
            {
                uint prev = tables[prevOffset + i];
                tables[currOffset + i] = (prev >> 8) ^ tables[prev & 0xFF];
            }
        }
        return tables;
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        uint crc = _crc;
        uint[] tbl = Tables;
        int i = 0;
        int len = data.Length;

        while (i + 8 <= len)
        {
            uint d0 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i, 4));
            uint d1 = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(i + 4, 4));

            crc ^= d0;
            crc = tbl[(7 * 256) + (int)(crc & 0xFF)]
                ^ tbl[(6 * 256) + (int)((crc >> 8) & 0xFF)]
                ^ tbl[(5 * 256) + (int)((crc >> 16) & 0xFF)]
                ^ tbl[(4 * 256) + (int)((crc >> 24) & 0xFF)]
                ^ tbl[(3 * 256) + (int)(d1 & 0xFF)]
                ^ tbl[(2 * 256) + (int)((d1 >> 8) & 0xFF)]
                ^ tbl[(1 * 256) + (int)((d1 >> 16) & 0xFF)]
                ^ tbl[(int)((d1 >> 24) & 0xFF)];
            i += 8;
        }

        while (i < len)
        {
            crc = tbl[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
            i++;
        }

        _crc = crc;
    }

    public string GetHexHashAndReset()
    {
        uint result = ~_crc;
        _crc = 0xFFFFFFFFu;
        return result.ToString("X8");
    }
}
