using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using NUnit.Framework;
using SilverEcho.ForsakenWorld.Editor;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilverEcho.ForsakenWorld.Tests
{
    public sealed class TerrainSectorImportTests
    {
        private string sourceRoot;
        private GameDataFile mapFile;
        private GameDataIndex index;
        private readonly GfxTextDecoder decoder = new GfxTextDecoder(() => Encoding.GetEncoding(28591));

        [SetUp]
        public void SetUp()
        {
            string name = "sector_test_" + Guid.NewGuid().ToString("N");
            sourceRoot = Path.Combine(Path.GetTempPath(), name);
            Directory.CreateDirectory(sourceRoot);
            File.WriteAllBytes(Path.Combine(sourceRoot, name + ".trn2"),
                TerrainParserTests.BuildTrn2(width: 4, length: 4, subRows: 2, subColumns: 2));
            for (int s = 0; s < 4; s++)
            {
                File.WriteAllBytes(Path.Combine(sourceRoot, "sub" + s + ".t2bk"),
                    TerrainParserTests.BuildT2bk(1, false, false, row: s / 2, column: s % 2));
                File.WriteAllBytes(Path.Combine(sourceRoot, "sub" + s + ".t2mk"),
                    TerrainParserTests.BuildT2mk(false));
                File.WriteAllBytes(Path.Combine(sourceRoot, "sub" + s + ".t2lm"),
                    TerrainParserTests.BuildT2lm(false));
                File.WriteAllBytes(Path.Combine(sourceRoot, "sub" + s + ".t2lm1"),
                    TerrainParserTests.BuildT2lm(false));
            }
            index = new GameDataIndex(sourceRoot);
            index.Scan();
            mapFile = index.Files.Single(f => f.Extension == "trn2");
        }

        [TearDown]
        public void TearDown()
        {
            if (mapFile != null)
            {
                AssetDatabase.DeleteAsset(MapAssetImporter.GetOutputFolder(mapFile.RelativePath));
                AssetDatabase.DeleteAsset(TerrainAssetImporter.GetOutputFolder(mapFile.RelativePath));
            }
            if (Directory.Exists(sourceRoot)) Directory.Delete(sourceRoot, true);
        }

        [Test]
        public void MapImportSkipsUnselectedFilesAndKeepsSourceCoordinatesAndMaterials()
        {
            // The skipped sectors are missing/corrupt. They must not be read or warned about.
            File.Delete(Path.Combine(sourceRoot, "sub0.t2bk"));
            File.Delete(Path.Combine(sourceRoot, "sub0.t2mk"));
            File.WriteAllBytes(Path.Combine(sourceRoot, "sub2.t2bk"), new byte[] { 0 });
            File.WriteAllBytes(Path.Combine(sourceRoot, "sub2.t2lm"), new byte[] { 0 });
            index.Scan();
            // A scan cache written before T2LM1 support omits the night maps.
            index.ReplaceFromRelativePaths(index.Files.Where(file => file.Extension != "t2lm1")
                .Select(file => file.RelativePath).ToArray());

            var result = ImportMap(3, 1, 1); // Duplicate and unordered input must not duplicate sectors.
            Assert.AreEqual(2, result.TerrainAreas);
            Assert.AreEqual(2, result.SectorPrefabPaths.Count);
            var sectorOne = AssetDatabase.LoadAssetAtPath<GameObject>(result.SectorPrefabPaths[0]);
            Assert.IsNotNull(sectorOne.transform.Find("Terrain/sub1").GetComponent<Terrain>());
            Assert.IsNull(sectorOne.transform.Find("Terrain/sub1").GetComponentInChildren<MeshFilter>());
            Assert.IsNull(sectorOne.transform.Find("Terrain/sub3"));
            CollectionAssert.AreEqual(new[] { "sub1", "sub3" }, TerrainChildNames(result));
            AssertTerrainCorner(result, "sub1", new Vector3(0f, 1.5f, 2f), 0f);
            AssertTerrainCorner(result, "sub3", new Vector3(0f, 1.5f, 0f), 2f);
            Assert.IsFalse(result.Warnings.Any(w => w.Contains("sub0") || w.Contains("sub2")),
                string.Join("\n", result.Warnings));
            string sub1 = TerrainAssetImporter.GetSectorFolder(mapFile.RelativePath, "sub1");
            Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<TerrainData>(sub1 + "/Terrain.asset"));
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<Mesh>(sub1 + "/Area_0000_Mesh.asset"));
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<Texture2D>(sub1 + "/Area_0000_Splat0.asset"));
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<Texture2D>(sub1 + "/Area_0000_Height.asset"));
            Assert.IsFalse(AssetDatabase.IsValidFolder(TerrainAssetImporter.GetSectorFolder(mapFile.RelativePath, "sub0")));
            Assert.IsFalse(AssetDatabase.IsValidFolder(TerrainAssetImporter.GetSectorFolder(mapFile.RelativePath, "sub2")));
        }

        [TestCase(0)] // No external texture at all.
        [TestCase(1)] // Corrupt external texture must never be read.
        [TestCase(2)] // Different external content must not overwrite the project copy.
        [TestCase(3)] // No project copy: retain source fallback.
        public void GroundTexturesPreferProjectFilesBeforeExternalSources(int sourceMode)
        {
            string relative = "textures/" + mapFile.Name + "/ground.dds";
            string assetPath = AssembledTextureImporter.GetTextureAssetPath(relative);
            string absolute = AssembledTextureImporter.AssetPathToAbsolute(assetPath);
            var bytes = DdsHeaderParserTests.BuildDds(4, 4, "DXT1", 1, 8);
            bytes[128] = 0; bytes[129] = 248; // RGB565 red endpoint.
            bytes[130] = 224; bytes[131] = 7; // Green endpoint.
            bytes[134] = 85; bytes[135] = 85; // Last two rows use green.
            var other = (byte[])bytes.Clone();
            other[128] = 31; other[129] = 0;
            string external = Path.Combine(sourceRoot, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(external));
            if (sourceMode != 0)
                File.WriteAllBytes(external, sourceMode == 1 ? new byte[] { 0 } : sourceMode == 3 ? bytes : other);
            File.WriteAllBytes(mapFile.FullPath, TerrainParserTests.BuildTrn2(
                width: 4, length: 4, subRows: 2, subColumns: 2, textures: 24, textureName: relative.Replace('/', '\\')));
            File.WriteAllBytes(Path.Combine(sourceRoot, "sub0.t2mk"),
                TerrainParserTests.BuildT2mk(false, textureIndex: 23));
            index.Scan();
            try
            {
                if (sourceMode != 3)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(absolute));
                    File.WriteAllBytes(absolute, bytes);
                    AssetDatabase.ImportAsset(assetPath, ImportAssetOptions.ForceSynchronousImport);
                    var project = TerrainTextureBuilder.FindProjectTexture(relative.Replace('/', '\\'));
                    Assert.IsNotNull(project);
                    var loaded = TerrainTextureBuilder.LoadProjectTexture(project);
                    var expected = TerrainTextureBuilder.DecodeDds(bytes, relative);
                    try { CollectionAssert.AreEqual(expected.GetPixels32(), loaded.GetPixels32()); }
                    finally { UnityEngine.Object.DestroyImmediate(loaded); UnityEngine.Object.DestroyImmediate(expected); }
                }
                var result = TerrainAssetImporter.Import(mapFile, index, decoder, false,
                    selectedSectorIndices: new[] { 0 });
                Assert.AreEqual(1, result.Areas);
                Assert.IsFalse(result.Warnings.Any(w => w.Contains("Ground texture")), string.Join("\n", result.Warnings));
                var terrainObject = AssetDatabase.LoadAssetAtPath<GameObject>(result.PrefabPath);
                var terrain = terrainObject.GetComponentInChildren<Terrain>();
                var linked = terrain.terrainData.terrainLayers[0].diffuseTexture;
                Assert.IsNotNull(linked);
                Assert.AreSame(linked, terrain.terrainData.terrainLayers[1].diffuseTexture);
                Assert.AreEqual(linked.name, terrain.terrainData.terrainLayers[0].name);
                Assert.AreEqual(linked.name, terrain.terrainData.terrainLayers[1].name);
                Assert.AreEqual(new Vector2(1f, 1f), terrain.terrainData.terrainLayers[0].tileSize);
                Assert.AreEqual(new Vector2(-2f, 0f), terrain.terrainData.terrainLayers[0].tileOffset);
                Assert.AreEqual(new Vector2(0.5f, 0.5f), terrain.terrainData.terrainLayers[1].tileSize);
                Assert.AreEqual(new Vector2(-4f, 0f), terrain.terrainData.terrainLayers[1].tileOffset);
                string linkedPath = AssetDatabase.GetAssetPath(linked);
                string expectedPath = sourceMode == 3 ? AssembledTextureImporter.GetTextureAssetPath(relative) : assetPath;
                Assert.IsTrue(string.Equals(expectedPath, linkedPath, StringComparison.OrdinalIgnoreCase),
                    expectedPath + " != " + linkedPath);
                Assert.IsFalse(linkedPath.Contains("/GroundTextures/"));
                if (sourceMode != 3) CollectionAssert.AreEqual(bytes, File.ReadAllBytes(absolute));
            }
            finally { AssetDatabase.DeleteAsset(Path.GetDirectoryName(assetPath).Replace('\\', '/')); }
        }

        [TestCase("../outside.dds")]
        [TestCase("/outside.dds")]
        [TestCase("C:/outside.dds")]
        public void ProjectGroundTextureLookupRejectsNonRelativePaths(string path)
        {
            Assert.IsNull(TerrainTextureBuilder.FindProjectTexture(path));
            Assert.IsNull(TerrainTextureBuilder.FindPackedTexture(path, Array.Empty<string>()));
        }

        [TestCase("textures.pck")]
        [TestCase("textures . pck")]
        public void GroundMaterialLinksExactPackedTextureWithoutCopyingIt(string folderName)
        {
            string fixture = "Assets/" + mapFile.Name;
            string relative = "Textures/Maps/" + mapFile.Name + "/ground.dds";
            string asset = fixture + "/" + folderName + "/" + relative.Substring("Textures/".Length);
            string wrongDirectory = fixture + "/" + folderName + "/ground.dds";
            string legacy = AssembledTextureImporter.GetTextureAssetPath(relative);
            var dds = DdsHeaderParserTests.BuildDds(4, 4, "DXT1", 1, 8);
            dds[129] = 248;
            try
            {
                WriteFile(AngelicaAssetFolders.AssetPathToAbsolute(legacy), dds);
                WriteFile(AngelicaAssetFolders.AssetPathToAbsolute(wrongDirectory), dds);
                WriteFile(AngelicaAssetFolders.AssetPathToAbsolute(asset), dds);
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                WriteFile(Path.Combine(sourceRoot, relative), new byte[] { 0 });
                File.WriteAllBytes(mapFile.FullPath, TerrainParserTests.BuildTrn2(
                    width: 4, length: 4, subRows: 2, subColumns: 2, textures: 1, textureName: relative.Replace('/', '\\')));
                index.Scan();

                var graph = new GameDataDependencyGraph(index, decoder);
                graph.AddRoot(mapFile.FullPath);
                Assert.IsFalse(graph.ImportOrder.Any(node => node.File.Extension == "dds"));
                Assert.IsFalse(graph.Roots.Single().Warnings.Any(w => w.Contains("Ground texture")));

                var result = TerrainAssetImporter.Import(mapFile, index, decoder, false, selectedSectorIndices: new[] { 0 });
                Assert.IsFalse(result.Warnings.Any(w => w.Contains("Ground texture")), string.Join("\n", result.Warnings));
                var terrain = AssetDatabase.LoadAssetAtPath<GameObject>(result.PrefabPath);
                var layer = terrain.GetComponentInChildren<Terrain>().terrainData.terrainLayers[0];
                Assert.AreEqual(asset, AssetDatabase.GetAssetPath(layer.diffuseTexture));
                Assert.IsFalse(AssetDatabase.IsValidFolder(TerrainAssetImporter.GetOutputFolder(mapFile.RelativePath) + "/GroundTextures"));
            }
            finally
            {
                AssetDatabase.DeleteAsset(TerrainAssetImporter.GetOutputFolder(mapFile.RelativePath));
                AssetDatabase.DeleteAsset(fixture);
                AssetDatabase.DeleteAsset(Path.GetDirectoryName(legacy).Replace('\\', '/'));
            }
        }

        [TestCase(false)]
        [TestCase(true)]
        public void MapImportWithoutSelectionImportsAllSectors(bool defaultOptions)
        {
            var result = MapAssetImporter.Import(mapFile, index, decoder, showProgress: false,
                options: defaultOptions ? new MapImportOptions() : null);
            Assert.AreEqual(4, result.TerrainAreas);
            Assert.AreEqual(4, result.SectorPrefabPaths.Count);
            Assert.AreEqual(4, TerrainChildNames(result).Length);
        }

        [Test]
        public void ReimportReplacesSectorHierarchyAndPreservesAssetGuids()
        {
            var first = ImportMap(1);
            string sectorPath = first.SectorPrefabPaths.Single();
            string sectorGuid = AssetDatabase.AssetPathToGUID(sectorPath);
            string terrainGuid = AssetDatabase.AssetPathToGUID(first.TerrainPrefabPath);
            string terrainDataPath = TerrainAssetImporter.GetSectorFolder(mapFile.RelativePath, "sub1") + "/Area_00_00.asset";
            string terrainDataGuid = AssetDatabase.AssetPathToGUID(terrainDataPath);
            Assert.IsNotEmpty(terrainDataGuid);
            var full = MapAssetImporter.Import(mapFile, index, decoder, showProgress: false);
            Assert.AreEqual(4, full.SectorPrefabPaths.Count);
            Assert.AreEqual(terrainDataGuid, AssetDatabase.AssetPathToGUID(terrainDataPath));
            var fullTerrain = AssetDatabase.LoadAssetAtPath<GameObject>(full.TerrainPrefabPath);
            var rebuilt = fullTerrain.transform.Find("sub1/Area_00_00").GetComponent<Terrain>();
            Assert.AreSame(AssetDatabase.LoadAssetAtPath<TerrainData>(terrainDataPath), rebuilt.terrainData);
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<GameObject>(
                MapAssetImporter.GetOutputFolder(mapFile.RelativePath) + "/" + mapFile.Name + ".prefab"));

            var last = ImportMap(3);
            Assert.AreEqual(sectorPath, first.SectorPrefabPaths.Single());
            Assert.AreEqual(sectorGuid, AssetDatabase.AssetPathToGUID(sectorPath));
            Assert.AreEqual(terrainGuid, AssetDatabase.AssetPathToGUID(last.TerrainPrefabPath));
            Assert.AreEqual(1, last.TerrainAreas);
            Assert.AreEqual(1, last.SectorPrefabPaths.Count);
            CollectionAssert.AreEqual(new[] { "sub3" }, TerrainChildNames(last));
        }

        [Test]
        public void ExplicitEmptySelectionDoesNotFallBackToFullImport()
        {
            Assert.IsTrue(new MapImportOptions().ImportFullMap);
            Assert.IsFalse(new MapImportOptions { SelectedSectorIndices = new List<int>() }.ImportFullMap);
            Assert.Throws<ArgumentException>(() => ImportMap());
            Assert.IsFalse(AssetDatabase.IsValidFolder(TerrainAssetImporter.GetOutputFolder(mapFile.RelativePath)));
        }

        [TestCase(-1)]
        [TestCase(4)]
        public void InvalidSectorFailsBeforeGeneratingTerrainAssets(int invalidSector)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => ImportMap(1, invalidSector));
            Assert.IsFalse(AssetDatabase.IsValidFolder(TerrainAssetImporter.GetOutputFolder(mapFile.RelativePath)));
        }

        [TestCase(false)]
        [TestCase(true)]
        public void SectorImportSkipsBuildingsOutsideTheSelectionAndKeepsBorderOverlap(bool worldOnly)
        {
            string mapName = mapFile.Name;
            string insideRel = "litmodels/" + mapName + "/inside.bmd";
            string outsideRel = "litmodels/" + mapName + "/outside.bmd";
            Directory.CreateDirectory(Path.Combine(sourceRoot, "litmodels", mapName));
            File.WriteAllBytes(Path.Combine(sourceRoot, insideRel.Replace('/', Path.DirectorySeparatorChar)),
                BmdParserTests.BuildBmd(true, false, BmdParser.MeshVersion04,
                    posX: -1.5f, posY: 0f, posZ: 1f, scaleX: 0.1f, scaleY: 1f, scaleZ: 1f));
            File.WriteAllBytes(Path.Combine(sourceRoot, outsideRel.Replace('/', Path.DirectorySeparatorChar)),
                BmdParserTests.BuildBmd(true, false, BmdParser.MeshVersion04,
                    posX: 8f, posY: 0f, posZ: 8f, scaleX: 1f, scaleY: 1f, scaleZ: 1f));
            index.Scan();
            mapFile = index.Files.Single(f => f.Extension == "trn2");
            string insideFolder = BuildingAssetImporter.GetOutputFolder(insideRel);
            string outsideFolder = BuildingAssetImporter.GetOutputFolder(outsideRel);
            try
            {
                string mapFolder = MapAssetImporter.GetOutputFolder(mapFile.RelativePath);
                var result = worldOnly
                    ? MapAssetImporter.ImportWorld(mapFile, index, decoder,
                        new MapImportOptions { SelectedSectorIndices = new List<int> { 0 } }, showProgress: false)
                    : ImportMap(0);
                if (worldOnly)
                {
                    Assert.IsEmpty(result.TerrainPrefabPath);
                    Assert.AreEqual(0, result.TerrainAreas);
                    Assert.IsFalse(AssetDatabase.IsValidFolder(TerrainAssetImporter.GetOutputFolder(mapFile.RelativePath)));
                    Assert.IsFalse(AssetDatabase.IsValidFolder(mapFolder + "/Sectors"));
                    mapFolder += "/World";
                    Assert.AreEqual(mapFolder + "/Sectors/Sector_0000.prefab", result.SectorPrefabPaths.Single());
                    var sector = AssetDatabase.LoadAssetAtPath<GameObject>(result.SectorPrefabPaths.Single());
                    Assert.IsNull(sector.transform.Find("Terrain"));
                    Assert.IsNull(sector.GetComponentInChildren<Terrain>(true));
                    Assert.IsNotNull(sector.transform.Find("Buildings/Main/inside"));
                }
                Assert.AreEqual(1, result.Buildings, string.Join("\n", result.Warnings));
                Assert.AreEqual(1, result.SkippedOutsideSectors);
                Assert.IsTrue(result.Warnings.Any(w => w.Contains("outside the selected sectors")));
                Assert.IsFalse(AssetDatabase.IsValidFolder(outsideFolder));
                Assert.IsFalse(AssetDatabase.IsValidFolder(insideFolder));
                Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<GameObject>(
                    LitModelFbxExporter.AssetPath(mapFolder, "inside.bmd")));
                Assert.IsNull(AssetDatabase.LoadAssetAtPath<GameObject>(
                    LitModelFbxExporter.AssetPath(mapFolder, "outside.bmd")));
            }
            finally
            {
                // Delete the parent first so removing its nested building prefab does
                // not trigger a missing-prefab error during test cleanup.
                AssetDatabase.DeleteAsset(MapAssetImporter.GetOutputFolder(mapFile.RelativePath));
                AssetDatabase.DeleteAsset(insideFolder);
                AssetDatabase.DeleteAsset(outsideFolder);
            }
        }

        [Test]
        public void SectorImportPrefersProjectBmdsAndFallsBackByFullRelativePath()
        {
            string projectRoot = "Assets/" + mapFile.Name;
            string mapFolder = "litmodels/" + mapFile.Name;
            string shadowed = mapFolder + "/36/wall.bmd";
            string fallback = mapFolder + "/37/wall.bmd";
            string projectFolder = projectRoot + "/LitModels/" + mapFile.Name.ToUpperInvariant() + "/36/";
            string projectModel = projectFolder + "Wall.bmd";
            string projectOnly = projectFolder + "custom.bmd";

            try
            {
                WriteFile(Path.Combine(sourceRoot, shadowed), Model(8f));
                WriteFile(Path.Combine(sourceRoot, fallback), Model(-1f));
                WriteFile(AngelicaAssetFolders.AssetPathToAbsolute(projectModel), Model(-1.75f));
                WriteFile(AngelicaAssetFolders.AssetPathToAbsolute(projectOnly), Model(-1.25f));
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                index.Scan();

                var result = ImportMap(0);
                string outputFolder = MapAssetImporter.GetOutputFolder(mapFile.RelativePath);
                string wallFbx = LitModelFbxExporter.AssetPath(outputFolder, "36/wall.bmd");
                string customFbx = LitModelFbxExporter.AssetPath(outputFolder, "36/custom.bmd");
                string fallbackFbx = LitModelFbxExporter.AssetPath(outputFolder, "37/wall.bmd");
                Assert.AreEqual(3, result.Buildings, string.Join("\n", result.Warnings));
                Assert.AreEqual(0, result.SkippedOutsideSectors);
                CollectionAssert.AreEquivalent(new[] { wallFbx, customFbx, fallbackFbx }, result.BuildingPaths);
                Assert.IsFalse(AssetDatabase.IsValidFolder(BuildingAssetImporter.GetOutputFolder(shadowed)));
                if (result.LitModelsReady)
                {
                    Assert.IsNull(AssetDatabase.LoadAssetAtPath<GameObject>(projectModel));
                    Assert.IsNull(AssetDatabase.LoadAssetAtPath<GameObject>(projectOnly));
                }

                var sector = AssetDatabase.LoadAssetAtPath<GameObject>(result.SectorPrefabPaths.Single());
                var wall = sector.transform.Find("Buildings/36/Wall");
                Assert.IsNotNull(wall);
                Assert.AreEqual(-1.75f, wall.localPosition.x);
                Assert.AreEqual(-1f, sector.transform.Find("Buildings/37/wall").localPosition.x);
                var placed = wall.GetComponents<LitModelInstance>().Single();
                Assert.IsNull(placed.SourceData);
                Assert.AreEqual(wallFbx, PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(wall));
                Assert.IsFalse(LitModelPipelineMaterial.UsesAngelicaLitModel(wall.GetComponent<MeshRenderer>().sharedMaterial));
            }
            finally
            {
                AssetDatabase.DeleteAsset(MapAssetImporter.GetOutputFolder(mapFile.RelativePath));
                AssetDatabase.DeleteAsset(BuildingAssetImporter.GetOutputFolder(fallback));
                AssetDatabase.DeleteAsset(projectRoot);
            }

            byte[] Model(float x) => BmdParserTests.BuildBmd(true, false, BmdParser.MeshVersion04,
                posX: x, posY: 0f, posZ: 1f, scaleX: 0.1f);
        }

        [Test]
        public void DroppedMapDoesNotReadShadowedExternalBmd()
        {
            string projectRoot = "Assets/" + mapFile.Name;
            string mapDirectory = Path.Combine(sourceRoot, mapFile.Name);
            string rawAssetFolder = GameDataDropImporter.ImportRoot + "/Sources/" + mapFile.Name;
            string model = "LitModels/" + mapFile.Name + "/36/wall.bmd";
            string projectPath = projectRoot + "/" + model;
            string fallback = "LitModels/" + mapFile.Name + "/37/wall.bmd";
            try
            {
                Directory.CreateDirectory(mapDirectory);
                foreach (var file in Directory.GetFiles(sourceRoot))
                    File.Move(file, Path.Combine(mapDirectory, Path.GetFileName(file)));

                WriteFile(Path.Combine(sourceRoot, model), new byte[] { 0 });
                var modelBytes = BmdParserTests.BuildBmd(true, false, BmdParser.MeshVersion04, posX: -1f, posZ: 1f);
                WriteFile(AngelicaAssetFolders.AssetPathToAbsolute(projectPath), modelBytes);
                WriteFile(Path.Combine(sourceRoot, fallback), modelBytes);
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                index.Scan();
                mapFile = index.Files.Single(f => f.Extension == "trn2");

                var dropped = GameDataDropImporter.Import(index, new[] { mapFile.FullPath }, decoder, false);
                Assert.IsEmpty(dropped.Errors);
                Assert.AreEqual(fallback, dropped.Graph.ImportOrder.Single(node => node.File.Extension == "bmd").File.RelativePath);
                string mapFolder = MapAssetImporter.GetOutputFolder(mapFile.RelativePath);
                CollectionAssert.AreEquivalent(new[]
                {
                    LitModelFbxExporter.AssetPath(mapFolder, "36/wall.bmd"),
                    LitModelFbxExporter.AssetPath(mapFolder, "37/wall.bmd")
                }, dropped.Maps.Single().BuildingPaths);
                if (dropped.Maps.Single().LitModelsReady)
                {
                    Assert.IsNull(AssetDatabase.LoadAssetAtPath<GameObject>(projectPath));
                    Assert.IsNull(AssetDatabase.LoadAssetAtPath<GameObject>(BuildingAssetImporter.GetNativeAssetPath(fallback)));
                }
                Assert.IsFalse(AssetDatabase.IsValidFolder(BuildingAssetImporter.GetOutputFolder(model)));
            }
            finally
            {
                AssetDatabase.DeleteAsset(MapAssetImporter.GetOutputFolder(mapFile.RelativePath));
                AssetDatabase.DeleteAsset(rawAssetFolder);
                AssetDatabase.DeleteAsset(BuildingAssetImporter.GetOutputFolder(fallback));
                AssetDatabase.DeleteAsset(projectRoot);
            }
        }

        private static void WriteFile(string path, byte[] bytes)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllBytes(path, bytes);
        }

        [Test]
        public void UnreadableSelectionDoesNotImportOtherSectors()
        {
            File.WriteAllBytes(Path.Combine(sourceRoot, "sub3.t2bk"), new byte[] { 0 });
            var error = Assert.Throws<InvalidDataException>(() => ImportMap(3));
            StringAssert.Contains("Selected terrain sectors", error.Message);
            string folder = TerrainAssetImporter.GetSectorFolder(mapFile.RelativePath, "sub3");
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<Mesh>(folder + "/Area_0000_Mesh.asset"));
        }

        private MapAssetImporter.Result ImportMap(params int[] sectors)
        {
            return MapAssetImporter.Import(mapFile, index, decoder, showProgress: false,
                options: new MapImportOptions { SelectedSectorIndices = sectors.ToList() });
        }

        [TestCase("ImportSelectedMap", true)]
        [TestCase("InstantiateSelectedMap", true)]
        [TestCase("ImportSelectedTerrain", true)]
        [TestCase("ImportSelectedMap", false)]
        [TestCase("InstantiateSelectedMap", false)]
        [TestCase("ImportSelectedTerrain", false)]
        public void BrowserButtonsWaitForSelectionAndImportOnlyConfirmedSectors(string action, bool confirm)
        {
            var previousSelection = Selection.activeObject;
            var previousScene = SceneManager.GetActiveScene();
            var testScene = default(Scene);
            GameDataBrowserWindow browser = null;
            MapImportOptionsWindow dialog = null;
            try
            {
                if (action == "InstantiateSelectedMap" && confirm)
                {
                    testScene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Additive);
                    SceneManager.SetActiveScene(testScene);
                }
                browser = ScriptableObject.CreateInstance<GameDataBrowserWindow>();
                SetField(browser, "selectedFile", mapFile);
                SetField(browser, "index", index);
                SetField(browser, "selectedTerrain",
                    new TerrainParser(decoder).Parse(File.ReadAllBytes(mapFile.FullPath)));
                Invoke(browser, action);
                dialog = Resources.FindObjectsOfTypeAll<MapImportOptionsWindow>()
                    .SingleOrDefault(w => w.Trn2File == mapFile);
                Assert.IsNotNull(dialog, action + " must open the sector dialog before importing.");
                Assert.IsFalse(AssetDatabase.IsValidFolder(TerrainAssetImporter.GetOutputFolder(mapFile.RelativePath)));
                Assert.IsFalse(AssetDatabase.IsValidFolder(MapAssetImporter.GetOutputFolder(mapFile.RelativePath)));

                if (!confirm)
                {
                    dialog.Close();
                    Assert.IsFalse(AssetDatabase.IsValidFolder(TerrainAssetImporter.GetOutputFolder(mapFile.RelativePath)));
                    Assert.AreEqual(previousSelection, Selection.activeObject);
                    return;
                }

                // Empty confirmation does nothing. Then pick only the last sector.
                SetField(dialog, "selectedSectors", new[] { false, false, false, false });
                Invoke(dialog, "ConfirmSelection");
                Assert.IsFalse(AssetDatabase.IsValidFolder(TerrainAssetImporter.GetOutputFolder(mapFile.RelativePath)));
                SetField(dialog, "selectedSectors", new[] { false, false, false, true });
                // Changing the browser while the dialog is open must not change the imported map.
                SetField(browser, "selectedFile", null);
                SetField(browser, "selectedTerrain", null);
                SetField(browser, "index", null);
                Invoke(dialog, "ConfirmSelection");

                if (action == "ImportSelectedTerrain")
                {
                    var imported = Selection.activeObject as GameObject;
                    Assert.IsNotNull(imported);
                    Assert.IsTrue(EditorUtility.IsPersistent(imported));
                    Assert.AreEqual(1, imported.transform.childCount);
                    Assert.AreEqual("sub3", imported.transform.GetChild(0).name);
                    return;
                }

                if (action == "InstantiateSelectedMap")
                {
                    var imported = Selection.activeObject as GameObject;
                    Assert.IsNotNull(imported);
                    Assert.IsFalse(EditorUtility.IsPersistent(imported));
                    Assert.AreEqual(testScene, imported.scene);
                    var sector = imported.transform.Find("Sector_0003");
                    Assert.IsNotNull(sector);
                    Assert.AreEqual("sub3", sector.Find("Terrain").GetChild(0).name);
                    Assert.AreEqual(0, imported.GetComponentsInChildren<Light>(true).Length);
                    return;
                }

                var sectorPrefab = AssetDatabase.LoadAssetAtPath<GameObject>(
                    MapAssetImporter.GetOutputFolder(mapFile.RelativePath) + "/Sectors/Sector_0003.prefab");
                Assert.IsNotNull(sectorPrefab);
                Assert.AreEqual("sub3", sectorPrefab.transform.Find("Terrain").GetChild(0).name);
                Assert.IsNull(AssetDatabase.LoadAssetAtPath<GameObject>(
                    MapAssetImporter.GetOutputFolder(mapFile.RelativePath) + "/" + mapFile.Name + ".prefab"));
            }
            finally
            {
                // Asset refresh during import can drop an unshown window's container.
                // Close() then throws; the import itself already finished.
                SafeClose(dialog);
                SafeClose(browser);
                if (testScene.IsValid())
                {
                    SceneManager.SetActiveScene(previousScene);
                    EditorSceneManager.CloseScene(testScene, true);
                }
                Selection.activeObject = previousSelection;
            }
        }

        private static void SafeClose(EditorWindow window)
        {
            if (window == null)
                return;
            try
            {
                window.Close();
            }
            catch (NullReferenceException)
            {
                UnityEngine.Object.DestroyImmediate(window);
            }
        }

        private static void SetField(object target, string field, object value)
        {
            target.GetType().GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(target, value);
        }

        private static void Invoke(object target, string method)
        {
            target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic).Invoke(target, null);
        }

        private static string[] TerrainChildNames(MapAssetImporter.Result result)
        {
            return result.SectorPrefabPaths
                .Select(path => AssetDatabase.LoadAssetAtPath<GameObject>(path))
                .SelectMany(prefab => prefab.transform.Find("Terrain").Cast<Transform>())
                .Select(child => child.name)
                .OrderBy(name => name)
                .ToArray();
        }

        private static void AssertTerrainCorner(MapAssetImporter.Result result, string subName, Vector3 corner, float minHeight)
        {
            Terrain terrain = null;
            foreach (var sectorPath in result.SectorPrefabPaths)
            {
                var sector = AssetDatabase.LoadAssetAtPath<GameObject>(sectorPath);
                var child = sector.transform.Find("Terrain/" + subName);
                if (child == null)
                    continue;
                terrain = child.GetComponent<Terrain>();
                break;
            }
            Assert.IsNotNull(terrain, subName);
            Assert.AreEqual(corner.x, terrain.transform.position.x, 0.001f);
            Assert.LessOrEqual(terrain.transform.position.y, minHeight + 0.001f);
            Assert.AreEqual(corner.z, terrain.transform.position.z + terrain.terrainData.size.z, 0.001f);
            int resolution = terrain.terrainData.heightmapResolution;
            var heights = terrain.terrainData.GetHeights(0, 0, resolution, resolution);
            float north = terrain.transform.position.y + heights[resolution - 1, 0] * terrain.terrainData.size.y;
            float south = terrain.transform.position.y + heights[0, 0] * terrain.terrainData.size.y;
            Assert.AreEqual(corner.y, north, 0.02f, "north=" + north + " south=" + south +
                " data=" + AssetDatabase.GetAssetPath(terrain.terrainData) +
                " sizeY=" + terrain.terrainData.size.y +
                " h00=" + heights[0, 0] + " hN=" + heights[resolution - 1, 0]);
            string shaderName = terrain.materialTemplate.shader.name;
            Assert.IsTrue(shaderName == TerrainAssetImporter.UrpUnityTerrainShader ||
                shaderName == TerrainAssetImporter.HdrpUnityTerrainShader, shaderName);
            Assert.IsNotNull(terrain.terrainData.terrainLayers);
            Assert.Greater(terrain.terrainData.terrainLayers.Length, 0);
            var weights = terrain.terrainData.GetAlphamaps(0, 0, 1, 1);
            Assert.AreEqual(200f / 255f, weights[0, 0, 1], 0.02f);
            Assert.AreEqual(1f - 200f / 255f, weights[0, 0, 0], 0.02f);
            string folder = System.IO.Path.GetDirectoryName(AssetDatabase.GetAssetPath(terrain.terrainData)).Replace('\\', '/');
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<Texture2D>(folder + "/Area_0000_Lightmap.asset"));
            Assert.IsNull(AssetDatabase.LoadAssetAtPath<Texture2D>(folder + "/Area_0000_NightLightmap.asset"));
        }
    }
}
