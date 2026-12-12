using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SilverEcho.ForsakenWorld.Editor
{
    /// <summary>Rewrites BMD-based sector prefabs so each unique litmodel is one shared FBX.</summary>
    public static class MapSectorFbxRebuild
    {
        /// <summary>Sectors loaded, exported and released together. One sector keeps a crash from discarding a whole batch.</summary>
        internal const int SectorBatchSize = 1;

        internal sealed class Report
        {
            public int Sectors;
            public int Models;
            public int Instances;
            public int DeletedBmds;
            public bool Ready = true;
            public readonly List<string> Errors = new List<string>();
            public readonly List<string> KeptBmds = new List<string>();
        }

        public static void RebuildFromMenu()
        {
            var sectors = FindSectorPrefabs();
            if (sectors.Count == 0)
            {
                EditorUtility.DisplayDialog(
                    "Rebuild map sectors",
                    "No Sector_*.prefab prefabs were found in Sectors folders.",
                    "OK");
                return;
            }

            var folders = sectors.Select(path => Path.GetDirectoryName(path)?.Replace('\\', '/'))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            if (!EditorUtility.DisplayDialog(
                    "Rebuild map sectors",
                    "Found " + sectors.Count + " sector prefab(s) in:\n" + string.Join("\n", folders) +
                    "\n\nLitmodels will be saved as shared FBX files with the current pipeline Lit shader, " +
                    "one sector at a time. Each finished sector is written to disk immediately. " +
                    "Project-internal BMDs are deleted only if all models were saved and textures were linked. " +
                    "Original game files are not changed.",
                    "Rebuild",
                    "Cancel"))
                return;

            Report report;
            try
            {
                report = Rebuild(sectors, true);
            }
            catch (Exception exception) when (
                exception is IOException || exception is InvalidDataException || exception is InvalidOperationException ||
                exception is UnauthorizedAccessException)
            {
                EditorUtility.ClearProgressBar();
                EditorUtility.DisplayDialog("Rebuild map sectors", exception.Message, "OK");
                return;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }

            var message = "Sectors: " + report.Sectors +
                "\nModels: " + report.Models +
                "\nInstances: " + report.Instances +
                "\nDeleted BMDs: " + report.DeletedBmds;
            if (report.KeptBmds.Count != 0)
                message += "\nKept BMDs (still referenced): " + report.KeptBmds.Count;
            if (report.Errors.Count != 0)
                message += "\n\n" + string.Join("\n", report.Errors.Take(12));
            EditorUtility.DisplayDialog("Rebuild map sectors", message, "OK");
        }

        internal static List<string> FindSectorPrefabs()
        {
            var paths = new List<string>();
            foreach (var guid in AssetDatabase.FindAssets("t:Prefab", new[] { "Assets" }))
            {
                var path = AssetDatabase.GUIDToAssetPath(guid);
                var name = Path.GetFileNameWithoutExtension(path);
                var folder = Path.GetDirectoryName(path)?.Replace('\\', '/') ?? string.Empty;
                if (name.StartsWith("Sector_", StringComparison.Ordinal) &&
                    folder.EndsWith("/Sectors", StringComparison.OrdinalIgnoreCase))
                    paths.Add(path);
            }

            paths.Sort(StringComparer.OrdinalIgnoreCase);
            return paths;
        }

        internal static Report Rebuild(IReadOnlyList<string> sectorPrefabs, bool showProgress)
        {
            var report = new Report { Sectors = sectorPrefabs != null ? sectorPrefabs.Count : 0 };
            if (sectorPrefabs == null || sectorPrefabs.Count == 0)
                return report;

            var exports = new Dictionary<string, LitModelFbxExporter.ExportResult>(StringComparer.OrdinalIgnoreCase);
            var projectBmds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var meshKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rewritten = 0;
            var cancelled = false;
            for (var offset = 0; offset < sectorPrefabs.Count && !cancelled; offset += SectorBatchSize)
            {
                var count = Math.Min(SectorBatchSize, sectorPrefabs.Count - offset);
                var label = "Sectors " + (offset + 1) + "–" + (offset + count) + " of " + sectorPrefabs.Count;
                if (showProgress && EditorUtility.DisplayCancelableProgressBar(
                        "Rebuild map sectors", label, (float)offset / sectorPrefabs.Count))
                {
                    cancelled = true;
                    break;
                }

                var captured = new List<SectorCapture>(count);
                try
                {
                    for (var i = 0; i < count; i++)
                    {
                        var index = offset + i;
                        if (showProgress && EditorUtility.DisplayCancelableProgressBar(
                                "Rebuild map sectors", sectorPrefabs[index] + " (" + (index + 1) + "/" + sectorPrefabs.Count + ")",
                                (float)index / sectorPrefabs.Count))
                        {
                            cancelled = true;
                            break;
                        }

                        captured.Add(Capture(sectorPrefabs[index], meshKeys));
                    }

                    if (!cancelled)
                        rewritten += ExportAndRewrite(captured, exports, projectBmds, report);
                }
                finally
                {
                    ReleaseCapturedMeshes(captured);
                }

                // Drop the batch before the next one. A crash then keeps the sectors already written.
                AssetDatabase.SaveAssets();
                EditorUtility.UnloadUnusedAssetsImmediate();
                GC.Collect();
            }

            if (cancelled)
            {
                report.Ready = false;
                report.Errors.Add("Cancelled after " + rewritten + " sectors. Finished batches were saved; BMDs were not deleted.");
                return report;
            }

            if (!report.Ready)
            {
                report.Errors.Add("Written sectors: " + rewritten + " of " + report.Sectors +
                    ". Failed sectors and BMDs were not changed.");
                return report;
            }

            report.DeletedBmds = LitModelFbxExporter.DeleteUnreferencedProjectBmds(projectBmds);
            foreach (var path in projectBmds)
            {
                if (LitModelFbxExporter.IsDeletableProjectBmd(path))
                    report.KeptBmds.Add(path);
            }

            return report;
        }

        private static int ExportAndRewrite(
            List<SectorCapture> captured,
            Dictionary<string, LitModelFbxExporter.ExportResult> exports,
            HashSet<string> projectBmds,
            Report report)
        {
            foreach (var sector in captured)
            {
                foreach (var instance in sector.Instances)
                {
                    if (exports.ContainsKey(instance.ExportKey) || instance.Mesh == null)
                        continue;
                    var exported = LitModelFbxExporter.Export(
                        instance.FbxPath, instance.Name, instance.Mesh, instance.Slots);
                    exports[instance.ExportKey] = exported;
                    report.Models++;
                    if (!exported.Success || !exported.TexturesLinked)
                    {
                        report.Ready = false;
                        report.Errors.Add((string.IsNullOrEmpty(instance.BmdPath) ? instance.Name : instance.BmdPath) +
                            ": " + (string.IsNullOrEmpty(exported.Error) ? "FBX or textures are not ready." : exported.Error));
                    }
                }
            }

            ReleaseCapturedMeshes(captured);
            var rewritten = 0;
            foreach (var sector in captured)
            {
                if (sector.Instances.Count == 0)
                {
                    rewritten++;
                    continue;
                }

                if (!SectorExportsReady(sector, exports))
                {
                    report.Ready = false;
                    continue;
                }

                try
                {
                    Rewrite(sector, exports);
                }
                catch (Exception exception) when (
                    exception is IOException || exception is InvalidDataException || exception is InvalidOperationException ||
                    exception is UnauthorizedAccessException)
                {
                    report.Ready = false;
                    report.Errors.Add(sector.Path + ": " + exception.Message);
                    continue;
                }

                rewritten++;
                report.Instances += sector.Instances.Count;
                foreach (var instance in sector.Instances)
                {
                    if (LitModelFbxExporter.IsDeletableProjectBmd(instance.BmdPath))
                        projectBmds.Add(instance.BmdPath);
                }
            }

            return rewritten;
        }

        private static bool SectorExportsReady(
            SectorCapture sector, Dictionary<string, LitModelFbxExporter.ExportResult> exports)
        {
            foreach (var instance in sector.Instances)
            {
                if (!exports.TryGetValue(instance.ExportKey, out var exported) ||
                    !exported.Success || !exported.TexturesLinked || string.IsNullOrEmpty(exported.ModelPath))
                    return false;
            }

            return true;
        }

        private static SectorCapture Capture(string sectorPath, HashSet<string> meshKeys)
        {
            var capture = new SectorCapture { Path = sectorPath };
            var root = PrefabUtility.LoadPrefabContents(sectorPath);
            try
            {
                var mapFolder = Path.GetDirectoryName(Path.GetDirectoryName(sectorPath))?.Replace('\\', '/') ?? "Assets";
                foreach (var transform in root.GetComponentsInChildren<Transform>(true))
                {
                    var instance = transform.gameObject;
                    if (PrefabUtility.GetNearestPrefabInstanceRoot(instance) is GameObject nearest && nearest != instance)
                        continue;
                    if (!TryCaptureInstance(instance, mapFolder, out var captured))
                        continue;
                    // One mesh copy per litmodel. Later instances and later batches only need the FBX path.
                    if (!meshKeys.Add(captured.ExportKey) && captured.Mesh != null)
                    {
                        Object.DestroyImmediate(captured.Mesh);
                        captured.Mesh = null;
                    }

                    capture.Instances.Add(captured);
                }
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }

            return capture;
        }

        private static bool TryCaptureInstance(GameObject instance, string mapFolder, out InstanceCapture captured)
        {
            captured = null;
            var sourcePath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(instance);
            var filter = instance.GetComponent<MeshFilter>();
            var mesh = filter != null ? filter.sharedMesh : null;
            var meshPath = mesh != null ? AssetDatabase.GetAssetPath(mesh) : string.Empty;
            var lit = instance.GetComponent<LitModelInstance>();
            var dataPath = lit != null && lit.SourceData != null ? AssetDatabase.GetAssetPath(lit.SourceData) : string.Empty;
            var bmdPath = FirstBmd(sourcePath, meshPath, dataPath);
            var renderer = instance.GetComponent<MeshRenderer>();
            var angelica = renderer != null && renderer.sharedMaterials.Any(LitModelPipelineMaterial.UsesAngelicaLitModel);
            if (bmdPath == null && !angelica && lit == null)
                return false;
            if (mesh == null)
                return false;
            if (bmdPath == null && !angelica &&
                (sourcePath ?? string.Empty).EndsWith(".fbx", StringComparison.OrdinalIgnoreCase))
                return false;

            var sourceMaterials = renderer != null ? renderer.sharedMaterials : Array.Empty<Material>();
            var meshCopy = Object.Instantiate(mesh);
            meshCopy.name = mesh.name;
            captured = new InstanceCapture
            {
                Name = instance.name,
                SiblingIndex = instance.transform.GetSiblingIndex(),
                ParentPath = ParentPath(instance.transform),
                LocalPosition = instance.transform.localPosition,
                LocalRotation = instance.transform.localRotation,
                LocalScale = instance.transform.localScale,
                Mesh = meshCopy,
                BmdPath = bmdPath,
                Slots = SlotsFrom(instance.name, sourceMaterials),
                Lit = Snapshot(lit)
            };
            captured.ExportKey = mapFolder + "|" + (bmdPath ?? meshPath ?? instance.name);
            captured.FbxPath = LitModelFbxExporter.AssetPath(mapFolder, bmdPath ?? meshPath ?? instance.name + ".bmd");
            return captured.Slots.Length != 0 || sourceMaterials.Length == 0;
        }

        private static void Rewrite(SectorCapture sector, Dictionary<string, LitModelFbxExporter.ExportResult> exports)
        {
            var root = PrefabUtility.LoadPrefabContents(sector.Path);
            try
            {
                foreach (var instance in sector.Instances.OrderByDescending(item => item.SiblingIndex))
                {
                    var parent = FindPath(root.transform, instance.ParentPath);
                    if (parent == null)
                        throw new InvalidDataException(sector.Path + ": missing " + instance.ParentPath);
                    var current = parent.GetChild(instance.SiblingIndex).gameObject;
                    var model = AssetDatabase.LoadAssetAtPath<GameObject>(exports[instance.ExportKey].ModelPath);
                    if (model == null)
                        throw new IOException("Missing FBX " + exports[instance.ExportKey].ModelPath);
                    var copy = (GameObject)PrefabUtility.InstantiatePrefab(model, parent);
                    copy.name = instance.Name;
                    copy.transform.SetSiblingIndex(instance.SiblingIndex);
                    copy.transform.localPosition = instance.LocalPosition;
                    copy.transform.localRotation = instance.LocalRotation;
                    copy.transform.localScale = instance.LocalScale;
                    var lit = copy.GetComponent<LitModelInstance>() ?? copy.AddComponent<LitModelInstance>();
                    Apply(lit, instance.Lit);
                    var renderer = copy.GetComponent<MeshRenderer>();
                    if (renderer != null)
                    {
                        renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                        renderer.receiveShadows = false;
                    }

                    Object.DestroyImmediate(current);
                }

                PrefabUtility.SaveAsPrefabAsset(root, sector.Path, out bool saved);
                if (!saved)
                    throw new IOException("Could not save sector prefab: " + sector.Path);
            }
            finally
            {
                PrefabUtility.UnloadPrefabContents(root);
            }
        }

        private static void ReleaseCapturedMeshes(List<SectorCapture> captured)
        {
            foreach (var sector in captured)
            foreach (var instance in sector.Instances)
                if (instance.Mesh != null)
                    Object.DestroyImmediate(instance.Mesh);
        }

        private static LitModelFbxExporter.Slot[] SlotsFrom(string modelName, Material[] materials)
        {
            var slots = new LitModelFbxExporter.Slot[materials.Length];
            for (var i = 0; i < materials.Length; i++)
            {
                var material = materials[i];
                var texture = LitModelPipelineMaterial.Albedo(material);
                slots[i] = new LitModelFbxExporter.Slot
                {
                    Name = material != null ? material.name : modelName + "_" + i,
                    Texture = texture,
                    TextureName = texture != null ? texture.name : null,
                    TwoSided = LitModelPipelineMaterial.IsTwoSided(material)
                };
            }

            return slots;
        }

        private static string FirstBmd(params string[] paths)
        {
            foreach (var path in paths)
            {
                if (!string.IsNullOrEmpty(path) && path.EndsWith(".bmd", StringComparison.OrdinalIgnoreCase))
                    return path.Replace('\\', '/');
            }

            return null;
        }

        private static string ParentPath(Transform transform)
        {
            var names = new List<string>();
            var parent = transform.parent;
            while (parent != null && parent.parent != null)
            {
                names.Add(parent.name);
                parent = parent.parent;
            }

            names.Reverse();
            return string.Join("/", names);
        }

        private static Transform FindPath(Transform root, string path)
        {
            if (string.IsNullOrEmpty(path))
                return root.transform;
            var current = root;
            foreach (var part in path.Split('/'))
            {
                current = current.Find(part);
                if (current == null)
                    return null;
            }

            return current;
        }

        private static LitSnapshot Snapshot(LitModelInstance source)
        {
            if (source == null)
                return new LitSnapshot();
            return new LitSnapshot
            {
                HasComponent = true,
                OriginalBmdPath = source.OriginalBmdPath,
                OriginalEcwldIndex = source.OriginalEcwldIndex,
                OriginalPosition = source.OriginalPosition,
                OriginalRotationEuler = source.OriginalRotationEuler,
                OriginalScale = source.OriginalScale,
                HasBeenModified = source.HasBeenModified
            };
        }

        private static void Apply(LitModelInstance target, LitSnapshot snapshot)
        {
            target.SourceData = null;
            if (!snapshot.HasComponent)
                return;
            target.OriginalBmdPath = snapshot.OriginalBmdPath;
            target.OriginalEcwldIndex = snapshot.OriginalEcwldIndex;
            target.OriginalPosition = snapshot.OriginalPosition;
            target.OriginalRotationEuler = snapshot.OriginalRotationEuler;
            target.OriginalScale = snapshot.OriginalScale;
            target.HasBeenModified = snapshot.HasBeenModified;
        }

        private sealed class SectorCapture
        {
            public string Path;
            public readonly List<InstanceCapture> Instances = new List<InstanceCapture>();
        }

        private sealed class InstanceCapture
        {
            public string Name;
            public string ParentPath;
            public int SiblingIndex;
            public Vector3 LocalPosition;
            public Quaternion LocalRotation;
            public Vector3 LocalScale;
            public Mesh Mesh;
            public string BmdPath;
            public string ExportKey;
            public string FbxPath;
            public LitModelFbxExporter.Slot[] Slots;
            public LitSnapshot Lit;
        }

        private struct LitSnapshot
        {
            public bool HasComponent;
            public string OriginalBmdPath;
            public int OriginalEcwldIndex;
            public Vector3 OriginalPosition;
            public Vector3 OriginalRotationEuler;
            public Vector3 OriginalScale;
            public bool HasBeenModified;
        }
    }
}
