using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;

namespace SilverEcho.ForsakenWorld.Editor
{
    public sealed class MapPatcherWindow : EditorWindow
    {
        // Actual a05.ecbsd ornament: "1\litmodel_515.bmd" under LitModels\a05.
        internal const string ExamplePath = @"LitModels\a05\1\litmodel_515.bmd";
        private const string RootPreference = "SilverEcho.ForsakenWorld.GameDataRoot";
        [SerializeField] private List<string> paths = new List<string> { "" };
        [SerializeField] private string gameRoot = "";
        [SerializeField] private string lastMapFolder = "";
        private Vector2 scroll;
        private string status = "";
        private MessageType statusType = MessageType.Info;
        private string backupFolder;
        private GUIStyle placeholderStyle;
        private bool placeholderDarkSkin;

        [MenuItem("Tools/Angelica 2.x/Map Patcher")]
        public static void Open()
        {
            var window = GetWindow<MapPatcherWindow>("Map Patcher");
            window.minSize = new Vector2(560, 320);
        }

        private void OnEnable()
        {
            if (paths == null) paths = new List<string> { "" };
            if (string.IsNullOrEmpty(gameRoot)) gameRoot = EditorPrefs.GetString(RootPreference, "");
        }

        private void OnGUI()
        {
            EditorGUILayout.Space(8);
            EditorGUILayout.LabelField("Litmodels for the map", EditorStyles.boldLabel);
            EditorGUILayout.LabelField("Position, rotation and scale are taken from the BMD.", EditorStyles.wordWrappedLabel);
            using (new EditorGUILayout.HorizontalScope())
            {
                gameRoot = EditorGUILayout.TextField(new GUIContent("Game folder", "Root folder containing LitModels. If empty, it is detected from maps/<map>."), gameRoot);
                if (GUILayout.Button("…", GUILayout.Width(30)))
                {
                    string selected = EditorUtility.OpenFolderPanel("Game folder containing LitModels", gameRoot, "");
                    if (!string.IsNullOrEmpty(selected)) gameRoot = selected;
                }
            }
            EditorGUILayout.Space(6);
            scroll = EditorGUILayout.BeginScrollView(scroll);
            int remove = -1;
            for (int i = 0; i < paths.Count; i++)
            {
                using (new EditorGUILayout.HorizontalScope())
                {
                    EditorGUILayout.LabelField((i + 1).ToString(), GUILayout.Width(24));
                    Rect rect = EditorGUILayout.GetControlRect();
                    paths[i] = EditorGUI.TextField(rect, paths[i]);
                    if (string.IsNullOrEmpty(paths[i]) && Event.current.type == EventType.Repaint)
                    {
                        if (placeholderStyle == null || placeholderDarkSkin != EditorGUIUtility.isProSkin)
                        {
                            placeholderDarkSkin = EditorGUIUtility.isProSkin;
                            placeholderStyle = new GUIStyle(EditorStyles.label) { fontStyle = FontStyle.Italic };
                            placeholderStyle.normal.textColor = placeholderDarkSkin ? new Color(.55f, .55f, .55f) : Color.gray;
                        }
                        rect.xMin += 4;
                        GUI.Label(rect, ExamplePath, placeholderStyle);
                    }
                    if (GUILayout.Button(new GUIContent("−", "Remove row"), GUILayout.Width(28))) remove = i;
                }
            }
            if (remove >= 0) paths.RemoveAt(remove);
            if (GUILayout.Button(new GUIContent("+", "Add Litmodel"), GUILayout.Width(34))) paths.Add("");
            EditorGUILayout.EndScrollView();
            EditorGUILayout.LabelField("Path from the game root: LitModels\\<map>\\…\\model.bmd", EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.Space(6);
            using (new EditorGUI.DisabledScope(paths.Count == 0 || paths.Any(string.IsNullOrWhiteSpace)))
                if (GUILayout.Button("Patch map", GUILayout.Height(34))) PatchMap();
            if (!string.IsNullOrEmpty(status)) EditorGUILayout.HelpBox(status, statusType);
            if (!string.IsNullOrEmpty(backupFolder) && GUILayout.Button("Open backup"))
                EditorUtility.RevealInFinder(backupFolder);
            EditorGUILayout.Space(6);
        }

        private void PatchMap()
        {
            string folder = EditorUtility.OpenFolderPanel("Select the folder with the map files", lastMapFolder, "");
            if (string.IsNullOrEmpty(folder)) return;
            lastMapFolder = folder;
            backupFolder = null;
            try
            {
                EditorUtility.DisplayProgressBar("Map Patcher", "Checking Litmodels and writing the map…", .35f);
                var package = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(MapPatcherWindow).Assembly);
                if (package == null) throw new InvalidOperationException("Angelica Unity package not found.");
                var encoding = new MapPatcherGbk(File.ReadAllBytes(Path.Combine(package.resolvedPath, "Runtime", "Data", "gbk_table.bin")));
                var report = MapPatcherFiles.Patch(folder, paths, gameRoot, encoding);
                backupFolder = report.BackupFolder;
                statusType = MessageType.Info;
                status = report.Added == 0
                    ? "All specified Litmodels are already connected. Map files were not changed."
                    : "Map «" + report.MapName + "» patched. Added Litmodels: " + report.Added +
                      ". Updated blocks: " + report.ChangedBlocks + ". Skipped duplicates: " + report.Skipped +
                      ".\nBackup: " + backupFolder;
                Debug.Log("[Map Patcher] " + status + "\n" + report.WorldPath + "\n" + report.SharedDataPath);
            }
            catch (Exception error)
            {
                statusType = MessageType.Error;
                status = error.Message;
                Debug.LogWarning("[Map Patcher] " + error);
            }
            finally { EditorUtility.ClearProgressBar(); }
        }
    }
}
