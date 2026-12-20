using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using Netick;
using UnityEditor;
using UnityEngine;

namespace Netick.Unity.Editor
{
    [InitializeOnLoad]
    internal static class EditorRoomService
    {
        [Serializable]
        private sealed class Saved
        {
            public int           Port                = RoomService.DefaultPort;
            public RoomPromotion Promotion           = RoomPromotion.Oldest;
            public float         ServiceDelaySeconds = 0.15f;
            public float         DetectSeconds       = 4f;
        }

        private const string RunningKey = "Netick.RoomService.Running";

        private static readonly Saved _saved = new();

        static EditorRoomService()
        {
            string json = EditorPrefs.GetString(Key, "");
            if (!string.IsNullOrEmpty(json))
                JsonUtility.FromJsonOverwrite(json, _saved);
            Network.RoomServiceStarted                += Apply;
            AssemblyReloadEvents.beforeAssemblyReload += BeforeReload;
            EditorApplication.quitting                += Network.StopRoomService;
            int port = SessionState.GetInt(RunningKey, 0);
            SessionState.EraseInt(RunningKey);
            if (port > 0)
                TryRun(port);
        }

        private static string Key => "Netick.RoomService." + PlayerSettings.productGUID;

        internal static int Port
        {
            get => _saved.Port;
            set => _saved.Port = Mathf.Clamp(value, 1, 65535);
        }

        internal static RoomPromotion Promotion
        {
            get => _saved.Promotion;
            set => _saved.Promotion = value;
        }

        internal static float ServiceDelaySeconds
        {
            get => _saved.ServiceDelaySeconds;
            set => _saved.ServiceDelaySeconds = Mathf.Max(0f, value);
        }

        internal static float DetectSeconds
        {
            get => _saved.DetectSeconds;
            set => _saved.DetectSeconds = Mathf.Max(0.5f, value);
        }

        internal static void Save()
        {
            EditorPrefs.SetString(Key, JsonUtility.ToJson(_saved));
            if (Network.RoomService != null)
                Apply(Network.RoomService);
        }

        private static void Apply(RoomService service)
        {
            service.Promotion           = _saved.Promotion;
            service.ServiceDelaySeconds = _saved.ServiceDelaySeconds;
            service.DetectSeconds       = _saved.DetectSeconds;
        }

        internal static bool TryRun(int port)
        {
            try
            {
                Network.RunRoomService(port);
                return true;
            }
            catch (SocketException e)
            {
                NetickLogger.LogWarning($"[Netick] The room service cannot listen on port {port}: {e.Message}");
                return false;
            }
        }

        // Its thread must not outlive the scripts; it starts again after the reload, its rooms empty.
        private static void BeforeReload()
        {
            if (Network.RoomService is { IsRunning: true } service)
                SessionState.SetInt(RunningKey, service.Port);
            Network.StopRoomService();
        }

        private static string Folder => Path.GetFullPath("Library/NetickRoomService");

        internal static void RunOutside()
        {
            string sources = SourceFolder();
            if (sources == null)
            {
                NetickLogger.LogError("[Netick] The room service's sources (RoomService.cs) are not in this project.");
                return;
            }

            if (!FindDotnet(out string dotnet, out int major))
            {
                EditorUtility.DisplayDialog("Netick Room Service", "Running the room service outside the editor needs the .NET SDK, 6 or later, " +
                                                                   "to build it. Install it from https://dot.net, then try again.", "OK");
                return;
            }

            string dll = Build(dotnet, major, sources);
            if (dll == null)
                return;
            Network.StopRoomService();
            string args = $"\"{dll}\" --port {_saved.Port} --promotion {_saved.Promotion.ToString().ToLowerInvariant()} " +
                          $"--delay {_saved.ServiceDelaySeconds.ToString(CultureInfo.InvariantCulture)} --detect {_saved.DetectSeconds.ToString(CultureInfo.InvariantCulture)}";
            Launch(dotnet, args);
            NetickLogger.Log($"[Netick] The room service runs outside the editor on port {_saved.Port}. To run it on another machine with .NET " +
                             $"installed, copy {Path.GetDirectoryName(dll)} there and run: dotnet NetickRoomService.dll --port {_saved.Port}");
        }

        private static string SourceFolder()
        {
            foreach (string guid in AssetDatabase.FindAssets("RoomService t:MonoScript"))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (Path.GetFileName(path) == "RoomService.cs")
                    return Path.GetDirectoryName(Path.GetFullPath(FileUtil.GetPhysicalPath(path)));
            }

            return null;
        }

        // The newest SDK: on the PATH, where installers put it, then the one Unity 6.6 and later bring.
        private static bool FindDotnet(out string dotnet, out int major)
        {
            bool     windows    = Application.platform == RuntimePlatform.WindowsEditor;
            string   exe        = windows ? "dotnet.exe" : "dotnet";
            string   home       = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string[] candidates =
            {
                "dotnet",
                windows ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", exe) : "/usr/local/share/dotnet/dotnet",
                windows ? "" : "/usr/share/dotnet/dotnet",
                Path.Combine(home, ".dotnet", exe),
                Path.Combine(EditorApplication.applicationContentsPath, "DotNetSdk", exe),
            };
            foreach (string candidate in candidates)
                if (candidate.Length > 0 && (candidate == "dotnet" || File.Exists(candidate)) && NewestSdk(candidate, out dotnet, out major) && major >= 6)
                    return true;
            (dotnet, major) = (null, 0);
            return false;
        }

        // "8.0.318 [C:\Program Files\dotnet\sdk]": the major version, and the dotnet beside that folder.
        private static bool NewestSdk(string candidate, out string dotnet, out int major)
        {
            (dotnet, major)           = (null, 0);
            (int exit, string output) = Run(candidate, "--list-sdks", Directory.GetCurrentDirectory(), 20_000);
            if (exit != 0)
                return false;
            foreach (string line in output.Split('\n'))
            {
                int dot = line.IndexOf('.'), open = line.IndexOf('['), close = line.LastIndexOf(']');
                if (dot <= 0 || open < 0 || close < open || !int.TryParse(line.Substring(0, dot).Trim(), out int version) || version < major)
                    continue;
                string root = Path.GetDirectoryName(line.Substring(open + 1, close - open - 1).Trim()) ?? "";
                string exe  = Path.Combine(root, Application.platform == RuntimePlatform.WindowsEditor ? "dotnet.exe" : "dotnet");
                (dotnet, major) = (File.Exists(exe) ? exe : candidate, version);
            }

            return dotnet != null;
        }

        private static string Build(string dotnet, int major, string sources)
        {
            Directory.CreateDirectory(Folder);
            string framework = $"net{major}.0";
            string dll       = Path.Combine(Folder, "bin", "NetickRoomService.dll");
            string stampFile = Path.Combine(Folder, "built.txt");
            string stamp     = Stamp(sources, framework);
            if (File.Exists(dll) && File.Exists(stampFile) && File.ReadAllText(stampFile) == stamp)
                return dll;
            File.WriteAllText(Path.Combine(Folder, "NetickRoomService.csproj"), Project(framework, sources));
            EditorUtility.DisplayProgressBar("Netick Room Service", "Building the room service (once, and after it changes)...", 0.5f);
            (int exit, string output) result;
            try
            {
                result = Run(dotnet, "build -c Release -nologo -p:ImportDirectoryBuildProps=false -p:ImportDirectoryBuildTargets=false", Folder, 300_000);
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }

            if (result.exit != 0 || !File.Exists(dll))
            {
                NetickLogger.LogError($"[Netick] The room service did not build with {dotnet}:\n{result.output}");
                return null;
            }

            File.WriteAllText(stampFile, stamp);
            return dll;
        }

        private static string Project(string framework, string sources) =>
            "<Project Sdk=\"Microsoft.NET.Sdk\">\n" +
            "  <PropertyGroup>\n" +
            "    <OutputType>Exe</OutputType>\n" +
            $"    <TargetFramework>{framework}</TargetFramework>\n" +
            "    <RollForward>Major</RollForward>\n" +
            "    <AssemblyName>NetickRoomService</AssemblyName>\n" +
            "    <RootNamespace>Netick</RootNamespace>\n" +
            "    <StartupObject>Netick.RoomServiceProgram</StartupObject>\n" +
            "    <Nullable>disable</Nullable>\n" +
            "    <ImplicitUsings>disable</ImplicitUsings>\n" +
            "    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>\n" +
            "    <OutputPath>bin</OutputPath>\n" +
            "    <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>\n" +
            "  </PropertyGroup>\n" +
            "  <ItemGroup>\n" +
            $"    <Compile Include=\"{System.Security.SecurityElement.Escape(sources)}{Path.DirectorySeparatorChar}*.cs\" />\n" +
            "  </ItemGroup>\n" +
            "</Project>\n";

        private static string Stamp(string sources, string framework)
        {
            string[] files = Directory.GetFiles(sources, "*.cs");
            Array.Sort(files, StringComparer.Ordinal);
            using var sha = SHA256.Create();
            var       all = new StringBuilder(framework);
            foreach (string file in files)
                all.Append('\n').Append(Path.GetFileName(file)).Append(' ').Append(Convert.ToBase64String(sha.ComputeHash(File.ReadAllBytes(file))));
            return all.ToString();
        }

        // In a window of its own, which stays to show why if it stops: a console on Windows, Terminal on macOS, a terminal
        // or the background on Linux.
        private static void Launch(string dotnet, string args)
        {
            switch (Application.platform)
            {
                case RuntimePlatform.WindowsEditor:
                    Process.Start(new ProcessStartInfo("cmd.exe", $"/k \"\"{dotnet}\" {args}\"") { UseShellExecute = true, WorkingDirectory = Folder });
                    break;
                case RuntimePlatform.OSXEditor:
                    string script = Path.Combine(Folder, "run.command");
                    File.WriteAllText(script, $"#!/bin/sh\n\"{dotnet}\" {args}\n");
                    Run("/bin/chmod", $"+x \"{script}\"", Folder, 5_000);
                    Process.Start("/usr/bin/open", $"\"{script}\"");
                    break;
                default:
                    try
                    {
                        Process.Start(new ProcessStartInfo("x-terminal-emulator", $"-e \"{dotnet}\" {args}") { UseShellExecute = false, WorkingDirectory = Folder });
                    }
                    catch (Win32Exception)
                    {
                        string log = Path.Combine(Folder, "service.log");
                        Process.Start("/bin/sh", $"-c '\"{dotnet}\" {args} > \"{log}\" 2>&1 &'");
                        NetickLogger.Log($"[Netick] No terminal found: the room service runs in the background, logging to {log}.");
                    }

                    break;
            }
        }

        private static (int exit, string output) Run(string file, string args, string folder, int milliseconds)
        {
            var info = new ProcessStartInfo(file, args)
            {
                WorkingDirectory       = folder,
                UseShellExecute        = false,
                CreateNoWindow         = true,
                RedirectStandardOutput = true,
                RedirectStandardError  = true,
            };
            info.EnvironmentVariables["DOTNET_CLI_TELEMETRY_OPTOUT"]       = "1";
            info.EnvironmentVariables["DOTNET_NOLOGO"]                     = "1";
            info.EnvironmentVariables["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
            foreach (string unity in new[] { "MSBuildSDKsPath", "MSBUILD_EXE_PATH", "MSBuildExtensionsPath", "DOTNET_ROOT" })
                info.EnvironmentVariables.Remove(unity);   // the editor's own, for its bundled tools
            var output = new StringBuilder();
            try
            {
                using Process process = Process.Start(info);
                process.OutputDataReceived += (_, e) => Append(output, e.Data);
                process.ErrorDataReceived  += (_, e) => Append(output, e.Data);
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                if (!process.WaitForExit(milliseconds))
                {
                    process.Kill();
                    lock (output)
                        return (-1, output + "\n(timed out)");
                }

                process.WaitForExit();
                lock (output)
                    return (process.ExitCode, output.ToString());
            }
            catch (Win32Exception e)
            {
                return (-1, e.Message);
            }
        }

        private static void Append(StringBuilder output, string line)
        {
            if (line == null)
                return;
            lock (output)
                output.AppendLine(line);
        }
    }
}
