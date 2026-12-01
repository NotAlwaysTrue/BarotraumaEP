using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;

namespace Barotrauma;

// A fixed-radius presence query only needs the player's cell and its eight neighbors.
// Store indices in the buckets so rebuilding a moving player's cell creates no new lists.
internal sealed class PlayerRangeGrid
{
    private readonly Dictionary<Point, int> heads = new();
    private readonly List<(Vector2 Position, int Next)> players = new();
    private double cellSize;
    private double radiusSquared;

    internal void Reset(float radius)
    {
        heads.Clear();
        players.Clear();
        cellSize = Math.Max(1.0, radius);
        radiusSquared = (double)radius * radius;
    }

    private Point Cell(Vector2 p) => new((int)Math.Floor(p.X / cellSize), (int)Math.Floor(p.Y / cellSize));

    internal void Add(Vector2 position)
    {
        // Single-player and solo servers need only one squared-distance comparison.
        if (players.Count == 1) { heads.Add(Cell(players[0].Position), 0); }
        int next = -1;
        if (players.Count > 0)
        {
            var cell = Cell(position);
            next = heads.GetValueOrDefault(cell, -1);
            heads[cell] = players.Count;
        }
        players.Add((position, next));
    }

    internal bool Contains(Vector2 position)
    {
        if (players.Count == 0) { return false; }
        if (players.Count == 1) { return InRange(players[0].Position); }

        var center = Cell(position);
        if (CheckCell(center)) { return true; }
        for (int y = -1; y <= 1; y++)
        {
            for (int x = -1; x <= 1; x++)
            {
                if ((x != 0 || y != 0) && CheckCell(new Point(center.X + x, center.Y + y))) { return true; }
            }
        }
        return false;

        bool CheckCell(Point cell)
        {
            if (!heads.TryGetValue(cell, out int index)) { return false; }
            while (index >= 0)
            {
                var player = players[index];
                if (InRange(player.Position)) { return true; }
                index = player.Next;
            }
            return false;
        }

        bool InRange(Vector2 player)
        {
            double dx = (double)position.X - player.X, dy = (double)position.Y - player.Y;
            return dx * dx + dy * dy <= radiusSquared;
        }
    }
}
