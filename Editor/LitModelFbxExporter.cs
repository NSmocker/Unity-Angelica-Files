using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEditor.Formats.Fbx.Exporter;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SilverEcho.ForsakenWorld.Editor
{
    /// <summary>
    /// One FBX per unique litmodel, shared by every sector instance. Materials are external
    /// pipeline-Lit assets remapped onto the importer so texture links survive reimport.
    /// </summary>
    internal static class LitModelFbxExporter
    {
        internal sealed class Slot
        {
            public string Name;
            public string TextureName;
            public Texture2D Texture;
            public bool TwoSided;
        }

        internal sealed class ExportResult
        {
            public bool Success;
            public bool TexturesLinked;
            public string ModelPath = string.Empty;
            public string FbxPath = string.Empty;
            public string Error = string.Empty;
        }

        internal static string AssetPath(string mapFolder, string relativePath)
        {
            var relative = (relativePath ?? "building").Replace('\\', '/').Trim('/');
            var file = Sanitize(Path.GetFileNameWithoutExtension(relative));
            var directory = SanitizeRelativeDirectory(Path.GetDirectoryName(relative));
            var folder = (mapFolder ?? string.Empty).Replace('\\', '/').TrimEnd('/') + "/LitModels";
            if (directory.Length != 0)
                folder += "/" + directory;
            return folder + "/" + file + ".fbx";
        }

        internal static ExportResult Export(string fbxAssetPath, string modelName, Mesh mesh, IReadOnlyList<Slot> slots)
        {
            var result = new ExportResult { FbxPath = (fbxAssetPath ?? string.Empty).Replace('\\', '/') };
            if (mesh == null)
            {
                result.Error = "Litmodel has no mesh.";
                return result;
            }

            if (LitModelPipelineMaterial.FindShader() == null)
            {
                result.Error = "Pipeline Lit shader is unavailable. Use a URP or HDRP project.";
                return result;
            }

            GameObject temp = null;
            var created = new List<Material>();
            try
            {
                var materials = BuildMaterials(modelName, slots, created);
                temp = new GameObject(string.IsNullOrEmpty(modelName) ? "LitModel" : modelName);
                temp.hideFlags = HideFlags.HideAndDontSave;
                temp.transform.SetLocalPositionAndRotation(Vector3.zero, Quaternion.identity);
                temp.transform.localScale = Vector3.one;
                temp.AddComponent<MeshFilter>().sharedMesh = mesh;
                var renderer = temp.AddComponent<MeshRenderer>();
                renderer.sharedMaterials = materials;
                renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                renderer.receiveShadows = false;

                AngelicaAssetFolders.Ensure(Path.GetDirectoryName(result.FbxPath));
                var saved = SaveMaterials(result.FbxPath, materials);
                renderer.sharedMaterials = saved;

                var absolute = AngelicaAssetFolders.AssetPathToAbsolute(result.FbxPath);
                if (File.Exists(absolute))
                    File.Delete(absolute);
                var options = new ExportModelOptions
                {
                    ExportFormat = ExportFormat.Binary,
                    ModelAnimIncludeOption = UnityEditor.Formats.Fbx.Exporter.Include.Model,
                    ObjectPosition = ObjectPosition.WorldAbsolute,
                    UseMayaCompatibleNames = false,
                    EmbedTextures = false,
                    PreserveImportSettings = true
                };
                if (string.IsNullOrEmpty(ModelExporter.ExportObject(absolute, temp, options)) || !File.Exists(absolute))
                {
                    result.Error = "FBX Exporter did not write " + result.FbxPath;
                    return result;
                }

                AssetDatabase.ImportAsset(result.FbxPath, ImportAssetOptions.ForceSynchronousImport | ImportAssetOptions.ForceUpdate);
                if (!LinkResolvedTextures(result.FbxPath, saved, slots, out var linkError))
                {
                    result.Error = linkError;
                    return result;
                }

                result.ModelPath = result.FbxPath;
                result.Success = true;
                result.TexturesLinked = ExpectedTexturesLinked(result.FbxPath, slots);
                if (!result.TexturesLinked)
                    result.Error = "Textures did not link on " + result.FbxPath;
                return result;
            }
            catch (Exception exception) when (
                exception is IOException || exception is InvalidDataException || exception is InvalidOperationException ||
                exception is UnauthorizedAccessException || exception is NotSupportedException)
            {
                result.Error = exception.Message;
                return result;
            }
            finally
            {
                if (temp != null)
                    Object.DestroyImmediate(temp);
                foreach (var material in created)
                    if (material != null && !EditorUtility.IsPersistent(material))
                        Object.DestroyImmediate(material);
            }
        }

        internal static bool IsDeletableProjectBmd(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath))
                return false;
            var normalized = assetPath.Replace('\\', '/');
            if (!normalized.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) ||
                !normalized.EndsWith(".bmd", StringComparison.OrdinalIgnoreCase) ||
                normalized.Contains(".."))
                return false;

            string absolute;
            try
            {
                absolute = Path.GetFullPath(AngelicaAssetFolders.AssetPathToAbsolute(normalized));
            }
            catch (Exception exception) when (exception is ArgumentException || exception is NotSupportedException || exception is PathTooLongException)
            {
                return false;
            }

            var assetsRoot = Path.GetFullPath(Application.dataPath);
            var prefix = assetsRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            return absolute.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && File.Exists(absolute);
        }

        internal static int DeleteUnreferencedProjectBmds(IEnumerable<string> assetPaths)
        {
            var deleted = 0;
            if (assetPaths == null)
                return deleted;
            foreach (var path in assetPaths.Where(IsDeletableProjectBmd).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (IsReferencedBySavedAsset(path))
                    continue;
                if (AssetDatabase.DeleteAsset(path))
                    deleted++;
            }

            return deleted;
        }

        private static bool ExpectedTexturesLinked(string fbxPath, IReadOnlyList<Slot> slots)
        {
            var root = AssetDatabase.LoadAssetAtPath<GameObject>(fbxPath);
            var materials = root != null ? root.GetComponent<MeshRenderer>()?.sharedMaterials : null;
            if (slots == null || slots.Count == 0)
                return true;
            if (materials == null || materials.Length < slots.Count)
                return false;
            for (var i = 0; i < slots.Count; i++)
            {
                if (string.IsNullOrEmpty(slots[i].TextureName))
                    continue;
                if (slots[i].Texture == null || LitModelPipelineMaterial.Albedo(materials[i]) != slots[i].Texture)
                    return false;
            }

            return true;
        }

        private static bool LinkResolvedTextures(string fbxPath, Material[] materials, IReadOnlyList<Slot> slots, out string error)
        {
            error = string.Empty;
            var importer = AssetImporter.GetAtPath(fbxPath) as ModelImporter;
            if (importer == null)
            {
                error = "FBX importer is missing for " + fbxPath;
                return false;
            }

            importer.materialImportMode = ModelImporterMaterialImportMode.ImportViaMaterialDescription;
            importer.materialLocation = ModelImporterMaterialLocation.External;
            importer.materialName = ModelImporterMaterialName.BasedOnMaterialName;
            importer.materialSearch = ModelImporterMaterialSearch.Local;
            foreach (var material in materials)
            {
                if (material == null)
                    continue;
                importer.AddRemap(new AssetImporter.SourceAssetIdentifier(typeof(Material), material.name), material);
            }

            importer.SaveAndReimport();
            if (ResolvedTexturesMatch(fbxPath, slots))
                return true;

            importer = AssetImporter.GetAtPath(fbxPath) as ModelImporter;
            var imported = AssetDatabase.LoadAssetAtPath<GameObject>(fbxPath);
            var renderer = imported != null ? imported.GetComponent<MeshRenderer>() : null;
            if (importer != null && renderer != null)
            {
                var importedMaterials = renderer.sharedMaterials;
                for (var i = 0; i < importedMaterials.Length && i < materials.Length; i++)
                {
                    var name = importedMaterials[i] != null ? importedMaterials[i].name : null;
                    if (string.IsNullOrEmpty(name) || materials[i] == null)
                        continue;
                    var identifier = name.EndsWith(" (Instance)", StringComparison.Ordinal)
                        ? name.Substring(0, name.Length - " (Instance)".Length) : name;
                    importer.AddRemap(new AssetImporter.SourceAssetIdentifier(typeof(Material), identifier), materials[i]);
                }

                importer.SearchAndRemapMaterials(ModelImporterMaterialName.BasedOnMaterialName, ModelImporterMaterialSearch.Local);
                importer.SaveAndReimport();
            }

            if (ResolvedTexturesMatch(fbxPath, slots))
                return true;

            error = "Pipeline Lit materials were not linked on " + fbxPath;
            return false;
        }

        private static bool ResolvedTexturesMatch(string fbxPath, IReadOnlyList<Slot> slots)
        {
            var root = AssetDatabase.LoadAssetAtPath<GameObject>(fbxPath);
            var renderer = root != null ? root.GetComponent<MeshRenderer>() : null;
            if (renderer == null)
                return false;
            var materials = renderer.sharedMaterials;
            if (slots == null || slots.Count == 0)
                return materials.Length == 0 || materials.All(material => material != null && !LitModelPipelineMaterial.UsesAngelicaLitModel(material));
            if (materials.Length < slots.Count)
                return false;

            for (var i = 0; i < slots.Count; i++)
            {
                var material = materials[i];
                if (material == null || LitModelPipelineMaterial.UsesAngelicaLitModel(material))
                    return false;
                if (slots[i].Texture != null && LitModelPipelineMaterial.Albedo(material) != slots[i].Texture)
                    return false;
            }

            return true;
        }

        private static Material[] BuildMaterials(string modelName, IReadOnlyList<Slot> slots, List<Material> created)
        {
            var count = slots != null ? slots.Count : 0;
            var materials = new Material[count];
            var shared = new Dictionary<string, Material>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < count; i++)
            {
                var slot = slots[i] ?? new Slot();
                var key = (slot.TextureName ?? string.Empty) + (slot.TwoSided ? "|2" : "|1");
                if (!shared.TryGetValue(key, out var material))
                {
                    var name = string.IsNullOrEmpty(slot.Name) ? modelName + "_" + i : slot.Name;
                    material = LitModelPipelineMaterial.Create(Sanitize(name), slot.TwoSided, slot.Texture);
                    created.Add(material);
                    shared.Add(key, material);
                }

                materials[i] = material;
            }

            return materials;
        }

        private static Material[] SaveMaterials(string fbxPath, Material[] materials)
        {
            var folder = Path.GetDirectoryName(fbxPath).Replace('\\', '/') + "/Materials";
            var saved = new Material[materials.Length];
            var written = new Dictionary<Material, Material>();
            for (var i = 0; i < materials.Length; i++)
            {
                if (materials[i] == null)
                    continue;
                if (written.TryGetValue(materials[i], out var existing))
                {
                    saved[i] = existing;
                    continue;
                }

                var path = folder + "/" + Sanitize(materials[i].name) + ".mat";
                AngelicaAssetFolders.Ensure(folder);
                var asset = AssetDatabase.LoadAssetAtPath<Material>(path);
                if (asset == null)
                {
                    AssetDatabase.CreateAsset(materials[i], path);
                    asset = materials[i];
                }
                else
                {
                    EditorUtility.CopySerialized(materials[i], asset);
                    EditorUtility.SetDirty(asset);
                }

                written.Add(materials[i], asset);
                saved[i] = asset;
            }

            return saved;
        }

        private static bool IsReferencedBySavedAsset(string bmdPath)
        {
            foreach (var path in AssetDatabase.GetAllAssetPaths())
            {
                if (path.Equals(bmdPath, StringComparison.OrdinalIgnoreCase) ||
                    !path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (!path.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase) &&
                    !path.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                    continue;
                foreach (var dependency in AssetDatabase.GetDependencies(path, false))
                {
                    if (dependency.Equals(bmdPath, StringComparison.OrdinalIgnoreCase))
                        return true;
                }
            }

            return false;
        }

        private static string SanitizeRelativeDirectory(string directory)
        {
            if (string.IsNullOrEmpty(directory))
                return string.Empty;
            var parts = directory.Replace('\\', '/').Split('/');
            var kept = new List<string>(parts.Length);
            foreach (var part in parts)
            {
                if (part.Length == 0 || part == "." || part == "..")
                    continue;
                kept.Add(Sanitize(part));
            }

            return string.Join("/", kept);
        }

        private static string Sanitize(string value)
        {
            if (string.IsNullOrEmpty(value))
                return "litmodel";
            foreach (var invalid in Path.GetInvalidFileNameChars())
                value = value.Replace(invalid, '_');
            return value.Replace('/', '_').Replace('\\', '_');
        }
    }
}
