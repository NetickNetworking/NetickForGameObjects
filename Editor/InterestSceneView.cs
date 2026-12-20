using System.Collections.Generic;
using UnityEditor;
using UnityEngine;

namespace Netick.Unity.Editor
{
    /// <summary>Draws area of interest in the Scene view, while editing and while playing (Tools > Netick > Show
    /// Interest Cells): one layer's cells around the view, coloured by interest group so cells that share one stand
    /// out; each selected AreaOfInterest object's cell and group; and while playing, every peer's areas and the cells
    /// they cover. While editing, the cells come from the selected settings asset, else the project's.</summary>
    [InitializeOnLoad]
    public static class InterestSceneView
    {
        private const string MenuPath     = "Tools/Netick/Show Interest Cells";
        private const int    Reach        = 8;
        private const int    Labelled     = 2;
        private const int    MaxAreaCells = 512;

        private static readonly List<(uint peer, int layer, Bounds bounds)> Areas = new();
        private static readonly Vector3[]                                   Quad  = new Vector3[4];
        private static GUIStyle                                             _label;

        static InterestSceneView()
        {
            SceneView.duringSceneGui    += Draw;
            EditorApplication.delayCall += () => Menu.SetChecked(MenuPath, Enabled);
        }

        /// <summary>Draw interest cells in the Scene view. A preference of this machine, not a project setting.</summary>
        public static bool Enabled
        {
            get => EditorPrefs.GetBool("Netick.InterestCells", false);
            set
            {
                EditorPrefs.SetBool("Netick.InterestCells", value);
                Menu.SetChecked(MenuPath, value);
                SceneView.RepaintAll();
            }
        }

        /// <summary>The layer whose cells are drawn.</summary>
        public static int Layer
        {
            get => EditorPrefs.GetInt("Netick.InterestLayer", 0);
            set
            {
                EditorPrefs.SetInt("Netick.InterestLayer", Mathf.Max(0, value));
                SceneView.RepaintAll();
            }
        }

        [MenuItem(MenuPath, false, 50)]
        private static void Toggle() => Enabled = !Enabled;

        private static GUIStyle LabelStyle => _label ??= new GUIStyle(EditorStyles.miniBoldLabel) { alignment = TextAnchor.MiddleCenter };

        private static void Draw(SceneView view)
        {
            if (!Enabled || Event.current.type != EventType.Repaint)
                return;
            InterestGrid grid = GridInView(out NetworkSandbox sandbox);
            if (grid.Layers == 0)
                return;
            int     layer = Mathf.Clamp(Layer, 0, grid.Layers - 1);
            Vector3 size  = grid.CellSize(layer);
            if (size.x <= 0f && size.y <= 0f && size.z <= 0f)
                return;

            using (new Handles.DrawingScope())
            {
                Around(grid, layer, size, view.pivot);
                if (sandbox != null)
                    PeerAreas(grid, layer, sandbox);
                Selected(grid, sandbox != null);
            }
        }

        private static InterestGrid GridInView(out NetworkSandbox sandbox)
        {
            sandbox = null;
            if (Application.isPlaying)
                foreach (NetworkSandbox s in Network.Sandboxes)
                    if (s.IsRunning && s.InterestManagement != null && s.InterestManagement.Layers > 0 && (sandbox == null || s.IsServer))
                        sandbox = s;
            if (sandbox != null)
                return sandbox.InterestManagement.Grid;
            if (Selection.activeObject is NetickConfig selected)
                return selected.MakeInterestGrid();
            return NetickConfig.Default != null ? NetickConfig.Default.MakeInterestGrid() : default;
        }

        private static void Around(InterestGrid grid, int layer, Vector3 size, Vector3 pivot)
        {
            Vector3Int at = grid.CellOf(pivot, layer);
            int rx = size.x > 0f ? Reach : 0, ry = size.y > 0f ? Reach / 4 : 0, rz = size.z > 0f ? Reach : 0;
            for (int x = -rx; x <= rx; x++)
                for (int y = -ry; y <= ry; y++)
                    for (int z = -rz; z <= rz; z++)
                    {
                        var  cell  = new Vector3Int(at.x + x, at.y + y, at.z + z);
                        int  group = grid.GroupOfCell(cell, layer);
                        bool near  = Mathf.Abs(x) <= Labelled && Mathf.Abs(y) <= Labelled && Mathf.Abs(z) <= Labelled;
                        Cell(grid, layer, cell, pivot.y, ColorOf(group), near ? 0.06f : 0.02f, near ? $"{group}" : null);
                    }
        }

        private static void PeerAreas(InterestGrid grid, int layer, NetworkSandbox sandbox)
        {
            sandbox.InterestManagement.GetAreas(Areas);
            foreach (var (peer, areaLayer, bounds) in Areas)
            {
                Handles.color = new Color(1f, 0.8f, 0.1f, 0.9f);
                Handles.DrawWireCube(bounds.center, bounds.size);
                Handles.Label(bounds.max, $"peer {peer}", LabelStyle);
                if (areaLayer != layer)
                    continue;
                Vector3Int min = grid.CellOf(bounds.min, layer), max = grid.CellOf(bounds.max, layer), cells = grid.Cells(layer);
                int nx = (int)System.Math.Min((long)max.x - min.x + 1, cells.x);
                int ny = (int)System.Math.Min((long)max.y - min.y + 1, cells.y);
                int nz = (int)System.Math.Min((long)max.z - min.z + 1, cells.z);
                if (nx <= 0 || ny <= 0 || nz <= 0 || (long)nx * ny * nz > MaxAreaCells)
                    continue;
                for (int dx = 0; dx < nx; dx++)
                    for (int dy = 0; dy < ny; dy++)
                        for (int dz = 0; dz < nz; dz++)
                            Cell(grid, layer, new Vector3Int(min.x + dx, min.y + dy, min.z + dz), bounds.center.y, new Color(1f, 0.8f, 0.1f), 0.12f, null);
            }
        }

        private static void Selected(InterestGrid grid, bool playing)
        {
            foreach (GameObject go in Selection.gameObjects)
            {
                if (!go.TryGetComponent(out NetworkObject no) || no.BroadPhaseFilter != BroadPhaseFilter.AreaOfInterest)
                    continue;
                int        layer = Mathf.Clamp(no.AoILayer, 0, grid.Layers - 1);
                Vector3    p     = playing && no.IsValid ? no.AreaPosition : EditPosition(no);
                Vector3Int cell  = grid.CellOf(p, layer);
                int        group = grid.GroupOfCell(cell, layer);
                Cell(grid, layer, cell, p.y, Color.white, 0.18f, null);
                Handles.Label(p + Vector3.up * 0.5f, $"layer {layer}, group {group}", LabelStyle);
            }
        }

        // Where a placed or prefab object's cell is taken from before it runs: as NetworkObject does at runtime.
        private static Vector3 EditPosition(NetworkObject no)
        {
            foreach (NetworkTransform t in no.GetComponentsInChildren<NetworkTransform>(true))
                if (t.UseForAOIPosition && t.GetComponentInParent<NetworkObject>(true) == no)
                    return t.transform.position;
            return no.transform.position;
        }

        private static void Cell(InterestGrid grid, int layer, Vector3Int cell, float height, Color color, float fill, string label)
        {
            Bounds b = grid.CellBounds(cell, layer);
            if (b.size.y <= 0f)
            {
                Vector3 c = new(b.center.x, height, b.center.z), e = b.extents;
                Quad[0] = c + new Vector3(-e.x, 0f, -e.z);
                Quad[1] = c + new Vector3(-e.x, 0f, e.z);
                Quad[2] = c + new Vector3(e.x, 0f, e.z);
                Quad[3] = c + new Vector3(e.x, 0f, -e.z);
                Handles.DrawSolidRectangleWithOutline(Quad, new Color(color.r, color.g, color.b, fill), new Color(color.r, color.g, color.b, 0.5f));
                if (label != null)
                    Handles.Label(c, label, LabelStyle);
                return;
            }

            Handles.color = new Color(color.r, color.g, color.b, 0.5f);
            Handles.DrawWireCube(b.center, b.size);
            if (label != null)
                Handles.Label(b.center, label, LabelStyle);
        }

        private static Color ColorOf(int group) => Color.HSVToRGB(group * 0.618034f % 1f, 0.55f, 1f);
    }
}
