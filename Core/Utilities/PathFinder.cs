using System;
using System.Collections.Generic;

namespace MuOnlineConsole.Core.Utilities
{
    /// <summary>
    /// Simple A* path finder over a <see cref="TerrainMap"/>.
    /// Returns directions in the standard MU order: 0=W, 1=SW, 2=S, 3=SE, 4=E, 5=NE, 6=N, 7=NW.
    /// </summary>
    public static class PathFinder
    {
        private static readonly (int Dx, int Dy)[] Offsets =
        {
            (-1, 0),  // 0 W
            (-1, 1),  // 1 SW
            (0, 1),   // 2 S
            (1, 1),   // 3 SE
            (1, 0),   // 4 E
            (1, -1),  // 5 NE
            (0, -1),  // 6 N
            (-1, -1), // 7 NW
        };

        public static List<byte>? FindPath(TerrainMap map, int startX, int startY, int goalX, int goalY, ISet<(int X, int Y, byte Direction)>? blockedMoves = null, ISet<(int X, int Y)>? blockedCells = null)
        {
            if (map == null)
            {
                return null;
            }

            if (!map.IsWalkable(goalX, goalY))
            {
                return null;
            }

            var start = (X: startX, Y: startY);
            var goal = (X: goalX, Y: goalY);

            if (start == goal)
            {
                return new List<byte>();
            }

            var open = new PriorityQueue<(int X, int Y), double>();
            var cost = new Dictionary<(int X, int Y), double> { [start] = 0 };
            var cameFrom = new Dictionary<(int X, int Y), (int X, int Y)>();

            open.Enqueue(start, Heuristic(start, goal));

            while (open.TryDequeue(out var current, out _))
            {
                if (current == goal)
                {
                    return Reconstruct(cameFrom, start, goal);
                }

                for (byte direction = 0; direction < Offsets.Length; direction++)
                {
                    if (blockedMoves != null && blockedMoves.Contains((current.X, current.Y, direction)))
                    {
                        continue;
                    }

                    var (dx, dy) = Offsets[direction];
                    var next = (X: current.X + dx, Y: current.Y + dy);

                    if (blockedCells != null && blockedCells.Contains(next))
                    {
                        continue;
                    }

                    if (!map.IsWalkable(next.X, next.Y))
                    {
                        continue;
                    }

                    // Do not cut corners diagonally through blocked cells.
                    if (dx != 0 && dy != 0 &&
                        (!map.IsWalkable(current.X + dx, current.Y) || !map.IsWalkable(current.X, current.Y + dy)))
                    {
                        continue;
                    }

                    double stepCost = dx != 0 && dy != 0 ? 1.41421356 : 1.0;
                    double newCost = cost[current] + stepCost;

                    if (cost.TryGetValue(next, out double existing) && newCost >= existing)
                    {
                        continue;
                    }

                    cost[next] = newCost;
                    cameFrom[next] = current;
                    open.Enqueue(next, newCost + Heuristic(next, goal));
                }
            }

            return null;
        }

        private static List<byte> Reconstruct(
            Dictionary<(int X, int Y), (int X, int Y)> cameFrom,
            (int X, int Y) start,
            (int X, int Y) goal)
        {
            var path = new List<byte>();
            var current = goal;

            while (current != start)
            {
                var previous = cameFrom[current];
                int dx = current.X - previous.X;
                int dy = current.Y - previous.Y;
                byte direction = 0;
                for (byte i = 0; i < Offsets.Length; i++)
                {
                    if (Offsets[i] == (dx, dy))
                    {
                        direction = i;
                        break;
                    }
                }

                path.Add(direction);
                current = previous;
            }

            path.Reverse();
            return path;
        }

        private static double Heuristic((int X, int Y) from, (int X, int Y) to)
        {
            double dx = Math.Abs(from.X - to.X);
            double dy = Math.Abs(from.Y - to.Y);
            // Octile distance.
            return (dx + dy) + ((1.41421356 - 2) * Math.Min(dx, dy));
        }
    }
}
