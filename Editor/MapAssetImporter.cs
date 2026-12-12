using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using TMPro;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;
using SilverEcho.ForsakenWorld;

namespace SilverEcho.ForsakenWorld.Editor
{
    /// <summary>
    /// Imports a full Angelica map from .trn2 + sibling .ecwld/.ecbsd the same way as
    /// gfx_importer/angelica_terrain.gd build + angelica_world.gd / angelica_buildings.gd:
    /// terrain Prefab, buildings filtered by .ecbsd ornaments, water, lights, ECModels,
    /// sound placeholders, and GFX effects (GfxPlayer hierarchy when .gfx resolves; else WorldGfxPlaceholder).
    /// </summary>
    public static class MapAssetImporter
    {
        public const string ImportRoot = "Assets/ForsakenWorld/Imported/Maps";
        public const string WaterShaderName = "Forsaken World/Angelica Water";
        public const string HdrpWaterShaderName = AngelicaRenderPipeline.HdrpWater;
        public const string WaterNormalMap = "textures/water/waternormal/water_normal00.dds";

        public sealed class Result
        {
            public string PrefabPath = string.Empty;
            public string TerrainPrefabPath = string.Empty;
            public readonly List<string> SectorPrefabPaths = new List<string>();
            public string EnvironmentPrefabPath = string.Empty;
            public int TerrainAreas;
            public int Buildings;
            public int UnusedBuildings;
            public int Effects;
            public int Models;
            public int Trees;
            public int Sounds;
            public int GrassBlades;
            public int Water;
            public int SkippedOutsideSectors;
            public bool HasLight;
            public bool MissingWorldFile;
            public bool MissingBsdFile;
            public readonly List<string> BuildingPaths = new List<string>();
            public readonly List<string> Warnings = new List<string>();
            public bool LitModelsReady = true;
            public int DeletedProjectBmds;
        }

        /// <summary>
        /// Replaces grass in the sector prefabs. Used when only grass materials need
        /// to be rebuilt, without reimporting buildings.
        /// </summary>
        public static int RebuildGrass(
            GameDataFile trn2File,
            GameDataIndex index,
            GfxTextDecoder decoder,
            string prefabPath,
            string folder)
        {
            if (trn2File == null || index == null)
                throw new ArgumentNullException();
            var sectorFolder = folder + "/Sectors";
            if (!AssetDatabase.IsValidFolder(sectorFolder))
                throw new FileNotFoundException("Map sector folder is missing: " + sectorFolder);

            var result = new Result();
            var world = LoadWorld(trn2File, index, decoder, result);
            var terrain = new TerrainParser(decoder).Parse(
                File.ReadAllBytes(trn2File.FullPath), trn2File.RelativePath);
            var staging = new GameObject("GrassRebuild");
            try
            {
                var blades = PlaceGrass(
                    world, index, decoder, trn2File, staging, folder, result, false, null, terrain, null);
                foreach (var warning in result.Warnings)
                    Debug.LogWarning("A37_GRASS_WARN " + warning);
                var grass = staging.transform.Find("Grass");
                if (grass == null)
                    return 0;
                foreach (Transform group in grass)
                {
                    int sector;
                    if (!int.TryParse(group.name.StartsWith("Sector_") ? group.name.Substring(7) : "", out sector))
                        continue;
                    var path = sectorFolder + "/Sector_" + sector.ToString("D4") + ".prefab";
                    if (AssetDatabase.LoadAssetAtPath<GameObject>(path) == null)
                        continue;
                    var contents = PrefabUtility.LoadPrefabContents(path);
                    try
                    {
                        var existing = contents.transform.Find("Grass");
                        if (existing != null)
                            Object.DestroyImmediate(existing.gameObject);
                        var replacement = new GameObject("Grass");
                        replacement.transform.SetParent(contents.transform, false);
                        foreach (Transform chunk in group)
                        {
                            var copy = Object.Instantiate(chunk.gameObject, replacement.transform, false);
                            copy.name = chunk.name;
                        }
                        bool saved;
                        PrefabUtility.SaveAsPrefabAsset(contents, path, out saved);
                        if (!saved)
                            throw new IOException("Could not save sector prefab: " + path);
                    }
                    finally
                    {
                        PrefabUtility.UnloadPrefabContents(contents);
                    }
                }

                AssetDatabase.SaveAssets();
                return blades;
            }
            finally
            {
                Object.DestroyImmediate(staging);
            }
        }

        /// <summary>
        /// Scene-only parent. Sector and Environment prefabs stay separate assets.
        /// </summary>
        public static GameObject InstantiateLoadedMap(Result result, string mapName)
        {
            if (result == null)
                throw new ArgumentNullException(nameof(result));
            var parent = new GameObject(string.IsNullOrEmpty(mapName) ? "Map" : Sanitize(mapName));
            foreach (var path in result.SectorPrefabPaths)
            {
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(path);
                if (prefab == null)
                    continue;
                var instance = PrefabUtility.InstantiatePrefab(prefab) as GameObject;
                if (instance == null)
                    continue;
                instance.transform.SetParent(parent.transform, false);
            }

            if (!string.IsNullOrEmpty(result.EnvironmentPrefabPath))
            {
                var environment = AssetDatabase.LoadAssetAtPath<GameObject>(result.EnvironmentPrefabPath);
                if (environment != null)
                {
                    var instance = PrefabUtility.InstantiatePrefab(environment) as GameObject;
                    if (instance != null)
                        instance.transform.SetParent(parent.transform, false);
                }
            }

            return parent;
        }

        public static string GetOutputFolder(string relativePath)
        {
            string name = Path.GetFileNameWithoutExtension(relativePath);
            foreach (char c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            using (var sha = SHA256.Create())
            {
                var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(
                    relativePath.Replace('\\', '/').ToLowerInvariant()));
                return ImportRoot + "/" + name + "_" +
                    BitConverter.ToString(hash, 0, 6).Replace("-", "").ToLowerInvariant();
            }
        }

        public static Result Import(
            GameDataFile trn2File,
            GameDataIndex index,
            GfxTextDecoder decoder,
            bool showProgress = true,
            bool includeTerrain = true,
            MapImportOptions options = null)
        {
            using (new GameDataImportSession("Map " + trn2File?.RelativePath))
                return ImportCore(trn2File, index, decoder, showProgress, includeTerrain, options);
        }

        public static Result ImportWorld(GameDataFile trn2File, GameDataIndex index,
            GfxTextDecoder decoder, MapImportOptions options, bool showProgress = true)
        {
            using (new GameDataImportSession("World " + trn2File?.RelativePath))
                return ImportCore(trn2File, index, decoder, showProgress, includeTerrain: false,
                    options: options, worldOnly: true);
        }

        private static Result ImportCore(GameDataFile trn2File, GameDataIndex index,
            GfxTextDecoder decoder, bool showProgress, bool includeTerrain, MapImportOptions options,
            bool worldOnly = false)
        {
            if (trn2File == null || index == null)
                throw new ArgumentNullException();

            var result = new Result();
            // Reject an empty or invalid selection before any folder or asset is created.
            MapSectorFilter sectors = null;
            if (options != null && !options.ImportFullMap)
            {
                var terrainDocument = new TerrainParser(decoder).Parse(
                    File.ReadAllBytes(trn2File.FullPath), trn2File.RelativePath);
                sectors = MapSectorFilter.Create(terrainDocument, options.SelectedSectorIndices);
            }

            var mapName = trn2File.Name;
            var folder = GetOutputFolder(trn2File.RelativePath);
            if (worldOnly)
                folder += "/World";
            EnsureFolder(folder);
            GameObject root = null;
            try
            {
                Progress(showProgress, "Terrain", 0.05f);
                try
                {
                    if (includeTerrain)
                    {
                        var terrain = TerrainAssetImporter.Import(trn2File, index, decoder, showProgress: false,
                            selectedSectorIndices: options?.SelectedSectorIndices);
                        result.TerrainPrefabPath = terrain.PrefabPath;
                        result.TerrainAreas = terrain.Areas;
                        result.Warnings.AddRange(terrain.Warnings);
                    }
                }
                catch (Exception e) when (
                    e is IOException || e is InvalidDataException || e is InvalidOperationException ||
                    e is NotSupportedException || e is FileNotFoundException || e is OperationCanceledException)
                {
                    throw new InvalidDataException(
                        trn2File.RelativePath + ": terrain import failed (" + e.Message + ")", e);
                }

                root = new GameObject(Sanitize(mapName));
                var terrainPrefab = string.IsNullOrEmpty(result.TerrainPrefabPath) ? null :
                    AssetDatabase.LoadAssetAtPath<GameObject>(result.TerrainPrefabPath);
                if (terrainPrefab != null)
                {
                    var terrainInstance = PrefabUtility.InstantiatePrefab(terrainPrefab) as GameObject;
                    if (terrainInstance == null)
                        terrainInstance = new GameObject("Terrain");
                    terrainInstance.name = "Terrain";
                    terrainInstance.transform.SetParent(root.transform, false);
                }

                Progress(showProgress, "World (.ecwld/.ecbsd)", 0.35f);
                var world = LoadWorld(trn2File, index, decoder, result);

                // Add source tracking for round-trip editing
                var sourceInfo = root.AddComponent<MapSourceInfo>();
                sourceInfo.Trn2FullPath = trn2File.FullPath;
                sourceInfo.EcwldFullPath = world.EcwldFullPath ?? "";
                sourceInfo.EcbsdFullPath = world.EcbsdFullPath ?? "";
                sourceInfo.ImportDate = System.DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");

                Progress(showProgress, "Buildings", 0.5f);
                var litModels = new LitModelBatch();
                if (includeTerrain || worldOnly)
                {
                    PlaceBuildings(trn2File, index, decoder, root, world, result, showProgress, sectors, folder, litModels);
                    result.LitModelsReady = litModels.Ready;
                }

                if (world.Document != null)
                {
                    Progress(showProgress, "Water / light / objects", 0.7f);
                    result.Water = PlaceWater(world, index, root, folder, result, sectors);
                    result.HasLight = PlaceLight(world, root);
                    var objects = new GameObject("Objects");
                    objects.transform.SetParent(root.transform, false);
                    objects.AddComponent<WorldObjectsController>();
                    var effects = Group(objects, "Effects");
                    var models = Group(objects, "Models");
                    var trees = Group(objects, "Trees");
                    var sounds = Group(objects, "Sounds");
                    result.Effects = PlaceEffects(world.Document.Effects, effects, index, decoder, result, sectors);
                    result.Models = PlaceModels(world.Document.Models, models, index, decoder, result, showProgress, sectors);
                    result.Trees = PlaceTrees(world.Document.Trees, world.Document.TreeTypes, trees, result, sectors);
                    result.Sounds = PlaceSounds(world.Document.Sounds, sounds, index, folder, result, sectors);
                    Progress(showProgress, "Grass", 0.9f);
                    var grassTerrain = sectors?.Terrain;
                    if (grassTerrain == null && (includeTerrain || worldOnly))
                        grassTerrain = new TerrainParser(decoder).Parse(
                            File.ReadAllBytes(trn2File.FullPath), trn2File.RelativePath);
                    result.GrassBlades = PlaceGrass(
                        world, index, decoder, trn2File, root, folder, result, showProgress, sectors,
                        grassTerrain, options?.SelectedSectorIndices);
                }

                if (sectors != null && result.SkippedOutsideSectors > 0)
                    result.Warnings.Add("Skipped " + result.SkippedOutsideSectors +
                        " world objects outside the selected sectors. Existing assets outside the selection were left in place.");

                Progress(showProgress, "Saving sector Prefabs", 0.95f);
                var combinedPath = folder + "/" + Sanitize(mapName) + ".prefab";
                if (!worldOnly && AssetDatabase.LoadAssetAtPath<GameObject>(combinedPath) != null)
                    AssetDatabase.DeleteAsset(combinedPath);
                result.PrefabPath = string.Empty;
                using (new GameDataAssetBatch())
                using (new GameDataPrefabAssets(root, folder + "/Effects"))
                {
                    if (!includeTerrain && !worldOnly)
                        result.Warnings.Add("Map sectors were not written because terrain was not imported.");
                    else
                    {
                        var terrainDocument = sectors?.Terrain ?? new TerrainParser(decoder).Parse(
                            File.ReadAllBytes(trn2File.FullPath), trn2File.RelativePath);
                        result.SectorPrefabPaths.AddRange(MapSectorPrefabExporter.Export(root, terrainDocument,
                            folder, options?.SelectedSectorIndices, showProgress, out result.EnvironmentPrefabPath,
                            includeTerrain));
                    }
                }
                GameDataImportSession.SaveAssets();
                if (includeTerrain && litModels.Ready)
                    result.DeletedProjectBmds = LitModelFbxExporter.DeleteUnreferencedProjectBmds(litModels.ProjectBmds);
                return result;
            }
            finally
            {
                if (root != null)
                    Object.DestroyImmediate(root);
                if (showProgress)
                    EditorUtility.ClearProgressBar();
            }
        }

        private sealed class WorldBundle
        {
            public EcwldDocument Document;
            public EcbsdDocument Bsd;
            public string EcwldRelativePath = string.Empty;
            public string EcbsdRelativePath = string.Empty;
            public string EcbsdDirectory = string.Empty;

            // For round-trip export
            public string EcwldFullPath = string.Empty;
            public string EcbsdFullPath = string.Empty;
        }

        private static WorldBundle LoadWorld(
            GameDataFile trn2File,
            GameDataIndex index,
            GfxTextDecoder decoder,
            Result result)
        {
            var bundle = new WorldBundle();
            var relativeDir = (Path.GetDirectoryName(trn2File.RelativePath) ?? "").Replace('\\', '/');
            var mapName = trn2File.Name;
            var wldRel = string.IsNullOrEmpty(relativeDir) ? mapName + ".ecwld" : relativeDir + "/" + mapName + ".ecwld";
            if (!index.TryResolve(wldRel, out var wldFile, out _) &&
                !TryResolveBeside(trn2File, mapName + ".ecwld", out wldFile))
            {
                result.MissingWorldFile = true;
                result.Warnings.Add(mapName + ".ecwld not found next to terrain; importing terrain + all litmodel buildings.");
                return bundle;
            }

            bundle.EcwldRelativePath = wldFile.RelativePath;
            try
            {
                bundle.Document = new EcwldParser(decoder).Parse(
                    File.ReadAllBytes(wldFile.FullPath), wldFile.RelativePath);
            }
            catch (InvalidDataException e)
            {
                result.Warnings.Add(e.Message);
                result.MissingWorldFile = true;
                return bundle;
            }

            var bsdRel = string.IsNullOrEmpty(relativeDir) ? mapName + ".ecbsd" : relativeDir + "/" + mapName + ".ecbsd";
            GameDataFile bsdFile;
            if (!index.TryResolve(bsdRel, out bsdFile, out _) &&
                !TryResolveBeside(trn2File, mapName + ".ecbsd", out bsdFile))
            {
                result.MissingBsdFile = true;
                result.Warnings.Add(mapName + ".ecbsd is missing or is not a block file: water is missing, all buildings in the folder");
                return bundle;
            }

            bundle.EcbsdRelativePath = bsdFile.RelativePath;
            bundle.EcbsdDirectory = Path.GetDirectoryName(bsdFile.FullPath) ?? string.Empty;
            byte[] bsdBytes;
            try { bsdBytes = File.ReadAllBytes(bsdFile.FullPath); }
            catch (IOException e)
            {
                result.Warnings.Add(e.Message);
                result.MissingBsdFile = true;
                return bundle;
            }

            Func<string, byte[]> loadBs = name =>
            {
                var resolved = ResolveBesidePath(bundle.EcbsdDirectory, name);
                if (resolved == null)
                {
                    // Also try index by relative path next to ecbsd.
                    var rel = (Path.GetDirectoryName(bsdFile.RelativePath) ?? "").Replace('\\', '/');
                    var candidate = string.IsNullOrEmpty(rel) ? name.Replace('\\', '/') : rel + "/" + name.Replace('\\', '/');
                    if (index.TryResolve(candidate, out var f, out _) ||
                        index.TryResolve(name.Replace('\\', '/'), out f, out _, true))
                        return File.ReadAllBytes(f.FullPath);
                    throw new FileNotFoundException(name + " not found, water is missing");
                }

                return File.ReadAllBytes(resolved);
            };

            bundle.Bsd = new EcbsdParser(decoder).Parse(
                bsdBytes,
                bsdFile.RelativePath,
                bundle.Document.OrnamentRefs,
                bundle.Document.BoxRefs,
                bundle.Document.WaterRefs,
                loadBs,
                bundle.Document.GrassRefs);
            result.Warnings.AddRange(bundle.Bsd.Warnings);
            if (bundle.Bsd.Ornaments.Count == 0 && bundle.Document.OrnamentRefs.Count > 0 &&
                (bsdBytes.Length < EcbsdParser.BsdHeaderEnd))
                result.MissingBsdFile = true;
            return bundle;
        }

        internal sealed class BuildingSource
        {
            internal string RelativePath;
            internal GameDataFile ExternalFile;
            internal string ProjectPath;
        }

        internal static List<BuildingSource> FindBuildingSources(string mapName, GameDataIndex index,
            List<string> only, out int unused)
        {
            var comparer = StringComparer.OrdinalIgnoreCase;
            var prefix = "litmodels/" + mapName + "/";
            var files = index.Files.Where(f => f.Extension == "bmd" &&
                f.RelativePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
            if (files.Count == 0)
                files = index.Files.Where(f => f.Extension == "bmd" &&
                    f.RelativePath.IndexOf("/" + prefix, StringComparison.OrdinalIgnoreCase) >= 0).ToList();

            var originals = new Dictionary<string, GameDataFile>(comparer);
            foreach (var file in files)
                originals.TryAdd(BuildingRelativePath(file.RelativePath, prefix), file);

            var project = AssetDatabase.GetAllAssetPaths()
                .Where(path => path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase) &&
                    path.EndsWith(".bmd", StringComparison.OrdinalIgnoreCase))
                .Select(path => (Path: path, Relative: BuildingRelativePath(path, prefix)))
                .Where(asset => asset.Relative != null)
                .OrderBy(asset => asset.Path.Count(c => c == '/'))
                .ThenBy(asset => asset.Path, comparer)
                .ToLookup(asset => asset.Relative, asset => asset.Path, comparer);

            var filter = only == null ? null :
                new HashSet<string>(only.Select(p => p.Replace('\\', '/').TrimStart('/')), comparer);
            var sources = new List<BuildingSource>();
            unused = 0;
            foreach (var relative in originals.Keys.Union(project.Select(group => group.Key), comparer))
            {
                if (filter != null && !filter.Contains(relative) && !filter.Contains(Path.GetFileName(relative)))
                {
                    unused++;
                    continue;
                }

                originals.TryGetValue(relative, out var file);
                var projectPath = project[relative].FirstOrDefault(IsImportedBuilding);
                if (projectPath == null && file != null)
                {
                    var nativePath = BuildingAssetImporter.GetNativeAssetPath(file.RelativePath);
                    if (IsImportedBuilding(nativePath))
                        projectPath = nativePath;
                }
                if (projectPath != null || file != null)
                    sources.Add(new BuildingSource { RelativePath = relative, ExternalFile = file, ProjectPath = projectPath });
            }
            return sources;
        }

        private static bool IsImportedBuilding(string path) =>
            AssetDatabase.GetMainAssetTypeAtPath(path) == typeof(GameObject);

        private static string BuildingRelativePath(string path, string prefix)
        {
            if (path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return path.Substring(prefix.Length);
            var index = path.LastIndexOf("/" + prefix, StringComparison.OrdinalIgnoreCase);
            return index < 0 ? null : path.Substring(index + prefix.Length + 1);
        }

        private sealed class LitModelBatch
        {
            internal bool Ready = true;
            internal readonly List<string> ProjectBmds = new List<string>();
        }

        private static void PlaceBuildings(
            GameDataFile trn2File,
            GameDataIndex index,
            GfxTextDecoder decoder,
            GameObject root,
            WorldBundle world,
            Result result,
            bool showProgress,
            MapSectorFilter sectors,
            string folder,
            LitModelBatch litModels)
        {
            var mapName = trn2File.Name;
            List<string> only = null;
            if (world.Bsd != null && !result.MissingBsdFile && world.Document != null)
                only = EcbsdParser.BuildingFiles(world.Bsd);

            var sources = FindBuildingSources(mapName, index, only, out var unused);
            result.UnusedBuildings = unused;

            var buildingsRoot = new GameObject("Buildings");
            buildingsRoot.transform.SetParent(root.transform, false);
            var groups = new Dictionary<string, Transform>(StringComparer.OrdinalIgnoreCase);
            var parser = new BmdParser(decoder);

            // Keep only a bounded source snapshot alive. The same parsed documents drive
            // selection, texture prefetch and mesh assembly; no BMD is read a second time.
            const int buildingBatchSize = 32;
            for (var offset = 0; offset < sources.Count; offset += buildingBatchSize)
            {
                var prepared = new List<PreparedBuilding>(buildingBatchSize);
                var end = Math.Min(offset + buildingBatchSize, sources.Count);
                for (var i = offset; i < end; i++)
                {
                    var source = sources[i];
                    var file = source.ExternalFile;
                    // Cancellation stays available even while rejecting many off-sector BMDs.
                    Progress(showProgress, "Reading building " + source.RelativePath, 0.5f);
                    var projectModel = source.ProjectPath != null
                        ? AssetDatabase.LoadAssetAtPath<GameObject>(source.ProjectPath) : null;
                    var projectData = projectModel != null ? projectModel.GetComponent<LitModelInstance>()?.SourceData : null;
                    try
                    {
                        if (projectData == null && file == null)
                            throw new InvalidDataException("Unity could not load the project BMD.");
                        var parsed = projectData == null ? parser.Parse(File.ReadAllBytes(file.FullPath), file.RelativePath) :
                            sectors != null ? projectData.ReadDocument(decoder) : null;
                        if (sectors != null && !sectors.Intersects(MapSectorFilter.BuildingBounds(parsed)))
                        {
                            result.SkippedOutsideSectors++;
                            continue;
                        }
                        if (projectData != null && projectData.CollideOnly)
                            continue;
                        if (projectData != null && projectModel.GetComponent<MeshFilter>()?.sharedMesh == null)
                            throw new InvalidDataException(source.ProjectPath + ": building has no drawable surfaces.");
                        prepared.Add(projectData != null
                            ? new PreparedBuilding(source, projectModel, null)
                            : new PreparedBuilding(source, null, parsed));
                    }
                    catch (Exception e) when (
                        e is IOException || e is InvalidDataException || e is InvalidOperationException ||
                        e is NotSupportedException || e is FileNotFoundException)
                    {
                        result.Warnings.Add((projectData != null ? source.ProjectPath : file?.RelativePath ?? source.ProjectPath) +
                            ": " + e.Message);
                    }
                }

                PrefetchBuildingTextures(prepared, index, showProgress);
                foreach (var building in prepared)
                {
                    var source = building.Source;
                    var file = source.ExternalFile;
                    Progress(showProgress, "Building " + source.RelativePath, 0.5f);
                    var displayName = building.ProjectModel != null ? building.ProjectModel.name :
                        file != null ? file.DisplayName : source.RelativePath;
                    var exported = ExportSectorLitModel(building, index, decoder, folder, result.Warnings);
                    if (!exported.Success)
                    {
                        litModels.Ready = false;
                        result.Warnings.Add(source.RelativePath + ": " +
                            (string.IsNullOrEmpty(exported.Error) ? "FBX export failed." : exported.Error));
                        continue;
                    }

                    if (!exported.TexturesLinked)
                    {
                        litModels.Ready = false;
                        result.Warnings.Add(source.RelativePath + ": " +
                            (string.IsNullOrEmpty(exported.Error) ? "Textures did not link." : exported.Error));
                    }

                    if (LitModelFbxExporter.IsDeletableProjectBmd(source.ProjectPath))
                        litModels.ProjectBmds.Add(source.ProjectPath);
                    var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(exported.ModelPath);
                    var instance = prefab != null ? PrefabUtility.InstantiatePrefab(prefab) as GameObject : null;
                    if (instance == null)
                    {
                        litModels.Ready = false;
                        result.Warnings.Add(source.RelativePath + ": could not instantiate the building.");
                        continue;
                    }

                    var groupName = Path.GetDirectoryName(source.RelativePath)?.Replace('\\', '/') ?? "";
                    if (string.IsNullOrEmpty(groupName))
                        groupName = "Main";
                    Transform group;
                    if (!groups.TryGetValue(groupName, out group))
                    {
                        var go = new GameObject(Sanitize(groupName.Replace('/', '_')));
                        go.transform.SetParent(buildingsRoot.transform, false);
                        group = go.transform;
                        groups[groupName] = group;
                    }

                    instance.name = Sanitize(displayName);
                    instance.transform.SetParent(group, false);
                    ApplyLitModelPose(instance, building);
                    var renderer = instance.GetComponent<MeshRenderer>();
                    if (renderer != null)
                    {
                        renderer.shadowCastingMode = ShadowCastingMode.Off;
                        renderer.receiveShadows = false;
                    }

                    var litInstance = instance.GetComponent<LitModelInstance>() ?? instance.AddComponent<LitModelInstance>();
                    var existing = building.ProjectModel != null ? building.ProjectModel.GetComponent<LitModelInstance>() : null;
                    litInstance.SourceData = null;
                    litInstance.OriginalBmdPath = existing != null && !string.IsNullOrEmpty(existing.OriginalBmdPath)
                        ? existing.OriginalBmdPath
                        : file != null ? file.RelativePath : source.RelativePath;
                    litInstance.OriginalEcwldIndex = existing != null ? existing.OriginalEcwldIndex : -1;
                    litInstance.RecordOriginalTransform();

                    result.Buildings++;
                    result.BuildingPaths.Add(AssetDatabase.GetAssetPath(prefab));
                }
            }

            if (buildingsRoot.transform.childCount == 0)
                Object.DestroyImmediate(buildingsRoot);
        }

        private static LitModelFbxExporter.ExportResult ExportSectorLitModel(
            PreparedBuilding building, GameDataIndex index, GfxTextDecoder decoder, string folder, List<string> warnings)
        {
            var relative = building.Source.RelativePath;
            var fbxPath = LitModelFbxExporter.AssetPath(folder, relative);
            Mesh mesh = null;
            var ownsMesh = false;
            try
            {
                LitModelFbxExporter.Slot[] slots;
                if (building.ProjectModel != null)
                {
                    mesh = building.ProjectModel.GetComponent<MeshFilter>()?.sharedMesh;
                    if (mesh == null)
                        return FailedExport(relative + ": building has no drawable surfaces.");
                    var materials = building.ProjectModel.GetComponent<MeshRenderer>()?.sharedMaterials ?? Array.Empty<Material>();
                    var expected = TextureNames(building.ProjectModel.GetComponent<LitModelInstance>()?.SourceData, decoder);
                    slots = new LitModelFbxExporter.Slot[Math.Max(materials.Length, expected.Count)];
                    for (var i = 0; i < slots.Length; i++)
                    {
                        var material = i < materials.Length ? materials[i] : null;
                        var texture = LitModelPipelineMaterial.Albedo(material);
                        var textureName = i < expected.Count ? expected[i] : texture != null ? texture.name : null;
                        if (texture == null && !string.IsNullOrEmpty(textureName))
                            texture = ResolveBuildingTexture(index, textureName, warnings);
                        slots[i] = new LitModelFbxExporter.Slot
                        {
                            Name = material != null ? material.name : "lit_" + i,
                            Texture = texture,
                            TextureName = textureName,
                            TwoSided = LitModelPipelineMaterial.IsTwoSided(material)
                        };
                    }
                }
                else
                {
                    var assembled = BmdMeshAssembler.Assemble(building.Document);
                    if (assembled.Surfaces.Length == 0)
                        return FailedExport(relative + ": building has no drawable surfaces.");
                    mesh = BuildingAssetImporter.BuildMesh(assembled, Sanitize(Path.GetFileNameWithoutExtension(relative)));
                    ownsMesh = true;
                    slots = new LitModelFbxExporter.Slot[assembled.Surfaces.Length];
                    for (var i = 0; i < assembled.Surfaces.Length; i++)
                    {
                        var surface = assembled.Surfaces[i];
                        slots[i] = new LitModelFbxExporter.Slot
                        {
                            Name = string.IsNullOrEmpty(surface.TextureName)
                                ? surface.Name : Path.GetFileNameWithoutExtension(surface.TextureName),
                            TextureName = surface.TextureName,
                            Texture = ResolveBuildingTexture(index, surface.TextureName, warnings),
                            TwoSided = surface.TwoSided
                        };
                    }
                }

                return LitModelFbxExporter.Export(
                    fbxPath, Sanitize(Path.GetFileNameWithoutExtension(relative)), mesh, slots);
            }
            catch (Exception exception) when (
                exception is IOException || exception is InvalidDataException || exception is InvalidOperationException ||
                exception is NotSupportedException || exception is FileNotFoundException)
            {
                return FailedExport(exception.Message);
            }
            finally
            {
                if (ownsMesh && mesh != null)
                    Object.DestroyImmediate(mesh);
            }
        }

        private static LitModelFbxExporter.ExportResult FailedExport(string error)
        {
            return new LitModelFbxExporter.ExportResult { Error = error };
        }

        private static List<string> TextureNames(BmdAsset data, GfxTextDecoder decoder)
        {
            var names = new List<string>();
            if (data == null)
                return names;
            var document = data.ReadDocument(decoder);
            if (document?.Meshes == null)
                return names;
            foreach (var mesh in document.Meshes)
                names.Add(mesh != null ? mesh.Texture : null);
            return names;
        }

        private static Texture2D ResolveBuildingTexture(GameDataIndex index, string textureName, List<string> warnings)
        {
            if (string.IsNullOrEmpty(textureName) || index == null)
                return null;
            if (!BuildingAssetImporter.TryResolveBuildingTexture(index, textureName, out var textureFile, out var error, true))
            {
                warnings.Add("Building texture " + textureName + " not found" +
                    (string.IsNullOrEmpty(error) ? string.Empty : " (" + error + ")"));
                return null;
            }

            var imported = AssembledTextureImporter.ImportOrUpdate(textureFile.FullPath, textureFile.RelativePath);
            if (imported.Texture == null && !string.IsNullOrEmpty(imported.Error))
                warnings.Add(imported.Error);
            return imported.Texture;
        }

        private static void ApplyLitModelPose(GameObject instance, PreparedBuilding building)
        {
            if (building.ProjectModel != null)
            {
                var source = building.ProjectModel.transform;
                instance.transform.localPosition = source.localPosition;
                instance.transform.localRotation = source.localRotation;
                instance.transform.localScale = source.localScale;
                return;
            }

            var assembled = BmdMeshAssembler.Assemble(building.Document);
            var position = assembled.LocalPosition;
            var rotation = assembled.LocalRotation;
            var scale = assembled.LocalScale;
            instance.transform.SetLocalPositionAndRotation(
                new Vector3(position[0], position[1], position[2]),
                new Quaternion(rotation[0], rotation[1], rotation[2], rotation[3]));
            instance.transform.localScale = new Vector3(scale[0], scale[1], scale[2]);
        }

        private sealed class PreparedBuilding
        {
            internal readonly BuildingSource Source;
            internal readonly GameObject ProjectModel;
            internal readonly BmdDocument Document;

            internal PreparedBuilding(BuildingSource source, GameObject projectModel, BmdDocument document)
            {
                Source = source;
                ProjectModel = projectModel;
                Document = document;
            }
        }

        private static void PrefetchBuildingTextures(
            List<PreparedBuilding> buildings, GameDataIndex index, bool showProgress)
        {
            var pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var building in buildings)
            {
                if (building.ProjectModel != null)
                    continue;
                var parsed = building.Document;
                if (parsed.CollideOnly || parsed.Meshes == null)
                    continue;
                try
                {
                    foreach (var mesh in parsed.Meshes)
                    {
                        if (mesh == null || string.IsNullOrEmpty(mesh.Texture))
                            continue;
                        if (BuildingAssetImporter.TryResolveBuildingTexture(index, mesh.Texture, out var texture, out _, true))
                            AssembledTextureImporter.StageNativeCopy(
                                texture.FullPath, texture.RelativePath, false, pending);
                    }
                }
                catch (Exception e) when (
                    e is IOException || e is InvalidDataException || e is InvalidOperationException ||
                    e is NotSupportedException || e is FileNotFoundException)
                {
                    // The individual building importer reports dependency failures.
                }
            }

            GameDataNativeImportBatch.Import(
                pending, showProgress ? "Importing building textures" : null);
        }

        private static void PrefetchSounds(
            IList<EcwldSound> sounds, GameDataIndex index, MapSectorFilter sectors)
        {
            var pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var sound in sounds)
            {
                if (sectors != null && !sectors.IntersectsCircle(
                        sound.Pos != null && sound.Pos.Length > 0 ? sound.Pos[0] : 0f,
                        sound.Pos != null && sound.Pos.Length > 2 ? sound.Pos[2] : 0f,
                        sound.MaxDistance))
                    continue;
                var rel = ("sfx/" + sound.Path).Replace('\\', '/');
                if (!index.TryResolve(rel, out var file, out _) &&
                    !index.TryResolve(rel, out file, out _, true))
                    continue;
                if (!string.Equals(Path.GetExtension(file.FullPath), ".wav", StringComparison.OrdinalIgnoreCase))
                    continue;
                AssembledAudioImporter.StageNativeCopy(file.FullPath, file.RelativePath, false, pending);
            }

            GameDataNativeImportBatch.Import(pending);
        }

        private static void PrefetchGrassTextures(
            List<EcbsdGrassArea> areas,
            WorldBundle world,
            GameDataIndex index,
            GfxTextDecoder decoder)
        {
            var pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var area in areas)
            {
                if (area.TypeId >= (uint)world.Document.GrassTypes.Count)
                    continue;
                var type = world.Document.GrassTypes[(int)area.TypeId];
                if (!GrassFileResolver.TryResolveModel(index, type.ModelPath, out var mox, out _))
                    continue;
                GrassTemplate template;
                try { template = new MoxGrassParser(decoder).ParseFile(mox.FullPath); }
                catch (Exception e) when (
                    e is IOException || e is InvalidDataException || e is UnauthorizedAccessException)
                {
                    continue;
                }

                if (template == null || string.IsNullOrEmpty(template.TextureName))
                    continue;
                if (GrassFileResolver.TryResolveTexture(
                        index, mox.RelativePath, template.TextureName, out var texture, out _))
                    AssembledTextureImporter.StageNativeCopy(
                        texture.FullPath, texture.RelativePath, false, pending);
            }

            GameDataNativeImportBatch.Import(pending);
        }

        private static int PlaceWater(
            WorldBundle world, GameDataIndex index, GameObject root, string folder, Result result,
            MapSectorFilter sectors)
        {
            if (world.Bsd == null || world.Bsd.WaterAreas.Count == 0)
                return 0;
            var areas = new List<WorldWaterArea>();
            foreach (var area in world.Bsd.WaterAreas)
            {
                if (sectors != null && !sectors.Intersects(MapSectorFilter.WaterBounds(area)))
                {
                    result.SkippedOutsideSectors++;
                    continue;
                }

                areas.Add(area);
            }

            if (areas.Count == 0)
                return 0;

            var shader = AngelicaRenderPipeline.Find(HdrpWaterShaderName, WaterShaderName);
            if (shader == null || !shader.isSupported)
            {
                result.Warnings.Add("Angelica Water shader unavailable; water meshes still imported unshaded.");
            }

            EnsureFolder(folder + "/water");
            var waterRoot = new GameObject("Water");
            waterRoot.transform.SetParent(root.transform, false);
            Material sharedMat = null;
            if (shader != null)
            {
                sharedMat = new Material(shader) { name = "Water" };
                sharedMat.SetFloat("_Brightness", BuildingAssetImporter.DefaultBrightness);
                // Normal map optional.
                if (index.TryResolve(WaterNormalMap, out var nm, out _, true))
                {
                    try
                    {
                        var pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        AssembledTextureImporter.StageNativeCopy(nm.FullPath, nm.RelativePath, false, pending);
                        GameDataNativeImportBatch.Import(pending);
                        var texResult = AssembledTextureImporter.ImportOrUpdate(nm.FullPath, nm.RelativePath);
                        if (texResult.Texture != null)
                            sharedMat.SetTexture("_NormalMap", texResult.Texture);
                        else if (!string.IsNullOrEmpty(texResult.Error))
                            result.Warnings.Add("Water normal map: " + texResult.Error);
                    }
                    catch (Exception e) when (
                        e is IOException || e is InvalidOperationException || e is NotSupportedException)
                    {
                        result.Warnings.Add("Water normal map: " + e.Message);
                    }
                }
                else
                    result.Warnings.Add("Water normal map " + WaterNormalMap + " is not in the game data");
            }

            var count = 0;
            using (new GameDataAssetBatch())
            {
                if (sharedMat != null)
                    sharedMat = Save(sharedMat, folder + "/water/Water.mat");
                foreach (var area in areas)
                {
                    var meshData = WorldWaterAssembler.Build(area);
                    if (meshData == null)
                        continue;
                    var mesh = new Mesh
                    {
                        name = "water_" + count + "_" + area.Id,
                        indexFormat = meshData.Positions.Length / 3 > 65535
                            ? IndexFormat.UInt32
                            : IndexFormat.UInt16
                    };
                    var verts = new Vector3[meshData.Positions.Length / 3];
                    var norms = new Vector3[verts.Length];
                    for (var i = 0; i < verts.Length; i++)
                    {
                        verts[i] = new Vector3(
                            meshData.Positions[i * 3],
                            meshData.Positions[i * 3 + 1],
                            meshData.Positions[i * 3 + 2]);
                        norms[i] = new Vector3(
                            meshData.Normals[i * 3],
                            meshData.Normals[i * 3 + 1],
                            meshData.Normals[i * 3 + 2]);
                    }

                    mesh.vertices = verts;
                    mesh.normals = norms;
                    mesh.triangles = meshData.Indices;
                    mesh.RecalculateBounds();
                    mesh = Save(mesh, folder + "/water/" + mesh.name + ".asset");

                    var go = new GameObject(mesh.name);
                    go.transform.SetParent(waterRoot.transform, false);
                    go.AddComponent<MeshFilter>().sharedMesh = mesh;
                    var renderer = go.AddComponent<MeshRenderer>();
                    if (sharedMat != null)
                        renderer.sharedMaterial = sharedMat;
                    renderer.shadowCastingMode = ShadowCastingMode.Off;
                    renderer.receiveShadows = false;
                    count++;
                }
            }

            return count;
        }

        private static bool PlaceLight(WorldBundle world, GameObject root)
        {
            if (world.Bsd == null || world.Bsd.DefaultLight == null)
                return false;
            var lightData = world.Bsd.DefaultLight;
            var sun = new GameObject("Sun");
            sun.transform.SetParent(root.transform, false);
            ApplyTransform(sun.transform, lightData.LightDirection, new[] { 0f, 1f, 0f }, new float[3], new[] { 1f, 1f, 1f });
            var light = sun.AddComponent<Light>();
            light.type = LightType.Directional;
            light.color = Rgb(lightData.DayDirectionalRgb);

            var env = new GameObject("Environment");
            env.transform.SetParent(root.transform, false);
            ApplyLightColors(lightData, sun, env);
            var envColors = env.GetComponent<WorldLightColors>();
            RenderSettings.ambientLight = envColors.DayAmbient;
            RenderSettings.ambientSkyColor = envColors.DayBackground;
            return true;
        }

        private static void RestoreLightColors(WorldBundle world, GameObject root)
        {
            if (world == null || world.Bsd == null || world.Bsd.DefaultLight == null || root == null)
                return;
            var sun = root.transform.Find("Sun");
            var env = root.transform.Find("Environment");
            ApplyLightColors(
                world.Bsd.DefaultLight,
                sun != null ? sun.gameObject : null,
                env != null ? env.gameObject : null);
        }

        private static void ApplyLightColors(EcbsdBoxLight lightData, GameObject sun, GameObject env)
        {
            if (lightData == null)
                return;
            if (sun != null)
            {
                var sunColors = sun.GetComponent<WorldLightColors>() ?? sun.AddComponent<WorldLightColors>();
                sunColors.DayColor = Rgb(lightData.DayDirectionalRgb);
                sunColors.NightColor = Rgb(lightData.NightDirectionalRgb);
            }

            if (env != null)
            {
                var envColors = env.GetComponent<WorldLightColors>() ?? env.AddComponent<WorldLightColors>();
                envColors.DayAmbient = Rgb(lightData.DayAmbientRgb);
                envColors.NightAmbient = Rgb(lightData.NightAmbientRgb);
                envColors.DayBackground = Rgb(lightData.DayBackgroundRgb);
                envColors.NightBackground = Rgb(lightData.NightBackgroundRgb);
            }
        }

        private static int StripMissingScripts(GameObject root)
        {
            if (root == null)
                return 0;
            var removed = 0;
            foreach (var transform in root.GetComponentsInChildren<Transform>(true))
            {
                if (transform == null)
                    continue;
                removed += GameObjectUtility.RemoveMonoBehavioursWithMissingScript(transform.gameObject);
            }

            return removed;
        }

        private static int PlaceEffects(
            IList<EcwldEffect> effects,
            GameObject parent,
            GameDataIndex index,
            GfxTextDecoder decoder,
            Result result,
            MapSectorFilter sectors)
        {
            var count = 0;
            foreach (var effect in effects)
            {
                if (sectors != null && !sectors.Contains(effect.Pos))
                {
                    result.SkippedOutsideSectors++;
                    continue;
                }

                var name = Sanitize(Path.GetFileNameWithoutExtension(effect.Path.Replace('\\', '/'))) +
                    "_" + effect.Id;
                var go = new GameObject(name);
                go.transform.SetParent(parent.transform, false);
                ApplyTransform(
                    go.transform,
                    effect.Dir,
                    effect.Up,
                    effect.Pos,
                    new[] { effect.Scale, effect.Scale, effect.Scale });
                var meta = go.AddComponent<WorldObjectMeta>();
                meta.ValidTime = effect.ValidTime;
                meta.SourcePath = effect.Path;
                meta.ExportId = effect.Id;

                var built = GfxSceneBuilder.TryBuildFromGameData(
                    effect.Path, index, decoder, result.Warnings);
                if (built != null && built.Root != null)
                {
                    built.Root.name = "GFX";
                    built.Root.transform.SetParent(go.transform, false);
                    if (built.Player != null)
                    {
                        built.Player.PlaySpeed = effect.Speed;
                        built.Player.Alpha = effect.Alpha;
                    }
                    // Keep path metadata for later reimport / CoGfx.
                    var placeholder = go.AddComponent<WorldGfxPlaceholder>();
                    placeholder.GfxRelativePath = effect.Path.Replace('\\', '/');
                    placeholder.PlaySpeed = effect.Speed;
                    placeholder.Alpha = effect.Alpha;
                    placeholder.ScaleFactor = effect.Scale;
                    result.Warnings.AddRange(built.Warnings);
                }
                else
                {
                    var placeholder = go.AddComponent<WorldGfxPlaceholder>();
                    placeholder.GfxRelativePath = effect.Path.Replace('\\', '/');
                    placeholder.PlaySpeed = effect.Speed;
                    placeholder.Alpha = effect.Alpha;
                    placeholder.ScaleFactor = effect.Scale;
                    result.Warnings.Add(
                        "GFX placeholder for gfx\\" + effect.Path +
                        " (id " + effect.Id + "); .gfx unresolved or failed to build.");
                }

                count++;
            }

            return count;
        }

        private static string[] GetAnimatorStateNames(string controllerPath)
        {
            if (string.IsNullOrEmpty(controllerPath))
                return Array.Empty<string>();
            var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(controllerPath);
            if (controller == null || controller.layers == null)
                return Array.Empty<string>();

            var names = new List<string>();
            foreach (var layer in controller.layers)
            {
                if (layer.stateMachine == null)
                    continue;
                foreach (var child in layer.stateMachine.states)
                {
                    var state = child.state;
                    if (state != null && !string.IsNullOrEmpty(state.name))
                        names.Add(state.name);
                }
            }

            return names.ToArray();
        }

        private static int PlaceModels(
            IList<EcwldModel> models,
            GameObject parent,
            GameDataIndex index,
            GfxTextDecoder decoder,
            Result result,
            bool showProgress,
            MapSectorFilter sectors)
        {
            var count = 0;
            var resolver = new EcmModelResolver(index);
            var ecmParser = new EcmParser(decoder);
            var prefabs = new Dictionary<string, GameObject>(StringComparer.OrdinalIgnoreCase);
            var documents = new Dictionary<string, EcmDocument>(StringComparer.OrdinalIgnoreCase);
            var controllers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var model in models)
            {
                if (sectors != null && !sectors.Contains(model.Pos))
                {
                    result.SkippedOutsideSectors++;
                    continue;
                }

                Progress(showProgress, "ECModel " + model.Path, 0.8f);
                var rel = model.Path.Replace('\\', '/').TrimStart('/');
                if (!index.TryResolve(rel, out var ecmFile, out var err) &&
                    !index.TryResolve(rel, out ecmFile, out err, true))
                {
                    result.Warnings.Add("ECModel not found: " + model.Path + " (" + err + ")");
                    continue;
                }

                if (!prefabs.TryGetValue(ecmFile.FullPath, out var prefab))
                {
                    EcmDocument ecmDoc;
                    try { ecmDoc = ecmParser.Parse(File.ReadAllBytes(ecmFile.FullPath)); }
                    catch (Exception e) when (
                        e is IOException || e is InvalidDataException || e is InvalidOperationException ||
                        e is NotSupportedException)
                    {
                        result.Warnings.Add(ecmFile.RelativePath + ": " + e.Message);
                        continue;
                    }

                    var prep = resolver.Prepare(ecmDoc, ecmFile.RelativePath);
                    result.Warnings.AddRange(prep.Warnings);
                    if (prep.HasBlockingErrors)
                    {
                        foreach (var e in prep.Errors)
                            result.Warnings.Add(e);
                        continue;
                    }

                    AssembledModel assembled;
                    try
                    {
                        var smdFile = prep.SkinModel.File;
                        var smd = new SmdParser(decoder).Parse(
                            File.ReadAllBytes(smdFile.FullPath), smdFile.RelativePath);
                        var addi = ecmDoc.AdditionalSkinPaths.Count > 0
                            ? new List<string>(ecmDoc.AdditionalSkinPaths)
                            : prep.AdditionalSkins.ConvertAll(s => s.RequestedPath);
                        var resolution = resolver.ResolveSmdWithAdditionalSkins(
                            smd, smdFile.RelativePath, addi, prep.Warnings);
                        if (resolution.Skeleton == null || !resolution.Skeleton.IsResolved)
                        {
                            result.Warnings.Add(ecmFile.RelativePath + ": skeleton unresolved");
                            continue;
                        }

                        var skeleton = new BonParser(decoder).Parse(
                            File.ReadAllBytes(resolution.Skeleton.File.FullPath),
                            resolution.Skeleton.File.RelativePath);
                        var skins = new List<SkiDocument>();
                        var skinPaths = new List<string>();
                        foreach (var skinRef in resolution.Skins)
                        {
                            if (!skinRef.IsResolved)
                                continue;
                            skins.Add(new SkiParser(decoder).Parse(
                                File.ReadAllBytes(skinRef.File.FullPath), skinRef.File.RelativePath));
                            skinPaths.Add(skinRef.File.RelativePath);
                        }

                        assembled = new ModelAssembler().Assemble(
                            smd, smdFile.RelativePath, skeleton, resolution.Skeleton.File.RelativePath,
                            skins, skinPaths, resolution);

                        if (resolution.ActionTracks.Count > 0)
                        {
                            var sources = new List<ActionAnimationSource>();
                            foreach (var action in resolution.ActionTracks)
                            {
                                if (action == null)
                                    continue;
                                var source = new ActionAnimationSource
                                {
                                    ActionName = action.ActionName,
                                    StartFrame = action.StartFrame,
                                    EndFrame = action.EndFrame,
                                    TrackSourcePath = action.Track != null && action.Track.IsResolved
                                        ? action.Track.File.RelativePath
                                        : (action.Track != null ? action.Track.RequestedPath : string.Empty)
                                };
                                if (action.Track != null && action.Track.IsResolved)
                                {
                                    try
                                    {
                                        source.Track = new StckParser().Parse(
                                            File.ReadAllBytes(action.Track.File.FullPath),
                                            action.Track.File.RelativePath);
                                    }
                                    catch (Exception stckEx) when (
                                        stckEx is IOException || stckEx is InvalidDataException ||
                                        stckEx is NotSupportedException)
                                    {
                                        assembled.Warnings.Add(
                                            "Action " + action.ActionName + ": " + stckEx.Message);
                                    }
                                }

                                sources.Add(source);
                            }

                            new ModelAnimationAssembler().Build(assembled, sources);
                        }

                        new ModelMaterialAssembler(new SkiTextureResolver(index)).BuildForModel(assembled, index);
                    }
                    catch (Exception e) when (
                        e is InvalidDataException || e is ArgumentException || e is InvalidOperationException ||
                        e is IOException || e is NotSupportedException)
                    {
                        result.Warnings.Add(ecmFile.RelativePath + ": assemble failed (" + e.Message + ")");
                        continue;
                    }

                    if (assembled == null || !assembled.IsValid)
                    {
                        result.Warnings.Add(ecmFile.RelativePath + ": assembled model invalid");
                        continue;
                    }

                    var export = AssembledModelAssetExporter.Export(
                        assembled, index, ecmFile.RelativePath, fromEcm: true,
                        ecmDocument: ecmDoc);
                    result.Warnings.AddRange(export.Warnings);
                    if (!export.Succeeded)
                    {
                        result.Warnings.Add(export.Error ?? "ECM prefab export failed");
                        continue;
                    }

                    prefab = AssetDatabase.LoadAssetAtPath<GameObject>(export.PrefabPath);
                    if (prefab == null) throw new IOException("Model prefab is unavailable after import: " + export.PrefabPath);
                    prefabs[ecmFile.FullPath] = prefab;
                    documents[ecmFile.FullPath] = ecmDoc;
                    controllers[ecmFile.FullPath] = export.AnimatorControllerPath;
                }
                var instance = PrefabUtility.InstantiatePrefab(prefab) as GameObject;
                if (instance == null)
                    instance = new GameObject(Sanitize(ecmFile.Name) + "_" + model.Id);
                instance.name = Sanitize(ecmFile.Name) + "_" + model.Id;
                instance.transform.SetParent(parent.transform, false);
                ApplyTransform(instance.transform, model.Dir, model.Up, model.Pos, new[] { 1f, 1f, 1f });

                var meta = instance.AddComponent<WorldObjectMeta>();
                meta.ValidTime = WorldObjectMeta.ValidTimeAlways;
                meta.ShowType = model.ShowType;
                meta.SourcePath = model.Path;
                meta.ExportId = model.Id;

                var host = instance.AddComponent<WorldModelHost>();
                string controllerPath;
                host.ClipNames = GetAnimatorStateNames(
                    controllers.TryGetValue(ecmFile.FullPath, out controllerPath) ? controllerPath : string.Empty);
                host.EcmRelativePath = ecmFile.RelativePath;
                host.ActionName = model.Action ?? string.Empty;
                var bases = new List<string>();
                foreach (var action in documents[ecmFile.FullPath].CombinedActions)
                {
                    if (action != null &&
                        string.Equals(action.Name, model.Action, StringComparison.OrdinalIgnoreCase))
                        bases.AddRange(action.BaseActionNames);
                }

                host.BaseActions = bases.ToArray();
                count++;
            }

            return count;
        }

        /// <summary>
        /// Scene hierarchy for a parsed .ecwld: tree labels, and grass when the BSD payload is known.
        /// </summary>
        public static GameObject CreateWorldPreview(EcwldDocument document)
        {
            return CreateWorldPreview(document, null, null, null, null, null);
        }

        public static GameObject CreateWorldPreview(
            EcwldDocument document,
            EcbsdDocument bsd,
            GameDataIndex index,
            GameDataFile terrainFile,
            GfxTextDecoder decoder,
            List<string> warnings)
        {
            if (document == null)
                throw new ArgumentNullException(nameof(document));
            var root = new GameObject(Sanitize(Path.GetFileNameWithoutExtension(document.SourcePath)) + "_world");
            var trees = new GameObject("Trees");
            trees.transform.SetParent(root.transform, false);
            var preview = new Result();
            PlaceTrees(document.Trees, document.TreeTypes, trees, preview);
            if (bsd != null && index != null)
            {
                var folder = string.IsNullOrEmpty(document.SourcePath)
                    ? null
                    : GetOutputFolder(document.SourcePath);
                PlaceGrass(
                    new WorldBundle { Document = document, Bsd = bsd },
                    index, decoder, terrainFile, root, folder, preview, false);
            }

            if (warnings != null)
                warnings.AddRange(preview.Warnings);

            return root;
        }

        private static int PlaceTrees(
            IList<EcwldTree> trees,
            Dictionary<uint, string> treeTypes,
            GameObject parent,
            Result result,
            MapSectorFilter sectors = null)
        {
            var count = 0;
            // One console warning per missing .spt path, not per placed instance.
            var warnedMissing = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var tree in trees)
            {
                if (sectors != null && !sectors.Contains(tree.Pos))
                {
                    result.SkippedOutsideSectors++;
                    continue;
                }

                string sptPath;
                if (treeTypes != null && treeTypes.TryGetValue(tree.Type, out sptPath))
                {
                    // The resolved path stays as stored ("trees\<base>.spt").
                }
                else
                {
                    sptPath = "trees/unknown_type_" + tree.Type + ".spt";
                    result.Warnings.Add("Tree type " + tree.Type + " has no resolved .spt path; using fallback.");
                }

                // Use the unpacked OBJ export instead of a text placeholder when available.
                GameObject objModel = null;
                List<string> objWarnings = null;
                try
                {
                    objModel = WorldTreeObjBuilder.Build(sptPath, out objWarnings);
                }
                catch (Exception e) when (
                    e is IOException || e is UnauthorizedAccessException ||
                    e is InvalidOperationException || e is NotSupportedException)
                {
                    objWarnings = new List<string> { "Tree OBJ build failed for " + sptPath + ": " + e.Message };
                }

                if (objModel != null)
                {
                    objModel.transform.SetParent(parent.transform, false);
                    // Position from the tree record (X is always stored, Y/Z available in v12).
                    objModel.transform.localPosition = new Vector3(tree.Pos[0], tree.Pos[1], tree.Pos[2]);
                    objModel.transform.localRotation = Quaternion.identity;
                    objModel.transform.localScale = Vector3.one;
                    var objPlaceholder = objModel.AddComponent<WorldTreePlaceholder>();
                    objPlaceholder.TreeTypeId = tree.Type;
                    objPlaceholder.TreeRelativePath = sptPath;
                    if (objWarnings != null)
                        result.Warnings.AddRange(objWarnings);
                    count++;
                    continue;
                }

                if (warnedMissing.Add(sptPath))
                {
                    if (objWarnings != null && objWarnings.Count > 0)
                    {
                        result.Warnings.AddRange(objWarnings);
                        foreach (var warning in objWarnings)
                            Debug.LogWarning("[Angelica 2.x] " + warning);
                    }
                    else
                    {
                        var message = "Tree '" + sptPath + "' was not found as OBJ under " +
                            WorldTreeObjBuilder.TreesRoot + "; placed a text placeholder.";
                        result.Warnings.Add(message);
                        Debug.LogWarning("[Angelica 2.x] " + message);
                    }
                }

                // Show the tree base name (badtree.spt → "badtree") on the fallback label.
                var label = WorldTreeObjBuilder.ExtractBaseName(sptPath);
                if (label.Length == 0)
                    label = "tree"; // Placeholder label for records without a base name.

                var go = new GameObject(label);
                go.transform.SetParent(parent.transform, false);

                // TextMeshPro text showing the tree name.
                var tmp = go.AddComponent<TextMeshPro>();
                tmp.text = label;
                tmp.fontSize = 6f;
                tmp.color = Color.white;
                tmp.alignment = TextAlignmentOptions.Center;
                tmp.enableWordWrapping = false;
                if (TMP_Settings.defaultFontAsset != null)
                    tmp.font = TMP_Settings.defaultFontAsset;
                tmp.ForceMeshUpdate();
                // Billboard: no shadows, text faces upright.
                var meshRenderer = go.GetComponent<MeshRenderer>();
                if (meshRenderer != null)
                {
                    meshRenderer.shadowCastingMode = ShadowCastingMode.Off;
                    meshRenderer.receiveShadows = false;
                }

                // Position from the tree record (X is always stored, Y/Z available in v12).
                go.transform.localPosition = new Vector3(tree.Pos[0], tree.Pos[1], tree.Pos[2]);
                go.transform.localRotation = Quaternion.identity;
                go.transform.localScale = Vector3.one;

                // Script with path to the tree (.spt file resolved from tree type ID).
                var placeholder = go.AddComponent<WorldTreePlaceholder>();
                placeholder.TreeTypeId = tree.Type;
                placeholder.TreeRelativePath = sptPath;

                count++;
            }

            return count;
        }

        private static int PlaceSounds(
            IList<EcwldSound> sounds,
            GameObject parent,
            GameDataIndex index,
            string folder,
            Result result,
            MapSectorFilter sectors)
        {
            EnsureFolder(folder + "/sounds");
            PrefetchSounds(sounds, index, sectors);
            var count = 0;
            foreach (var sound in sounds)
            {
                if (sectors != null && !sectors.IntersectsCircle(
                        sound.Pos != null && sound.Pos.Length > 0 ? sound.Pos[0] : 0f,
                        sound.Pos != null && sound.Pos.Length > 2 ? sound.Pos[2] : 0f,
                        sound.MaxDistance))
                {
                    result.SkippedOutsideSectors++;
                    continue;
                }

                var rel = ("sfx/" + sound.Path).Replace('\\', '/');
                GameDataFile file = null;
                string err = null;
                if (!index.TryResolve(rel, out file, out err) &&
                    !index.TryResolve(rel, out file, out err, true))
                {
                    // Filesystem fallback beside game root.
                    var full = Path.Combine(index.Root, rel.Replace('/', Path.DirectorySeparatorChar));
                    if (!File.Exists(full))
                    {
                        result.Warnings.Add("Sound sfx\\" + sound.Path + " is not in the game data");
                        continue;
                    }
                }

                var pathForCheck = file != null ? file.FullPath : Path.Combine(index.Root, rel);
                // Godot angelica_world._sound: map ambience is wav-only.
                if (!string.Equals(Path.GetExtension(pathForCheck), ".wav", StringComparison.OrdinalIgnoreCase))
                {
                    result.Warnings.Add("Sound " + sound.Path + ": only .wav is supported");
                    continue;
                }

                var go = new GameObject(
                    Sanitize(Path.GetFileNameWithoutExtension(sound.Path.Replace('\\', '/'))) +
                    "_" + sound.Id);
                go.transform.SetParent(parent.transform, false);
                go.transform.localPosition = new Vector3(sound.Pos[0], sound.Pos[1], sound.Pos[2]);
                var meta = go.AddComponent<WorldObjectMeta>();
                meta.ValidTime = sound.ValidTime;
                meta.SourcePath = sound.Path;
                meta.ExportId = sound.Id;
                var audio = go.AddComponent<AudioSource>();
                audio.playOnAwake = true;
                audio.loop = true;
                audio.rolloffMode = AudioRolloffMode.Logarithmic;
                audio.minDistance = Math.Max(sound.MinDistance, 0.1f);
                audio.maxDistance = Math.Max(sound.MaxDistance, 0f);
                // Godot angelica_world._sound: wav-only map ambience → Assets Import + AudioClip.
                if (file != null)
                {
                    var imported = AssembledAudioImporter.ImportGameDataFile(file);
                    if (imported.Clip != null)
                        audio.clip = imported.Clip;
                    else if (!string.IsNullOrEmpty(imported.Error))
                        result.Warnings.Add("Sound " + sound.Path + ": " + imported.Error);
                }
                else
                {
                    var imported = AssembledAudioImporter.ImportOrUpdate(pathForCheck, rel);
                    if (imported.Clip != null)
                        audio.clip = imported.Clip;
                    else if (!string.IsNullOrEmpty(imported.Error))
                        result.Warnings.Add("Sound " + sound.Path + ": " + imported.Error);
                }
                count++;
            }

            return count;
        }

        private static int PlaceGrass(
            WorldBundle world,
            GameDataIndex index,
            GfxTextDecoder decoder,
            GameDataFile terrainFile,
            GameObject root,
            string folder,
            Result result,
            bool showProgress,
            MapSectorFilter sectors = null,
            TerrainDocument grassTerrain = null,
            IReadOnlyCollection<int> grassSectors = null)
        {
            if (world == null || world.Document == null || world.Bsd == null ||
                world.Bsd.GrassAreas.Count == 0 || index == null)
                return 0;

            var grassAreas = new List<EcbsdGrassArea>();
            foreach (var area in world.Bsd.GrassAreas)
            {
                EcwldGrassType type = null;
                if (area.TypeId < (uint)world.Document.GrassTypes.Count)
                    type = world.Document.GrassTypes[(int)area.TypeId];
                if (sectors != null && !sectors.Intersects(MapSectorFilter.GrassBounds(area, type)))
                {
                    result.SkippedOutsideSectors++;
                    continue;
                }

                grassAreas.Add(area);
            }

            if (grassAreas.Count == 0)
                return 0;

            var shader = AngelicaRenderPipeline.Find(
                BuildingAssetImporter.HdrpShaderName, BuildingAssetImporter.ShaderName);
            if (shader == null)
                result.Warnings.Add("Angelica LitModel shader unavailable; grass is imported unshaded.");
            if (!string.IsNullOrEmpty(folder))
                EnsureFolder(folder + "/grass");

            TerrainHeightField heights = null;
            var heightSource = terrainFile != null &&
                terrainFile.Extension.Equals("trn2", StringComparison.OrdinalIgnoreCase)
                ? terrainFile
                : null;
            if (heightSource == null)
            {
                var dir = (Path.GetDirectoryName(world.Document.SourcePath) ?? "").Replace('\\', '/');
                var name = Path.GetFileNameWithoutExtension(world.Document.SourcePath);
                var rel = string.IsNullOrEmpty(dir) ? name + ".trn2" : dir + "/" + name + ".trn2";
                GameDataFile sibling;
                if (index.TryResolve(rel, out sibling, out _))
                    heightSource = sibling;
            }

            if (heightSource != null)
            {
                IReadOnlyCollection<int> heightSectors = null;
                if (sectors != null)
                {
                    var needed = new HashSet<int>();
                    var pad = sectors.Terrain.GridSize;
                    foreach (var area in grassAreas)
                    {
                        EcwldGrassType type = null;
                        if (area.TypeId < (uint)world.Document.GrassTypes.Count)
                            type = world.Document.GrassTypes[(int)area.TypeId];
                        var footprint = MapSectorFilter.GrassBounds(area, type);
                        foreach (var indexSector in sectors.SectorsOverlapping(
                            footprint.MinX - pad, footprint.MinZ - pad, footprint.MaxX + pad, footprint.MaxZ + pad))
                            needed.Add(indexSector);
                    }

                    heightSectors = needed;
                }

                heights = TerrainHeightField.Load(
                    heightSource, index, decoder, result.Warnings, heightSectors);
            }
            else
                result.Warnings.Add("Grass: no .trn2, height from the grass center.");

            PrefetchGrassTextures(grassAreas, world, index, decoder);
            var grassRoot = new GameObject("Grass");
            grassRoot.transform.SetParent(root.transform, false);
            var materials = new Dictionary<string, Material>(StringComparer.OrdinalIgnoreCase);
            var blades = 0;
            var chunkIndex = 0;
            foreach (var area in grassAreas)
            {
                Progress(showProgress, "Grass " + area.ExportId, 0.9f);
                if (area.TypeId >= (uint)world.Document.GrassTypes.Count)
                {
                    result.Warnings.Add("Grass " + area.ExportId + ": type " + area.TypeId + " is missing.");
                    continue;
                }

                var type = world.Document.GrassTypes[(int)area.TypeId];
                GrassTemplate template = null;
                string moxRelative = type.ModelPath ?? string.Empty;
                GameDataFile mox;
                string error;
                if (GrassFileResolver.TryResolveModel(index, type.ModelPath, out mox, out error))
                {
                    moxRelative = mox.RelativePath;
                    try { template = new MoxGrassParser(decoder).ParseFile(mox.FullPath); }
                    catch (Exception e) when (
                        e is IOException || e is InvalidDataException || e is UnauthorizedAccessException)
                    {
                        result.Warnings.Add(mox.RelativePath + ": " + e.Message);
                    }
                }
                else
                    result.Warnings.Add(error);

                if (template == null)
                {
                    template = GrassMeshBuilder.FallbackCard();
                    result.Warnings.Add("Grass " + area.ExportId + ": fallback card instead of .mox.");
                }

                float fallbackY = area.Center != null && area.Center.Length > 1 ? area.Center[1] : 0f;
                Func<float, float, int> partition = null;
                if (grassTerrain != null && grassTerrain.Subs != null && grassTerrain.Subs.Length > 0 &&
                    grassTerrain.SubColumns > 0 && grassTerrain.SubGrid > 0 && grassTerrain.GridSize > 0f)
                    partition = (x, z) => MapSectorFilter.Owner(grassTerrain, grassSectors, x, z);
                var chunks = GrassMeshBuilder.Build(
                    area, type, template,
                    (x, z) =>
                    {
                        float h;
                        return heights != null && heights.TrySample(x, z, out h) ? h : fallbackY;
                    },
                    result.Warnings,
                    partition);
                foreach (var chunk in chunks)
                {
                    var mesh = BuildGrassMesh(chunk, chunkIndex);
                    Material material = null;
                    if (shader != null)
                    {
                        var key = (moxRelative + "|" + chunk.TextureName).ToLowerInvariant();
                        if (!materials.TryGetValue(key, out material))
                        {
                            material = new Material(shader)
                            {
                                name = "Grass_" + Sanitize(Path.GetFileNameWithoutExtension(
                                    string.IsNullOrEmpty(chunk.TextureName) ? moxRelative : chunk.TextureName))
                            };
                            material.SetFloat("_AlphaRef", BuildingAssetImporter.DefaultAlphaRef);
                            material.SetFloat("_Brightness", 1f);
                            if (material.HasProperty("_Cull"))
                                material.SetFloat("_Cull", (float)CullMode.Off);
                            GameDataFile textureFile;
                            string textureError;
                            if (GrassFileResolver.TryResolveTexture(
                                    index, moxRelative, chunk.TextureName, out textureFile, out textureError))
                            {
                                var imported = AssembledTextureImporter.ImportOrUpdate(
                                    textureFile.FullPath, textureFile.RelativePath);
                                if (imported.Texture != null)
                                    material.SetTexture("_Albedo", imported.Texture);
                                else if (!string.IsNullOrEmpty(imported.Error))
                                    result.Warnings.Add(imported.Error);
                            }
                            else if (!string.IsNullOrEmpty(chunk.TextureName))
                                result.Warnings.Add(textureError);

                            if (!string.IsNullOrEmpty(folder))
                                material = Save(material, folder + "/grass/" + material.name + "_" + materials.Count + ".mat");
                            materials[key] = material;
                        }
                    }

                    if (!string.IsNullOrEmpty(folder))
                        mesh = Save(mesh, folder + "/grass/" + mesh.name + ".asset");
                    var go = new GameObject(mesh.name);
                    var grassParent = grassRoot.transform;
                    if (chunk.Partition >= 0)
                        grassParent = Group(grassRoot, "Sector_" + chunk.Partition.ToString("D4")).transform;
                    go.transform.SetParent(grassParent, false);
                    go.AddComponent<MeshFilter>().sharedMesh = mesh;
                    var renderer = go.AddComponent<MeshRenderer>();
                    if (material != null)
                        renderer.sharedMaterial = material;
                    renderer.shadowCastingMode = ShadowCastingMode.Off;
                    renderer.receiveShadows = false;
                    blades += chunk.Blades;
                    chunkIndex++;
                }
            }

            if (grassRoot.transform.childCount == 0)
                Object.DestroyImmediate(grassRoot);
            return blades;
        }

        private static Mesh BuildGrassMesh(GrassMeshChunk chunk, int index)
        {
            var count = chunk.Positions.Length / 3;
            var vertices = new Vector3[count];
            var uvs = new Vector2[count];
            var colors = new Color[count];
            for (var i = 0; i < count; i++)
            {
                vertices[i] = new Vector3(
                    chunk.Positions[i * 3], chunk.Positions[i * 3 + 1], chunk.Positions[i * 3 + 2]);
                // .mox stores DirectX V (0 at the top). Flip once here, same as SKI/BMD.
                // The parser keeps the raw value, so this must not be applied again.
                uvs[i] = new Vector2(
                    chunk.Uvs[i * 2],
                    AngelicaGeometry.UnityTextureV(chunk.Uvs[i * 2 + 1]));
                // LitModel multiplies texture by vertex color * 2. 0.5 keeps the texture as stored.
                colors[i] = new Color(0.5f, 0.5f, 0.5f, 1f);
            }

            var mesh = new Mesh
            {
                name = "grass_" + index,
                indexFormat = count > 65535 ? IndexFormat.UInt32 : IndexFormat.UInt16
            };
            mesh.vertices = vertices;
            mesh.uv = uvs;
            mesh.colors = colors;
            mesh.triangles = chunk.Indices;
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
            return mesh;
        }

        private static GameObject Group(GameObject parent, string name)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent.transform, false);
            return go;
        }

        private static void ApplyTransform(
            Transform transform, float[] dir, float[] up, float[] pos, float[] scale)
        {
            var matrix = BmdMeshAssembler.BuildLocalMatrix(dir, up, pos, scale);
            AngelicaGeometry.DecomposeUnityColumnMajor(
                matrix, out var position, out var rotation, out var localScale);
            transform.localPosition = new Vector3(position[0], position[1], position[2]);
            transform.localRotation = new Quaternion(rotation[0], rotation[1], rotation[2], rotation[3]);
            transform.localScale = new Vector3(localScale[0], localScale[1], localScale[2]);
        }

        private static Color Rgb(float[] rgb)
        {
            if (rgb == null || rgb.Length < 3)
                return Color.white;
            return new Color(rgb[0], rgb[1], rgb[2], 1f);
        }

        private static bool TryResolveBeside(GameDataFile trn2, string fileName, out GameDataFile file)
        {
            file = null;
            var dir = Path.GetDirectoryName(trn2.FullPath);
            if (string.IsNullOrEmpty(dir))
                return false;
            var full = Path.Combine(dir, fileName);
            if (!File.Exists(full))
            {
                // case-insensitive search
                full = ResolveBesidePath(dir, fileName);
                if (full == null)
                    return false;
            }

            var relDir = Path.GetDirectoryName(trn2.RelativePath) ?? "";
            var rel = string.IsNullOrEmpty(relDir) ? Path.GetFileName(full) : relDir + "/" + Path.GetFileName(full);
            file = new GameDataFile(full, rel.Replace('\\', '/'));
            return true;
        }

        private static string ResolveBesidePath(string directory, string name)
        {
            if (string.IsNullOrEmpty(directory) || string.IsNullOrEmpty(name))
                return null;
            var direct = Path.Combine(directory, name.Replace('\\', Path.DirectorySeparatorChar));
            if (File.Exists(direct))
                return direct;
            var target = name.Replace('\\', '/');
            var leaf = Path.GetFileName(target);
            try
            {
                foreach (var candidate in Directory.GetFiles(directory, "*", SearchOption.AllDirectories))
                {
                    var rel = candidate.Substring(directory.Length)
                        .TrimStart(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        .Replace('\\', '/');
                    if (string.Equals(rel, target, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(Path.GetFileName(candidate), leaf, StringComparison.OrdinalIgnoreCase))
                        return candidate;
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            return null;
        }

        private static void Progress(bool show, string text, float value)
        {
            if (show && EditorUtility.DisplayCancelableProgressBar("Import Angelica Map", text, value))
                throw new OperationCanceledException("Map import cancelled.");
        }

        private static void EnsureFolder(string folder)
        {
            AngelicaAssetFolders.Ensure(folder);
        }

        private static T Save<T>(T value, string path) where T : Object
        {
            value.name = Path.GetFileNameWithoutExtension(path);
            var existing = GameDataAssetBatch.Load(path) as T;
            if (existing == null)
            {
                GameDataAssetBatch.Create(value, path);
                return value;
            }

            EditorUtility.CopySerialized(value, existing);
            EditorUtility.SetDirty(existing);
            Object.DestroyImmediate(value);
            return existing;
        }

        private static string Sanitize(string name)
        {
            if (string.IsNullOrEmpty(name))
                return "map";
            foreach (var c in Path.GetInvalidFileNameChars())
                name = name.Replace(c, '_');
            return name;
        }
    }
}
