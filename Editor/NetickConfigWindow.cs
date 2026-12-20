using UnityEditor;
using UnityEngine;

namespace Netick.Unity.Editor
{
    /// <summary>The Netick window: the banner and version, then two tabs. Settings holds the project's
    /// settings, made on first use where the runtime loads them from; Sandboxes shows what runs, and is shown on
    /// entering Play Mode. It also links to Netick's site, docs and Discord.</summary>
    public sealed class NetickConfigWindow : EditorWindow
    {
        private const string Folder   = "Assets/Netick/Resources";
        private const string Site     = "https://www.netick.net";
        private const string Docs     = "https://netick.net/docs/3/host-client/";
        private const string Discord  = "https://discord.com/invite/uV6bfG66Fx";
        private const string Claim    = "https://netick.net/claim/";
        private const string TabKey   = "Netick.Window.Tab";   // in the session: Play Mode reloads scripts
        private const int    Settings = 0, Sandboxes = 1;

        private NetickConfig            _settings;
        private UnityEditor.Editor      _editor;
        private Vector2                 _scroll;
        private readonly SandboxesPanel _sandboxes = new();

        private static int Tab
        {
            get => SessionState.GetInt(TabKey, Settings);
            set => SessionState.SetInt(TabKey, value);
        }

        [MenuItem("Tools/Netick/Settings", false, 0)]
        public static void Open() => Show(Settings);

        [MenuItem("Tools/Netick/Sandboxes", false, 1)]
        public static void OpenSandboxes() => Show(Sandboxes);

        private static void Show(int tab)
        {
            Tab = tab;
            GetWindow<NetickConfigWindow>(false, "Netick", true).Repaint();
        }

        [InitializeOnLoadMethod]
        private static void FollowPlayMode() => EditorApplication.playModeStateChanged += state =>
        {
            if (state == PlayModeStateChange.EnteredPlayMode)
                Tab = Sandboxes;
        };

        private void OnInspectorUpdate()
        {
            if (Tab == Sandboxes && Application.isPlaying)
                Repaint();
        }

        [MenuItem("Tools/Netick/Docs", false, 100)]
        private static void OpenDocs() => Application.OpenURL(Docs);

        [MenuItem("Tools/Netick/Discord", false, 101)]
        private static void OpenDiscord() => Application.OpenURL(Discord);

        [MenuItem("Tools/Netick/Site", false, 102)]
        private static void OpenSite() => Application.OpenURL(Site);

        [MenuItem("Tools/Netick/Lag Compensation", false, 103)]
        private static void OpenLagCompensation() => Application.OpenURL(Claim);

        /// <summary>The project's settings asset, made in <c>Assets/Netick/Resources</c> when there is none.</summary>
        public static NetickConfig ProjectSettings()
        {
            NetickConfig settings = NetickConfig.Default;
            if (settings != null)
                return settings;
            if (!AssetDatabase.IsValidFolder("Assets/Netick"))
                AssetDatabase.CreateFolder("Assets", "Netick");
            if (!AssetDatabase.IsValidFolder(Folder))
                AssetDatabase.CreateFolder("Assets/Netick", "Resources");
            settings = CreateInstance<NetickConfig>();
            AssetDatabase.CreateAsset(settings, $"{Folder}/{NetickConfig.ResourceName}.asset");
            NetworkPrefabFinder.Refresh(settings);
            AssetDatabase.SaveAssets();
            return settings;
        }

        private void OnGUI()
        {
            if (_settings == null)
            {
                _settings = ProjectSettings();
                DestroyImmediate(_editor);
                _editor = null;
            }

            if (_editor == null)
                _editor = UnityEditor.Editor.CreateEditor(_settings);

            bool hierarchy = EditorGUIUtility.hierarchyMode, wide = EditorGUIUtility.wideMode;
            EditorGUIUtility.hierarchyMode = true;
            EditorGUIUtility.wideMode      = position.width > 330f;
            _scroll                        = EditorGUILayout.BeginScrollView(_scroll);
            DrawBanner();
            using (new EditorGUILayout.VerticalScope(EditorStyles.inspectorDefaultMargins))
            {
                DrawVersion();
                int count = Network.Sandboxes.Count;
                Tab = GUILayout.Toolbar(Tab, new[] { "Settings", count > 0 ? $"Sandboxes ({count})" : "Sandboxes" }, GUILayout.Height(24f));
                EditorGUILayout.Space(4f);
                if (Tab == Sandboxes)
                    _sandboxes.Draw(this);
                else
                {
                    using (new EditorGUILayout.HorizontalScope())
                    {
                        GUILayout.Label(AssetDatabase.GetAssetPath(_settings), EditorStyles.miniLabel, GUILayout.MinWidth(0f));
                        GUILayout.FlexibleSpace();
                        if (GUILayout.Button("Select", EditorStyles.miniButton, GUILayout.Width(50)))
                            Selection.activeObject = _settings;
                    }

                    EditorGUILayout.Space(4f);
                    _editor.OnInspectorGUI();
                }
            }

            EditorGUILayout.EndScrollView();
            EditorGUIUtility.hierarchyMode = hierarchy;
            EditorGUIUtility.wideMode      = wide;
        }

        private static Texture  _banner;
        private static GUIStyle _versionStyle;

        private static void DrawBanner()
        {
            if (_banner == null)
                _banner = Resources.Load<Texture>("NetickBanner");
            Rect strip = GUILayoutUtility.GetRect(0f, 70f, GUILayout.ExpandWidth(true));
            EditorGUI.DrawRect(strip, new Color(0.13f, 0.13f, 0.13f));
            if (_banner != null)
            {
                float height = strip.height - 10f;
                float width  = Mathf.Min(height * _banner.width / _banner.height, strip.width - 16f);
                GUI.DrawTexture(new Rect(strip.x + 8f, strip.y + 5f, width, height), _banner, ScaleMode.ScaleToFit);
            }
        }

        private static void DrawVersion()
        {
            _versionStyle ??= new GUIStyle(EditorStyles.helpBox) { fontSize = 12, padding = new RectOffset(10, 10, 10, 10) };
            Color was = GUI.backgroundColor;
            GUI.backgroundColor = Color.black;
            EditorGUILayout.LabelField($"Netick 3 [Beta] - {Network.Version}", _versionStyle);
            GUI.backgroundColor = was;
            EditorGUILayout.Space(2f);
        }

        private void OnDisable()
        {
            if (_editor != null)
                DestroyImmediate(_editor);
        }
    }
}
