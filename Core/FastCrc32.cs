namespace ColdDataRefresher.Core;

/// <summary>
/// 高性能 Slicing-by-8 IEEE 802.3 CRC32 实现，吞吐量可达 2+ GB/s，零外部依赖。
/// </summary>
public sealed class FastCrc32
{
    private const uint Polynomial = 0xEDB88320u;
    private static readonly uint[,] Tables = BuildTables();

    private uint _crc = 0xFFFFFFFFu;

    private static uint[,] BuildTables()
    {
        var tables = new uint[8, 256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? (Polynomial ^ (c >> 1)) : (c >> 1);
            }
            tables[0, i] = c;
        }

        for (int t = 1; t < 8; t++)
        {
            for (int i = 0; i < 256; i++)
            {
                uint prev = tables[t - 1, i];
                tables[t, i] = (prev >> 8) ^ tables[0, prev & 0xFF];
            }
        }
        return tables;
    }

    public void Append(ReadOnlySpan<byte> data)
    {
        uint crc = _crc;
        int i = 0;
        int len = data.Length;

        while (i + 8 <= len)
        {
            uint d0 = (uint)(data[i] | (data[i + 1] << 8) | (data[i + 2] << 16) | (data[i + 3] << 24));
            uint d1 = (uint)(data[i + 4] | (data[i + 5] << 8) | (data[i + 6] << 16) | (data[i + 7] << 24));

            crc ^= d0;
            crc = Tables[7, crc & 0xFF]
                ^ Tables[6, (crc >> 8) & 0xFF]
                ^ Tables[5, (crc >> 16) & 0xFF]
                ^ Tables[4, (crc >> 24) & 0xFF]
                ^ Tables[3, d1 & 0xFF]
                ^ Tables[2, (d1 >> 8) & 0xFF]
                ^ Tables[1, (d1 >> 16) & 0xFF]
                ^ Tables[0, (d1 >> 24) & 0xFF];
            i += 8;
        }

        while (i < len)
        {
            crc = Tables[0, (crc ^ data[i]) & 0xFF] ^ (crc >> 8);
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
