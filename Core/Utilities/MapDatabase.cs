namespace MuOnlineConsole.Core.Utilities
{
    /// <summary>
    /// Provides mapping between map numbers and their names.
    /// </summary>
    public static class MapDatabase
    {
        private static readonly Dictionary<ushort, string> MapNames = InitializeMapData();

        private static Dictionary<ushort, string> InitializeMapData()
        {
            // Based on the provided map initializer names and common map IDs
            return new Dictionary<ushort, string>
            {
                { 0, "Lorencia" },
                { 1, "Dungeon" },
                { 2, "Devias" },
                { 3, "Noria" },
                { 4, "Lost Tower" },
                { 5, "Exile" },
                { 6, "Arena" }, // Also known as Stadium
                { 7, "Atlans" },
                { 8, "Tarkan" },
                { 9, "Devil Square" },
                { 10, "Icarus" },
                { 51, "Elbeland" },
            };
        }

        /// <summary>
        /// Gets the name of the map based on its number.
        /// </summary>
        /// <param name="mapId">The map number (ID).</param>
        /// <returns>The name of the map, or a default string if not found.</returns>
        public static string GetMapName(ushort mapId)
        {
            return MapNames.TryGetValue(mapId, out var name) ? name : $"Unknown Map ({mapId})";
        }
    }
}