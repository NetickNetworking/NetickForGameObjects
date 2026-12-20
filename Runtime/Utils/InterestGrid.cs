using System;
using System.Runtime.CompilerServices;
using UnityEngine;

namespace Netick.Unity
{
    internal readonly struct InterestGrid
    {
        private readonly struct Layer
        {
            public readonly Vector3    Size;    // of a cell; 0 on an axis it does not cut
            public readonly Vector3Int Cells;
            public readonly int        FirstGroup;

            public Layer(Vector3 size, Vector3Int cells, int firstGroup)
            {
                Size       = size;
                Cells      = cells;
                FirstGroup = firstGroup;
            }
        }

        private const int MaxCellsPerAxis = 1 << 16;

        private readonly Layer[] _layers;   // null while area of interest is off

        /// <summary>Interest groups these settings use: one for everyone, the custom ones, and one for each layer's cells.</summary>
        internal readonly int GroupsNeeded;

        internal int Layers
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => _layers?.Length ?? 0;
        }

        internal InterestGrid(bool enabled, Vector3[] cellSizes, Vector3 worldSize, int customGroups)
        {
            long group = 1 + (long)Math.Max(0, customGroups);
            _layers = enabled && cellSizes is { Length: > 0 } ? new Layer[cellSizes.Length] : null;
            for (int l = 0; _layers != null && l < _layers.Length; l++)
            {
                Vector3    size  = cellSizes[l];
                Vector3Int cells = new(CellsAlong(worldSize.x, size.x), CellsAlong(worldSize.y, size.y), CellsAlong(worldSize.z, size.z));
                _layers[l] = new Layer(size, cells, (int)group);
                group      = Math.Min(group + CountOf(cells), int.MaxValue);
            }

            GroupsNeeded = (int)Math.Min(group, int.MaxValue);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Vector3 CellSize(int layer) => _layers[layer].Size;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal Vector3Int Cells(int layer) => _layers[layer].Cells;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal long CellCount(int layer) => CountOf(_layers[layer].Cells);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int FirstGroup(int layer) => _layers[layer].FirstGroup;

        internal Vector3Int CellOf(Vector3 p, int layer)
        {
            Vector3 size = _layers[layer].Size;
            return new(AxisCell(p.x, size.x), AxisCell(p.y, size.y), AxisCell(p.z, size.z));
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int AxisCell(float pos, float cell)
        {
            if (cell <= 0f || !float.IsFinite(pos))
                return 0;
            float q = pos / cell;
            return float.IsFinite(q) ? Mathf.FloorToInt(q) : 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int GroupOfCell(Vector3Int cell, int layer) => _layers[layer].FirstGroup + Slot(cell, layer);

        internal Bounds CellBounds(Vector3Int cell, int layer)
        {
            Vector3 size = _layers[layer].Size;
            var     min  = new Vector3(cell.x * size.x, cell.y * size.y, cell.z * size.z);
            return new Bounds(min + size * 0.5f, size);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal int Slot(Vector3Int cell, int layer)
        {
            Vector3Int cells = _layers[layer].Cells;
            return Wrap(cell.x, cells.x) + cells.x * (Wrap(cell.y, cells.y) + cells.y * Wrap(cell.z, cells.z));
        }

        private static int CellsAlong(float world, float cell)
        {
            if (cell <= 0f || !float.IsFinite(cell) || world <= 0f || !float.IsFinite(world))
                return 1;
            double cells = 2.0 * Math.Ceiling((double)world * 0.5 / cell);
            return (int)Math.Clamp(cells, 1.0, MaxCellsPerAxis);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static long CountOf(Vector3Int cells) => (long)cells.x * cells.y * cells.z;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int Wrap(int at, int length)
        {
            int r = at % length;
            return r < 0 ? r + length : r;
        }
    }
}
