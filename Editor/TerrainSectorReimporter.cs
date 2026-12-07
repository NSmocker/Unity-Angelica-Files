using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SilverEcho.ForsakenWorld.Editor
{
    /// <summary>Replaces mesh terrain inside existing sector prefabs with Unity Terrain.</summary>
    public static class TerrainSectorReimporter
    {
        private static GameDataIndex index;

        public static string Replace(string sectorsFolder, int start, int count)
        {
            sectorsFolder = (sectorsFolder ?? string.Empty).Replace('\\', '/').TrimEnd('/');
            if (!AssetDatabase.IsValidFolder(sectorsFolder))
                throw new DirectoryNotFoundException("Sector folder not found: " + sectorsFolder);

            var prefabs = AssetDatabase.FindAssets("t:Prefab", new[] { sectorsFolder })
                .Select(AssetDatabase.GUIDToAssetPath)
                .Where(path => Path.GetFileName(path).StartsWith("Sector_", StringComparison.OrdinalIgnoreCase))
                .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (prefabs.Length == 0)
                throw new InvalidDataException("No sector prefabs in " + sectorsFolder);

            int end = Math.Min(prefabs.Length, Math.Max(start, 0) + Math.Max(count, 0));
            start = Math.Max(0, start);
            var source = Source(prefabs[0]);
            var decoder = GameDataBrowserWindow.GetGameDataDecoder();
            var parser = new TerrainParser(decoder);
            var document = parser.Parse(File.ReadAllBytes(source.Trn2), source.Relative);
            var shader = UnityTerrainSectorBuilder.FindShader();
            if (shader == null)
                throw new InvalidOperationException("Pipeline Terrain shader is unavailable.");
            EnsureIndex(source.GameRoot, decoder);

            var mapFolder = Path.GetDirectoryName(sectorsFolder).Replace('\\', '/');
            int replaced = 0;
            var errors = new List<string>();
            try
            {
                for (int i = start; i < end; i++)
                {
                    string prefab = prefabs[i];
                    string name = Path.GetFileNameWithoutExtension(prefab);
                    if (!int.TryParse(name.Substring("Sector_".Length), out int sector) ||
                        sector < 0 || sector >= document.Subs.Length)
                    {
                        errors.Add(name + ": sector index is outside the terrain.");
                        continue;
                    }

                    if (EditorUtility.DisplayCancelableProgressBar(
                            "Unity Terrain", name + " (" + (i + 1) + "/" + prefabs.Length + ")",
                            (float)(i - start) / Math.Max(1, end - start)))
                        break;

                    try
                    {
                        Install(prefab, document, parser, sector, source, shader, mapFolder);
                        replaced++;
                    }
                    catch (Exception exception) when (
                        exception is IOException || exception is InvalidDataException ||
                        exception is InvalidOperationException || exception is FileNotFoundException)
                    {
                        errors.Add(name + ": " + exception.Message);
                        Debug.LogError(name + ": " + exception);
                    }
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                AssetDatabase.SaveAssets();
            }

            return "replaced=" + replaced + " range=" + start + "-" + (end - 1) +
                " total=" + prefabs.Length + " errors=" + errors.Count +
                (errors.Count == 0 ? string.Empty : "\n" + string.Join("\n", errors.Take(8)));
        }

        private static void Install(
            string prefabPath, TerrainDocument document, TerrainParser parser, int sector,
            MapSource source, Shader shader, string mapFolder)
        {
            string relativeDir = Path.GetDirectoryName(source.Relative)?.Replace('\\', '/') ?? string.Empty;
            var sub = document.Subs[sector];
            var blockFile = Require(Join(relativeDir, sub.Name + ".t2bk"));
            var maskFile = Require(Join(relativeDir, sub.Name + ".t2mk"));
            var blocks = parser.ReadBlocks(File.ReadAllBytes(blockFile.FullPath), document.BlockGrid, blockFile.RelativePath);
            var masks = parser.ReadMasks(File.ReadAllBytes(maskFile.FullPath), maskFile.RelativePath);
            var warnings = new List<string>();
            string output = mapFolder + "/terrains/" + Sanitize(sub.Name);
            var layerBindings = new Dictionary<string, Texture2D>();
            var built = UnityTerrainSectorBuilder.Build(
                document, sector, blocks, masks,
                texture => Texture(document, texture, source, warnings),
                texture => TextureFlip(document, texture, source),
                shader, output, layerBindings, warnings, out _, out _);
            TerrainAssetImporter.RepairLayerBindings(layerBindings);
            foreach (string warning in warnings)
                Debug.LogWarning(sub.Name + ": " + warning);
            if (built == null)
                throw new InvalidDataException(sub.Name + " has no visible terrain.");

            var contents = PrefabUtility.LoadPrefabContents(prefabPath);
            try
            {
                var group = contents.transform.Find("Terrain");
                if (group == null)
                {
                    group = new GameObject("Terrain").transform;
                    group.SetParent(contents.transform, false);
                }

                for (int i = group.childCount - 1; i >= 0; i--)
                    Object.DestroyImmediate(group.GetChild(i).gameObject);
                built.transform.SetParent(group, true);
                PrefabUtility.SaveAsPrefabAsset(contents, prefabPath, out bool saved);
                if (!saved)
                    throw new InvalidOperationException("Could not save sector prefab: " + prefabPath);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(contents);
            }
        }

        private static Texture2D Texture(TerrainDocument document, int textureIndex, MapSource source, List<string> warnings)
        {
            if (document.Textures == null || textureIndex < 0 || textureIndex >= document.Textures.Length)
                return null;
            string name = document.Textures[textureIndex];
            var project = TerrainTextureBuilder.FindProjectTexture(name);
            if (project != null)
            {
                var linked = AssetDatabase.LoadAssetAtPath<Texture2D>(TerrainTextureBuilder.GetProjectAssetPath(project));
                if (linked != null) return linked;
            }

            if (index != null && index.TryResolve(name, out var file, out _, true))
            {
                var imported = AssembledTextureImporter.ImportOrUpdate(file.FullPath, file.RelativePath);
                if (imported.Texture != null) return imported.Texture;
                warnings.Add(imported.Error);
            }
            else warnings.Add("Ground texture not found: " + name);
            return null;
        }

        private static bool TextureFlip(TerrainDocument document, int textureIndex, MapSource source)
        {
            if (document.Textures == null || textureIndex < 0 || textureIndex >= document.Textures.Length)
                return false;
            var project = TerrainTextureBuilder.FindProjectTexture(document.Textures[textureIndex]);
            return project != null &&
                !Path.GetExtension(project.FullPath).Equals(".dds", StringComparison.OrdinalIgnoreCase);
        }

        private static void EnsureIndex(string gameRoot, GfxTextDecoder decoder)
        {
            if (index != null && string.Equals(index.Root, Path.GetFullPath(gameRoot), StringComparison.OrdinalIgnoreCase))
                return;
            index = new GameDataIndex(gameRoot, decoder);
            index.Scan();
        }

        private static GameDataFile Require(string relative)
        {
            if (index.TryResolve(relative, out var file, out var error))
                return file;
            throw new FileNotFoundException(error ?? relative);
        }

        private static MapSource Source(string prefabPath)
        {
            var root = PrefabUtility.LoadPrefabContents(prefabPath);
            try
            {
                var info = root.GetComponent<MapSourceInfo>();
                if (info == null || string.IsNullOrEmpty(info.Trn2FullPath) || !File.Exists(info.Trn2FullPath))
                    throw new InvalidDataException(prefabPath + " has no readable map source.");
                string trn2 = Path.GetFullPath(info.Trn2FullPath);
                string maps = Path.GetDirectoryName(Path.GetDirectoryName(trn2));
                string gameRoot = Path.GetDirectoryName(maps);
                string relative = trn2.Substring(gameRoot.Length).TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    .Replace('\\', '/');
                return new MapSource { Trn2 = trn2, GameRoot = gameRoot, Relative = relative };
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        private static string Join(string directory, string file) =>
            string.IsNullOrEmpty(directory) ? file : directory + "/" + file;

        private static string Sanitize(string name)
        {
            if (string.IsNullOrEmpty(name)) return "sector";
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return name;
        }

        private struct MapSource
        {
            public string Trn2;
            public string GameRoot;
            public string Relative;
        }
    }
}
