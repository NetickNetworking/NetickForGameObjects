using System;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEditor.ProjectWindowCallback;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace Netick.Unity.Editor
{
    internal static class CreateMenus
    {
        internal const string BehaviourTemplate =
            "using Netick;\n" +
            "using Netick.Unity;\n" +
            "using UnityEngine;\n" +
            "\n" +
            "public class #SCRIPTNAME# : NetworkBehaviour\n" +
            "{\n" +
            "    // State every peer sees. Its state owner writes it, and so does a client that predicts this object.\n" +
            "    [Networked] public int Health { get; set; } = 100;\n" +
            "\n" +
            "    // Spawned on this peer, with its state.\n" +
            "    public override void NetworkStart()\n" +
            "    {\n" +
            "    }\n" +
            "\n" +
            "    // Each tick, on the peers that simulate this object: change state here.\n" +
            "    public override void NetworkFixedUpdate()\n" +
            "    {\n" +
            "        // if (FetchInput(out MyInput input)) { ... }\n" +
            "    }\n" +
            "\n" +
            "    // Each frame: show the state, without changing it.\n" +
            "    public override void NetworkRender()\n" +
            "    {\n" +
            "    }\n" +
            "}\n";

        internal const string InputTemplate =
            "using Netick;\n" +
            "using UnityEngine;\n" +
            "\n" +
            "// What a player sends each tick. Set it in OnInput with sandbox.SetInput(new #SCRIPTNAME# { ... }),\n" +
            "// and read it in NetworkFixedUpdate with FetchInput(out #SCRIPTNAME# input).\n" +
            "public struct #SCRIPTNAME# : INetworkInput\n" +
            "{\n" +
            "    public Vector2 Move;\n" +
            "    public bool    Jump;\n" +
            "}\n";

        internal const string ListenerTemplate =
            "using Netick;\n" +
            "using Netick.Unity;\n" +
            "using UnityEngine;\n" +
            "\n" +
            "// Hears its sandbox's events: place it in a scene the sandbox loads, or on the sandbox prefab.\n" +
            "public class #SCRIPTNAME# : NetworkEventsListener\n" +
            "{\n" +
            "    public override void OnStartup(NetworkSandbox sandbox)\n" +
            "    {\n" +
            "    }\n" +
            "\n" +
            "    // Each frame: sample this machine's input, e.g. sandbox.SetInput(new MyInput { ... }).\n" +
            "    public override void OnInput(NetworkSandbox sandbox)\n" +
            "    {\n" +
            "    }\n" +
            "\n" +
            "    public override void OnPlayerJoined(NetworkSandbox sandbox, NetworkPlayerId player)\n" +
            "    {\n" +
            "    }\n" +
            "\n" +
            "    public override void OnPlayerLeft(NetworkSandbox sandbox, NetworkPlayerId player)\n" +
            "    {\n" +
            "    }\n" +
            "}\n";

        [MenuItem("Assets/Create/Netick/Network Behaviour Script", false, 80)]
        private static void BehaviourScript() => CreateScript("NewNetworkBehaviour.cs", BehaviourTemplate);

        [MenuItem("Assets/Create/Netick/Network Input Script", false, 81)]
        private static void InputScript() => CreateScript("NewNetworkInput.cs", InputTemplate);

        [MenuItem("Assets/Create/Netick/Network Events Listener Script", false, 82)]
        private static void ListenerScript() => CreateScript("NewNetworkEventsListener.cs", ListenerTemplate);

        [MenuItem("GameObject/Netick/Network Object", false, 10)]
        private static void MakeObject(MenuCommand command) => Make(command, "Network Object", typeof(NetworkObject));

        [MenuItem("GameObject/Netick/Network Transform", false, 11)]
        private static void MakeTransform(MenuCommand command) => Make(command, "Network Transform", typeof(NetworkObject), typeof(NetworkTransform));

        [MenuItem("GameObject/Netick/Network Rigidbody", false, 12)]
        private static void MakeBody(MenuCommand command) => Make(command, "Network Rigidbody", typeof(NetworkObject), typeof(Rigidbody), typeof(NetworkRigidbody));

        [MenuItem("GameObject/Netick/Network Rigidbody 2D", false, 13)]
        private static void MakeBody2D(MenuCommand command) => Make(command, "Network Rigidbody 2D", typeof(NetworkObject), typeof(Rigidbody2D), typeof(NetworkRigidbody2D));

        internal static GameObject Make(GameObject parent, string name, params Type[] components)
        {
            var go = new GameObject(name, components);
            StageUtility.PlaceGameObjectInCurrentStage(go);
            GameObjectUtility.SetParentAndAlign(go, parent);
            GameObjectUtility.EnsureUniqueNameForSibling(go);
            Undo.RegisterCreatedObjectUndo(go, $"Create {name}");
            Selection.activeObject = go;
            return go;
        }

        private static void Make(MenuCommand command, string name, params Type[] components) => Make(command.context as GameObject, name, components);

        internal static string Fill(string template, string fileName)
        {
            var name = new StringBuilder();
            foreach (char ch in Path.GetFileNameWithoutExtension(fileName))
                if (char.IsLetterOrDigit(ch) || ch == '_')
                    name.Append(ch);
            if (name.Length == 0 || char.IsDigit(name[0]))
                name.Insert(0, '_');
            return template.Replace("#SCRIPTNAME#", name.ToString());
        }

        private static void CreateScript(string fileName, string template)
        {
            var write = ScriptableObject.CreateInstance<WriteScript>();
            write.Template = template;
            var icon = EditorGUIUtility.IconContent("cs Script Icon").image as Texture2D;
#if UNITY_6000_4_OR_NEWER
            ProjectWindowUtil.StartNameEditingIfProjectWindowExists(EntityId.None, write, fileName, icon, null);
#else
            ProjectWindowUtil.StartNameEditingIfProjectWindowExists(0, write, fileName, icon, null);
#endif
        }

        // Unity 6.4 replaced the int instance ids of EndNameEditAction with EntityId.
#if UNITY_6000_4_OR_NEWER
        private sealed class WriteScript : AssetCreationEndAction
        {
            public string Template;

            public override void Action(EntityId entityId, string pathName, string resourceFile) => Write(Template, pathName);
        }
#else
        private sealed class WriteScript : EndNameEditAction
        {
            public string Template;

            public override void Action(int instanceId, string pathName, string resourceFile) => Write(Template, pathName);
        }
#endif

        private static void Write(string template, string pathName)
        {
            File.WriteAllText(pathName, Fill(template, pathName));
            AssetDatabase.ImportAsset(pathName);
            ProjectWindowUtil.ShowCreatedAsset(AssetDatabase.LoadAssetAtPath<MonoScript>(pathName));
        }
    }
}
