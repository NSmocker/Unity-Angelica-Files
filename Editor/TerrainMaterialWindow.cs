using System.Collections.Generic;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

namespace SilverEcho.ForsakenWorld.Editor
{
    internal sealed class TerrainMaterialWindow : EditorWindow
    {
        private const string ActionName = "Replace Terrain Material";

        [SerializeField] private Material replacement;
        private string status = string.Empty;

        [MenuItem("Tools/Angelica 2.x/" + ActionName)]
        private static void Open()
        {
            var window = GetWindow<TerrainMaterialWindow>(utility: true, title: "Terrain Material");
            window.minSize = new Vector2(360f, 112f);
            window.maxSize = new Vector2(720f, 112f);
        }

        private void OnSelectionChange()
        {
            status = string.Empty;
            Repaint();
        }

        private void OnGUI()
        {
            var terrains = GetSelectedTerrains();
            EditorGUILayout.Space(4f);
            replacement = (Material)EditorGUILayout.ObjectField("Material", replacement, typeof(Material), false);
            EditorGUILayout.LabelField("Selected terrains", terrains.Count.ToString());
            EditorGUILayout.Space(4f);
            using (new EditorGUI.DisabledScope(replacement == null || terrains.Count == 0))
            {
                if (GUILayout.Button("Apply to Selected Terrains"))
                {
                    int changed = ApplyMaterial(terrains, replacement);
                    status = changed == 0
                        ? "The selected terrains already use this material."
                        : $"Updated terrains: {changed}.";
                }
            }
            EditorGUILayout.LabelField(status, EditorStyles.wordWrappedLabel);
        }

        private static List<Terrain> GetSelectedTerrains()
        {
            var terrains = new List<Terrain>();
            foreach (var gameObject in Selection.gameObjects)
            {
                var scene = gameObject.scene;
                if (!scene.IsValid() || !scene.isLoaded || EditorUtility.IsPersistent(gameObject) ||
                    EditorSceneManager.IsPreviewScene(scene))
                    continue;
                if (gameObject.TryGetComponent<Terrain>(out var terrain))
                    terrains.Add(terrain);
            }
            return terrains;
        }

        private static int ApplyMaterial(List<Terrain> terrains, Material material)
        {
            terrains.RemoveAll(terrain => terrain.materialTemplate == material);
            if (terrains.Count == 0)
                return 0;

            Undo.RecordObjects(terrains.ToArray(), ActionName);
            foreach (var terrain in terrains)
            {
                terrain.materialTemplate = material;
                if (PrefabUtility.IsPartOfPrefabInstance(terrain))
                    PrefabUtility.RecordPrefabInstancePropertyModifications(terrain);
            }
            SceneView.RepaintAll();
            return terrains.Count;
        }
    }
}
