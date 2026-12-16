using System.Collections.Generic;

namespace MuOnlineConsole.Core.Utilities
{
    /// <summary>
    /// Item footprint sizes (in inventory cells) for Season 6, taken from OpenMU item definitions.
    /// Weapons are exact; other groups use the standard MU sizes.
    /// </summary>
    public static class ItemSizes
    {
        private static readonly Dictionary<int, (int Width, int Height)> KnownSizes = new()
        {
            [0] = (1, 2),
            [1] = (1, 3),
            [2] = (1, 3),
            [3] = (1, 3),
            [4] = (1, 3),
            [5] = (1, 3),
            [6] = (1, 3),
            [7] = (1, 3),
            [8] = (1, 3),
            [9] = (2, 3),
            [10] = (2, 4),
            [11] = (2, 3),
            [12] = (2, 3),
            [13] = (1, 3),
            [14] = (1, 3),
            [15] = (2, 3),
            [16] = (1, 4),
            [17] = (2, 4),
            [18] = (2, 3),
            [19] = (1, 4),
            [20] = (1, 4),
            [21] = (2, 4),
            [22] = (1, 4),
            [23] = (2, 4),
            [24] = (2, 4),
            [25] = (2, 4),
            [26] = (1, 4),
            [27] = (1, 4),
            [28] = (1, 4),
            [31] = (2, 4),
            [32] = (1, 2),
            [33] = (1, 2),
            [34] = (1, 2),
            [35] = (1, 2),
            [100] = (1, 3),
            [101] = (1, 3),
            [102] = (1, 3),
            [103] = (1, 3),
            [104] = (1, 3),
            [105] = (2, 3),
            [106] = (2, 3),
            [107] = (2, 3),
            [108] = (2, 3),
            [200] = (1, 3),
            [201] = (1, 3),
            [202] = (1, 3),
            [203] = (2, 3),
            [204] = (2, 3),
            [205] = (2, 4),
            [206] = (2, 4),
            [207] = (1, 3),
            [208] = (1, 3),
            [209] = (1, 3),
            [210] = (1, 4),
            [211] = (1, 4),
            [212] = (1, 4),
            [213] = (1, 4),
            [214] = (1, 4),
            [215] = (1, 4),
            [216] = (1, 3),
            [217] = (1, 4),
            [218] = (1, 4),
            [222] = (1, 3),
            [300] = (2, 4),
            [301] = (2, 4),
            [302] = (2, 4),
            [303] = (2, 4),
            [304] = (2, 4),
            [305] = (2, 4),
            [306] = (2, 4),
            [307] = (2, 4),
            [308] = (2, 4),
            [309] = (2, 4),
            [310] = (2, 4),
            [311] = (2, 4),
            [400] = (2, 3),
            [401] = (2, 3),
            [402] = (2, 3),
            [403] = (2, 3),
            [404] = (2, 4),
            [405] = (2, 4),
            [406] = (2, 4),
            [407] = (1, 1),
            [408] = (2, 2),
            [409] = (2, 2),
            [410] = (2, 2),
            [411] = (2, 3),
            [412] = (2, 3),
            [413] = (2, 3),
            [414] = (2, 3),
            [415] = (1, 1),
            [416] = (2, 4),
            [417] = (2, 4),
            [418] = (2, 3),
            [419] = (2, 3),
            [420] = (2, 4),
            [421] = (2, 4),
            [422] = (2, 4),
            [423] = (2, 4),
            [424] = (2, 4),
            [500] = (1, 3),
            [501] = (2, 3),
            [502] = (2, 3),
            [503] = (2, 4),
            [504] = (2, 4),
            [505] = (1, 4),
            [506] = (1, 4),
            [507] = (2, 4),
            [508] = (2, 4),
            [509] = (1, 4),
            [510] = (1, 4),
            [511] = (1, 4),
            [512] = (1, 4),
            [513] = (1, 4),
            [514] = (1, 4),
            [515] = (1, 4),
            [516] = (1, 4),
            [517] = (1, 4),
            [518] = (1, 4),
            [519] = (1, 4),
            [520] = (1, 4),
            [521] = (1, 2),
            [522] = (1, 2),
            [523] = (1, 2),
            [530] = (1, 4),
            [531] = (1, 4),
            [533] = (1, 4),
            [534] = (1, 4),
            [536] = (1, 4),
        };

        public static (int Width, int Height) Get(byte group, short number)
        {
            // The server's inventory grid follows the classic Season 6 footprints, so prefer the
            // OpenMU-derived table; the web client's sizes differ for some items (e.g. bows).
            if (KnownSizes.TryGetValue((group * 100) + number, out var size))
            {
                return size;
            }

            // Classic footprints for the remaining groups (wings, pets, potions, jewels, scrolls).
            if (group >= 12)
            {
                return group == 12 ? (2, 2) : (1, 1);
            }

            var catalogInfo = ItemCatalog.Get(group, number);
            if (catalogInfo != null)
            {
                return (catalogInfo.Width, catalogInfo.Height);
            }

            return group switch
            {
                6 => (2, 2),  // shields
                7 => (2, 2),  // helms
                8 => (2, 2),  // armors
                9 => (2, 2),  // pants
                10 => (2, 2), // gloves
                11 => (2, 2), // boots
                12 => number <= 6 ? (2, 2) : (1, 1), // wings vs orbs/scrolls
                _ => (1, 1),  // jewelry, potions, jewels, misc
            };
        }

        public static (int Width, int Height) Get(byte[] itemData)
        {
            if (itemData == null || itemData.Length < 6)
            {
                return (1, 1);
            }

            byte group = (byte)(itemData[5] >> 4);
            return Get(group, itemData[0]);
        }
    }
}
