using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

namespace SilverEcho.ForsakenWorld.Editor
{
    public static class TerrainAssetImporter
    {
        public const string ShaderName = "Forsaken World/Angelica Terrain";
        public const string HdrpShaderName = AngelicaRenderPipeline.HdrpTerrain;
        public const string UrpUnityTerrainShader = "Universal Render Pipeline/Terrain/Lit";
        public const string HdrpUnityTerrainShader = "HDRP/TerrainLit";
        public const int MaxLayers = 16;
        public sealed class Result
        {
            public string PrefabPath;
            public int Areas, HiddenAreas;
            public long Vertices, Triangles;
            public readonly List<string> Warnings = new List<string>();
        }

        private readonly struct GroundTextureBinding
        {
            internal readonly Texture2D Texture;
            internal readonly bool FlipV;
            internal readonly bool IsSrgb;

            internal GroundTextureBinding(Texture2D texture, bool flipV = false, bool isSrgb = false)
            {
                Texture = texture;
                FlipV = flipV;
                IsSrgb = isSrgb;
            }
        }

        /// <summary>
        /// Generated terrain data lives beside grass/effects/sectors:
        /// Assets/ForsakenWorld/Imported/Maps/&lt;map&gt;/terrains/&lt;sector&gt;.
        /// Ground DDS samples are shared across the map as linear, file-oriented textures.
        /// </summary>
        public static string GetOutputFolder(string relativePath) =>
            MapAssetImporter.GetOutputFolder(relativePath) + "/terrains";

        public static string GetSectorFolder(string relativePath, string sectorName) =>
            GetOutputFolder(relativePath) + "/" + Sanitize(sectorName);

        /// <summary>
        /// Imports a terrain prefab without modifying the current scene. Null sector indices
        /// import all sub-terrains; an explicit selection must contain at least one valid index.
        /// </summary>
        public static Result Import(GameDataFile file, GameDataIndex index, GfxTextDecoder decoder,
            bool showProgress = true, IReadOnlyCollection<int> selectedSectorIndices = null)
        {
            var layerBindings = new Dictionary<string, Texture2D>(StringComparer.OrdinalIgnoreCase);
            Result result;
            using (new GameDataImportSession())
            using (GameDataImportSession.Stage("Terrain"))
                result = ImportCore(file, index, decoder, showProgress, selectedSectorIndices, layerBindings);
            // A mid-import asset reload can discard dirty TerrainLayer assignments while
            // the batch is open. Restore missing bindings and their names after the batch flushes.
            RepairLayerBindings(layerBindings);
            return result;
        }

        internal static void RepairLayerBindings(Dictionary<string, Texture2D> layerBindings)
        {
            int repaired = 0;
            bool changed = false;
            foreach (var pair in layerBindings)
            {
                if (pair.Value == null) continue;
                var layer = AssetDatabase.LoadAssetAtPath<UnityEngine.TerrainLayer>(pair.Key);
                if (layer == null) continue;
                bool rebind = layer.diffuseTexture == null;
                var texture = rebind ? pair.Value : layer.diffuseTexture;
                string name = string.IsNullOrWhiteSpace(texture.name) ? layer.name : texture.name;
                if (!rebind && layer.name == name) continue;
                if (rebind)
                {
                    layer.diffuseTexture = texture;
                    repaired++;
                }
                layer.name = name;
                EditorUtility.SetDirty(layer);
                changed = true;
            }

            if (changed) AssetDatabase.SaveAssets();
            if (repaired > 0)
                Debug.LogWarning("Rebound " + repaired +
                    " terrain layers that were saved without a ground texture.");
        }

        private static Result ImportCore(GameDataFile file, GameDataIndex index, GfxTextDecoder decoder,
            bool showProgress, IReadOnlyCollection<int> selectedSectorIndices,
            Dictionary<string, Texture2D> layerBindings)
        {
            if (file == null || index == null) throw new ArgumentNullException();
            var parser = new TerrainParser(decoder);
            var t = parser.Parse(File.ReadAllBytes(file.FullPath), file.RelativePath);
            HashSet<int> selectedSectors = null;
            if (selectedSectorIndices != null)
            {
                selectedSectors = new HashSet<int>(selectedSectorIndices);
                if (selectedSectors.Count == 0)
                    throw new ArgumentException("Select at least one terrain sector.", nameof(selectedSectorIndices));
                foreach (int sector in selectedSectors)
                    if (sector < 0 || sector >= t.Subs.Length)
                        throw new ArgumentOutOfRangeException(nameof(selectedSectorIndices), sector,
                            file.RelativePath + ": sector index must be between 0 and " + (t.Subs.Length - 1) + ".");
            }
            var result = new Result();
            string folder = GetOutputFolder(file.RelativePath);
            GameObject root = null;
            try
            {
                // Match Godot import_map: warn and skip unreadable subs instead of aborting the map.
                string relativeDir = (Path.GetDirectoryName(file.RelativePath) ?? "").Replace('\\', '/');
                EnsureFolder(folder);
                var texturePackages = TerrainTextureBuilder.FindTexturePackageFolders();
                var textures = new GroundTextureBinding[t.Textures.Length];
                var resolved = new bool[textures.Length];
                var shader = UnityTerrainSectorBuilder.FindShader();
                if (shader == null)
                    result.Warnings.Add("Pipeline Terrain shader was not found. Use a URP or HDRP project.");
                GroundTextureBinding GroundTexture(int textureIndex)
                {
                    if (textureIndex < 0 || textureIndex >= textures.Length)
                    {
                        result.Warnings.Add("Invalid ground texture index: " + textureIndex);
                        return default;
                    }
                    if (!resolved[textureIndex])
                    {
                        textures[textureIndex] = ImportGroundTexture(t.Textures[textureIndex], textureIndex,
                            file, index, texturePackages, result.Warnings);
                        resolved[textureIndex] = true;
                    }
                    return textures[textureIndex];
                }
                root = new GameObject(file.Name + "_Terrain");
                int sectorCount = selectedSectors?.Count ?? t.Subs.Length;
                int sectorOrdinal = 0;
                for (int s = 0; s < t.Subs.Length; s++)
                {
                    // Keep s as the source index: area coordinates, names and height offsets
                    // belong to the full map even when earlier sectors are omitted.
                    if (selectedSectors != null && !selectedSectors.Contains(s)) continue;
                    int progressIndex = sectorOrdinal++;
                    Progress(showProgress, "Reading " + t.Subs[s].Name, (float)progressIndex / sectorCount);
                    GameDataFile blockFile;
                    GameDataFile maskFile;
                    try
                    {
                        blockFile = ResolveRequired(index, Join(relativeDir, t.Subs[s].Name + ".t2bk"));
                        maskFile = ResolveRequired(index, Join(relativeDir, t.Subs[s].Name + ".t2mk"));
                    }
                    catch (FileNotFoundException e)
                    {
                        result.Warnings.Add(e.Message);
                        continue;
                    }

                    Dictionary<long, TerrainBlock> blocks;
                    TerrainMasks masks;
                    int perSide;
                    try
                    {
                        blocks = parser.ReadBlocks(File.ReadAllBytes(blockFile.FullPath), t.BlockGrid, blockFile.RelativePath);
                        masks = parser.ReadMasks(File.ReadAllBytes(maskFile.FullPath), maskFile.RelativePath);
                        perSide = t.AreasPerSubSide;
                        if (masks.Areas.Length != perSide * perSide ||
                            blocks.Count != (t.SubGrid / t.BlockGrid) * (t.SubGrid / t.BlockGrid))
                            throw new InvalidDataException(t.Subs[s].Name + ": block/mask counts do not match TRN2");
                    }
                    catch (InvalidDataException e)
                    {
                        result.Warnings.Add(e.Message);
                        continue;
                    }

                    var sectorObject = UnityTerrainSectorBuilder.Build(
                        t, s, blocks, masks, index => GroundTexture(index).Texture, index => GroundTexture(index).FlipV,
                        shader, GetSectorFolder(file.RelativePath, t.Subs[s].Name), layerBindings,
                        result.Warnings, out int visible, out int hidden);
                    result.Areas += visible;
                    result.HiddenAreas += hidden;
                    if (sectorObject == null)
                        continue;
                    sectorObject.transform.SetParent(root.transform, true);
                    GameDataImportSession.SaveAssets();
                    GameDataImportSession.FlushSave();
                }
                if (result.Areas == 0) throw new InvalidDataException(
                    selectedSectors == null ? "Terrain contains no visible areas." :
                    "Selected terrain sectors contain no readable visible areas. Check their block and mask files.");
                result.PrefabPath = folder + "/" + root.name + ".prefab";
                PrefabUtility.SaveAsPrefabAsset(root, result.PrefabPath, out bool saved);
                if (!saved) throw new IOException("Could not save terrain prefab: " + result.PrefabPath);
                GameDataImportSession.SaveAssets();
                return result;
            }
            finally
            {
                if (root != null) Object.DestroyImmediate(root);
                if (showProgress) EditorUtility.ClearProgressBar();
            }
        }

        private static GroundTextureBinding ImportGroundTexture(string name, int textureIndex, GameDataFile map,
            GameDataIndex index, string[] texturePackages, List<string> warnings)
        {
            var packed = TerrainTextureBuilder.FindPackedTexture(name, texturePackages);
            var project = packed ?? TerrainTextureBuilder.FindProjectTexture(name);
            if (project != null)
            {
                var linked = AssetDatabase.LoadAssetAtPath<Texture2D>(TerrainTextureBuilder.GetProjectAssetPath(project));
                if (linked != null)
                {
                    // Unity's native DDS importer keeps file row zero at V=0.
                    // TextureImporter images use Unity's bottom-up convention.
                    bool flipV = !Path.GetExtension(project.FullPath).Equals(".dds", StringComparison.OrdinalIgnoreCase);
                    return new GroundTextureBinding(linked, flipV, GraphicsFormatUtility.IsSRGBFormat(linked.graphicsFormat));
                }
            }

            var source = project ?? ResolveTexture(index, map.RelativePath, name);
            if (source == null)
            {
                warnings.Add("Ground texture not found: " + name);
                return default;
            }

            try
            {
                DdsDocument header = null;
                if (TextureFileFormat.DetectFile(source.FullPath) == ".dds")
                    header = new DdsHeaderParser().ParseFile(source.FullPath);
                var imported = AssembledTextureImporter.ImportOrUpdate(source.FullPath, source.RelativePath, header);
                if (imported.Texture != null)
                    return new GroundTextureBinding(imported.Texture, !imported.UsedNativeDds,
                        GraphicsFormatUtility.IsSRGBFormat(imported.Texture.graphicsFormat));
                warnings.Add("Ground texture could not be loaded: " + name + " (" + imported.Error + ")");
            }
            catch (Exception e) when (e is InvalidDataException || e is IOException || e is NotSupportedException)
            {
                warnings.Add("Ground texture could not be loaded: " + name + " (" + e.Message + ")");
            }

            return default;
        }


        public static Mesh BuildMesh(TerrainMeshData data, string name)
        {
            int count = data.Positions.Length / 3;
            var vertices = new Vector3[count]; var normals = new Vector3[count]; var uv = new Vector2[count];
            for (int i = 0; i < count; i++)
            {
                vertices[i] = new Vector3(data.Positions[i * 3], data.Positions[i * 3 + 1], data.Positions[i * 3 + 2]);
                normals[i] = new Vector3(data.Normals[i * 3], data.Normals[i * 3 + 1], data.Normals[i * 3 + 2]);
                uv[i] = new Vector2(data.Uvs[i * 2], data.Uvs[i * 2 + 1]);
            }
            var mesh = new Mesh { name = name, indexFormat = count > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16 };
            mesh.vertices = vertices; mesh.normals = normals; mesh.uv = uv; mesh.triangles = data.Indices; mesh.RecalculateBounds();
            return mesh;
        }


        /// <summary>
        /// Godot _area_material: an out-of-range layer index uses {} (texture 0, u/v scale 1,
        /// axis 1, no mask).
        /// </summary>
        public static TerrainLayer ResolveLayer(TerrainMasks masks, int layerIndex)
        {
            if (masks != null && masks.Layers != null && layerIndex >= 0 && layerIndex < masks.Layers.Length &&
                masks.Layers[layerIndex] != null)
                return masks.Layers[layerIndex];
            return new TerrainLayer { TextureIndex = 0, MaskSize = 0, Axis = 1, UScale = 1f, VScale = 1f };
        }

        /// <summary>Godot: clampi(texture, 0, maxi(0, num_texture - 1)).</summary>
        public static int ClampTextureIndex(int textureIndex, int textureCount) =>
            Math.Max(0, Math.Min(textureIndex, Math.Max(0, textureCount - 1)));

        internal static GameDataFile ResolveTexture(GameDataIndex index, string map, string texture)
        {
            // Keep an enclosing client's textures ahead of similarly named assets in another client.
            string probe = "/" + map.Replace('\\', '/'); int maps = probe.IndexOf("/maps/", StringComparison.OrdinalIgnoreCase);
            if (maps >= 0 && index.TryResolve(probe.Substring(1, maps) + texture, out var local, out _)) return local;
            return index.TryResolve(texture, out var file, out _, true) ? file : null;
        }
        private static GameDataFile ResolveRequired(GameDataIndex index, string path)
        {
            if (!index.TryResolve(path, out var file, out var error)) throw new FileNotFoundException(error);
            return file;
        }
        private static string Join(string directory, string file) => string.IsNullOrEmpty(directory) ? file : directory + "/" + file;
        private static string Sanitize(string name)
        {
            if (string.IsNullOrEmpty(name)) return "sector";
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name;
        }
        private static void Progress(bool show, string text, float value)
        {
            if (show && EditorUtility.DisplayCancelableProgressBar("Import Angelica Terrain", text, value))
                throw new OperationCanceledException("Terrain import cancelled. Existing generated assets may have been updated; import again to finish.");
        }
        private static void EnsureFolder(string folder)
        {
            AngelicaAssetFolders.Ensure(folder);
        }
        private static T Save<T>(T value, string path) where T : Object
        {
            value.name = Path.GetFileNameWithoutExtension(path);
            var existing = GameDataAssetBatch.Load(path) as T;
            if (existing == null) { GameDataAssetBatch.Create(value, path); return value; }
            EditorUtility.CopySerialized(value, existing); EditorUtility.SetDirty(existing); Object.DestroyImmediate(value);
            return existing;
        }
    }
}
