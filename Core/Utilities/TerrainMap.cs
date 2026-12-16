using System;
using System.IO;

namespace MuOnlineConsole.Core.Utilities
{
    /// <summary>
    /// Terrain walkability map loaded from a MU "EncTerrainX_SERVER.att" file.
    /// Format: a small header (3 or 4 bytes) followed by 256x256 cells, one byte each.
    /// Values 0 and 1 are walkable; 4 and 5 are walls; anything else is treated as blocked.
    /// </summary>
    public sealed class TerrainMap
    {
        public const int Size = 256;

        private readonly byte[] _cells;

        private TerrainMap(byte[] cells)
        {
            _cells = cells;
        }

        public static TerrainMap? TryLoad(string path)
        {
            try
            {
                if (!File.Exists(path))
                {
                    return null;
                }

                var data = File.ReadAllBytes(path);
                int headerLength = data.Length switch
                {
                    65539 => 3, // 3-byte header + 65536 cells (SERVER variant)
                    65540 => 4, // 4-byte header + 65536 cells
                    _ => -1,
                };

                if (headerLength < 0)
                {
                    return null;
                }

                var cells = new byte[Size * Size];
                Array.Copy(data, headerLength, cells, 0, cells.Length);
                return new TerrainMap(cells);
            }
            catch
            {
                return null;
            }
        }

        public bool IsWalkable(int x, int y)
        {
            if (x < 0 || y < 0 || x >= Size || y >= Size)
            {
                return false;
            }

            byte value = _cells[(y * Size) + x];
            return value is 0 or 1;
        }
    }
}
