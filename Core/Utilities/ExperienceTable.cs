using System;

namespace MuOnlineConsole.Core.Utilities
{
    /// <summary>
    /// Experience table calculations matching the original MU Online (Season 6) formula.
    /// The server only sends accumulated experience, not the level, so the level is derived here.
    /// </summary>
    public static class ExperienceTable
    {
        public const int MaxLevel = 400;

        /// <summary>
        /// Gets the total accumulated experience required to reach the specified level.
        /// Level 1 requires 0 experience.
        /// </summary>
        public static ulong GetTotalExperienceForLevel(int level)
        {
            if (level <= 1)
            {
                return 0;
            }

            ulong l = (ulong)level;
            ulong total = 10UL * (l + 8) * (l - 1) * (l - 1);

            if (level >= 256)
            {
                total += 1000UL * (l - 247) * (l - 256) * (l - 256);
            }

            return total;
        }

        /// <summary>
        /// Gets the experience required to go from the specified level to the next one.
        /// </summary>
        public static ulong GetExperienceForNextLevel(int level)
        {
            if (level >= MaxLevel)
            {
                return 0;
            }

            return GetTotalExperienceForLevel(level + 1) - GetTotalExperienceForLevel(level);
        }

        /// <summary>
        /// Resolves the current level from the accumulated experience.
        /// </summary>
        public static ushort GetLevelFromExperience(ulong accumulatedExperience)
        {
            if (accumulatedExperience == 0)
            {
                return 1;
            }

            ushort level = 1;
            for (int candidate = 2; candidate <= MaxLevel; candidate++)
            {
                if (accumulatedExperience < GetTotalExperienceForLevel(candidate))
                {
                    break;
                }

                level = (ushort)candidate;
            }

            return level;
        }
    }
}
