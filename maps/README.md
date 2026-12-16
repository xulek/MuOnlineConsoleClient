# Terrain maps

Drop the map attribute files here, named `<MapId>.att` (e.g. `0.att` for Lorencia).

The client expects the server variant of the terrain file:

- `Data/World<X>/EncTerrain<X>_SERVER.att`
- Layout: 3-byte header + 256x256 bytes (one attribute per cell)
- `0` and `1` = walkable, `4` and `5` = blocked

These files are game data; they are not distributed with this repository.
