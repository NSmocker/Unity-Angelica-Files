using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using UnityTerrainLayer = UnityEngine.TerrainLayer;

namespace SilverEcho.ForsakenWorld.Editor
{
    /// <summary>
    /// One Unity Terrain per mask area inside each sub-terrain. HDRP/TerrainLit blends at most
    /// eight layers per Terrain, and the client never puts more than eight layers in one mask
    /// area, so each area keeps its own layer list. Layer tiles repeat in world XZ the way
    /// Loader B scales projected coordinates, and overlay masks become normalized alphamap weights.
    /// </summary>
    internal static class UnityTerrainSectorBuilder
    {
        private static readonly int[] HeightResolutions = { 33, 65, 129, 257, 513, 1025, 2049, 4097 };
        internal const int MaxLayersPerTerrain = 8;

        internal static Shader FindShader() =>
            AngelicaRenderPipeline.Find(
                TerrainAssetImporter.HdrpUnityTerrainShader,
                TerrainAssetImporter.UrpUnityTerrainShader);

        internal static int HeightResolution(int samples)
        {
            if (samples <= HeightResolutions[0]) return HeightResolutions[0];
            foreach (int resolution in HeightResolutions)
                if (resolution >= samples) return resolution;
            return HeightResolutions[HeightResolutions.Length - 1];
        }

        internal static int AlphamapResolution(int texels)
        {
            int value = 16;
            while (value < texels && value < 4096) value *= 2;
            return value;
        }

        internal static void OverlayWeights(float[] coverage, int count, float[] weights)
        {
            if (coverage == null || weights == null || count < 1 || coverage.Length < count || weights.Length < count)
                throw new ArgumentException("Overlay weight buffers must match.");
            float remain = 1f;
            for (int i = count - 1; i >= 1; i--)
            {
                float mask = Mathf.Clamp01(coverage[i]);
                weights[i] = remain * mask;
                remain *= 1f - mask;
            }

            weights[0] = remain;
        }

        internal static Vector2 TileSize(float uScale, float vScale, float width, float length)
        {
            return new Vector2(TileExtent(uScale, width), TileExtent(vScale, length));
        }

        internal static Vector2 TileOffset(float uScale, float vScale, float originX, float originZ)
        {
            return new Vector2(originX * uScale, originZ * vScale);
        }

        internal static GameObject Build(
            TerrainDocument terrain, int sector, Dictionary<long, TerrainBlock> blocks, TerrainMasks masks,
            Func<int, Texture2D> groundTexture, Func<int, bool> flipTextureV, Shader shader,
            string sectorFolder, Dictionary<string, Texture2D> layerBindings, List<string> warnings,
            out int visibleAreas, out int hiddenAreas)
        {
            visibleAreas = 0;
            hiddenAreas = 0;
            int areasPerSide = terrain.AreasPerSubSide;
            int sectorRow = sector / terrain.SubColumns;
            int sectorColumn = sector % terrain.SubColumns;
            float sectorSize = terrain.SubGrid * terrain.GridSize;
            float areaSize = sectorSize / areasPerSide;
            float originX = -terrain.Width * 0.5f + sectorColumn * sectorSize;
            float originZ = terrain.Length * 0.5f - (sectorRow + 1) * sectorSize;
            var sub = terrain.Subs[sector];
            GetHeightBounds(terrain, out float minHeight, out float maxHeight);

            int samples = terrain.SubGrid + 1;
            int resolution = HeightResolution(samples);
            if (resolution != samples)
                warnings.Add(sub.Name + ": Unity Terrain heightmap is " + resolution +
                    " samples; source grid is " + samples + ".");

            var sampled = new float[resolution, resolution];
            for (int z = 0; z < resolution; z++)
                for (int x = 0; x < resolution; x++)
                {
                    float sourceColumn = x * (samples - 1) / (float)(resolution - 1);
                    float sourceRowFromSouth = z * (samples - 1) / (float)(resolution - 1);
                    sampled[z, x] = SampleHeight(terrain, blocks, sectorRow, sectorColumn,
                        (samples - 1) - sourceRowFromSouth, sourceColumn);
                    minHeight = Mathf.Min(minHeight, sampled[z, x]);
                    maxHeight = Mathf.Max(maxHeight, sampled[z, x]);
                }

            float range = maxHeight - minHeight;
            if (range < 1e-4f) range = 1f;
            var heights = new float[resolution, resolution];
            for (int z = 0; z < resolution; z++)
                for (int x = 0; x < resolution; x++)
                    heights[z, x] = Mathf.Clamp01((sampled[z, x] - minHeight) / range);

            bool[,] holes = BuildHoles(terrain, blocks, sectorRow, sectorColumn, resolution, out visibleAreas, out hiddenAreas);
            if (visibleAreas == 0)
                return null;

            int areaCells = (resolution - 1) / areasPerSide;
            int areaResolution = areaCells + 1;
            if ((resolution - 1) % areasPerSide != 0 || Array.IndexOf(HeightResolutions, areaResolution) < 0)
            {
                warnings.Add(sub.Name + ": cannot split a " + resolution + " heightmap into " + areasPerSide + " areas.");
                return null;
            }

            AngelicaAssetFolders.Ensure(sectorFolder);
            DeleteAssetIfExists(sectorFolder + "/Terrain.asset");

            var areaLayers = new List<int>[areasPerSide * areasPerSide];
            var sectorLayers = new SortedSet<int>();
            for (int area = 0; area < areaLayers.Length; area++)
            {
                areaLayers[area] = AreaLayerIndices(masks, area);
                foreach (int layer in areaLayers[area]) sectorLayers.Add(layer);
            }

            var layerAssets = SaveLayers(sectorFolder, terrain, masks, sectorLayers, groundTexture, flipTextureV,
                originX, originZ, sectorSize, layerBindings, warnings);
            var material = AssetDatabase.LoadAssetAtPath<Material>(sectorFolder + "/Terrain.mat");
            if (material == null)
            {
                material = new Material(shader != null ? shader : Shader.Find("Hidden/InternalErrorShader"))
                {
                    name = "Terrain"
                };
                AssetDatabase.CreateAsset(material, sectorFolder + "/Terrain.mat");
            }
            else if (shader != null)
                material.shader = shader;
            if (material != null)
                EditorUtility.SetDirty(material);

            var sectorObject = new GameObject(sub.Name);
            sectorObject.transform.position = new Vector3(originX, minHeight, originZ);
            var areaTerrains = new Terrain[areasPerSide, areasPerSide];
            var terrainDataPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int areaRow = 0; areaRow < areasPerSide; areaRow++)
                for (int areaColumn = 0; areaColumn < areasPerSide; areaColumn++)
                {
                    int area = areaRow * areasPerSide + areaColumn;
                    int z0 = (areasPerSide - 1 - areaRow) * areaCells;
                    int x0 = areaColumn * areaCells;
                    var areaHoles = new bool[areaCells, areaCells];
                    bool visible = false;
                    for (int y = 0; y < areaCells; y++)
                        for (int x = 0; x < areaCells; x++)
                        {
                            areaHoles[y, x] = holes[z0 + y, x0 + x];
                            if (areaHoles[y, x]) visible = true;
                        }

                    if (!visible)
                        continue;

                    var areaHeights = new float[areaResolution, areaResolution];
                    for (int z = 0; z < areaResolution; z++)
                        for (int x = 0; x < areaResolution; x++)
                            areaHeights[z, x] = heights[z0 + z, x0 + x];

                    var channels = ChannelIndices(areaLayers[area], sub.Name, areaRow, areaColumn, warnings);
                    var alphamaps = BuildAreaAlphamaps(masks, area, areasPerSide, channels, out int alphaResolution);
                    var layersForArea = channels.ConvertAll(index => layerAssets[index]).ToArray();

                    string name = "Area_" + areaRow.ToString("D2") + "_" + areaColumn.ToString("D2");
                    string dataPath = sectorFolder + "/" + name + ".asset";
                    var data = LoadOrCreate<TerrainData>(dataPath);
                    terrainDataPaths.Add(dataPath);
                    data.heightmapResolution = areaResolution;
                    data.size = new Vector3(areaSize, range, areaSize);
                    data.terrainLayers = layersForArea;
                    data.alphamapResolution = alphaResolution;
                    data.SetAlphamaps(0, 0, alphamaps);
                    ApplyHoles(data, areaHoles, sub.Name + " " + name);
                    data.SetHeights(0, 0, areaHeights);
                    EditorUtility.SetDirty(data);

                    var areaObject = new GameObject(name);
                    areaObject.transform.SetParent(sectorObject.transform, false);
                    areaObject.transform.localPosition = new Vector3(areaColumn * areaSize, 0f, (areasPerSide - 1 - areaRow) * areaSize);
                    var component = areaObject.AddComponent<Terrain>();
                    component.terrainData = data;
                    component.materialTemplate = shader != null ? material : null;
                    component.allowAutoConnect = true;
                    areaObject.AddComponent<TerrainCollider>().terrainData = data;
                    areaTerrains[areaRow, areaColumn] = component;
                }

            for (int r = 0; r < areasPerSide; r++)
                for (int c = 0; c < areasPerSide; c++)
                {
                    var current = areaTerrains[r, c];
                    if (current == null) continue;
                    var left = c > 0 ? areaTerrains[r, c - 1] : null;
                    var top = r > 0 ? areaTerrains[r - 1, c] : null;
                    var right = c + 1 < areasPerSide ? areaTerrains[r, c + 1] : null;
                    var bottom = r + 1 < areasPerSide ? areaTerrains[r + 1, c] : null;
                    current.SetNeighbors(left, top, right, bottom);
                }

            // CreateAsset persists an empty TerrainData shell. Heights, holes, alphamaps and
            // layer tiles live only in memory until a save, so a crash before the caller's
            // final SaveAssets leaves every area flat.
            if (!GameDataAssetBatch.IsActive)
                AssetDatabase.SaveAssets();
            DeleteObsoleteAreaAssets(sectorFolder, terrainDataPaths);
            return sectorObject;
        }

        // One shared height envelope across all sub-terrains so every area Terrain has the
        // same Y origin and size.y, which Unity requires for auto-connect across sector borders.
        private static void GetHeightBounds(TerrainDocument terrain, out float minHeight, out float maxHeight)
        {
            minHeight = float.MaxValue;
            maxHeight = float.MinValue;
            if (terrain?.Subs != null)
            {
                foreach (var item in terrain.Subs)
                {
                    if (item == null) continue;
                    float lo = Mathf.Min(item.MinHeight, item.MaxHeight);
                    float hi = Mathf.Max(item.MinHeight, item.MaxHeight);
                    if (lo < minHeight) minHeight = lo;
                    if (hi > maxHeight) maxHeight = hi;
                }
            }

            if (minHeight > maxHeight)
            {
                minHeight = 0f;
                maxHeight = 1f;
            }
        }

        // Layers used by one mask area, in overlay order. Base layer first.
        private static List<int> AreaLayerIndices(TerrainMasks masks, int area)
        {
            var result = new List<int>();
            foreach (var entry in Entries(masks, area))
                if (!result.Contains(entry.LayerIndex)) result.Add(entry.LayerIndex);
            return result;
        }

        // Keeps the first eight layers of an area, in order. Source data never exceeds eight per
        // area (the client renders them in passes of three); any extra layer is folded into the
        // strongest kept layer per pixel in BuildAreaAlphamaps.
        private static List<int> ChannelIndices(List<int> layers, string sectorName, int areaRow, int areaColumn, List<string> warnings)
        {
            if (layers.Count <= MaxLayersPerTerrain) return layers;
            warnings.Add(sectorName + " area " + areaRow + "," + areaColumn + ": " + layers.Count +
                " layers; only " + MaxLayersPerTerrain + " are kept per Terrain.");
            return layers.GetRange(0, MaxLayersPerTerrain);
        }

        private static TerrainAreaLayer[] Entries(TerrainMasks masks, int area)
        {
            var entries = masks?.Areas != null && area >= 0 && area < masks.Areas.Length ? masks.Areas[area] : null;
            if (entries == null || entries.Length == 0)
                return new[] { new TerrainAreaLayer { LayerIndex = 0 } };
            return entries;
        }

        private static float[,,] BuildAreaAlphamaps(
            TerrainMasks masks, int area, int areasPerSide, List<int> channels, out int resolution)
        {
            var entries = Entries(masks, area);
            int maskSize = 1;
            for (int i = 0; i < entries.Length; i++)
                maskSize = Math.Max(maskSize, TerrainAssetImporter.ResolveLayer(masks, entries[i].LayerIndex).MaskSize);
            resolution = AlphamapResolution(maskSize);

            int count = channels.Count;
            var alphamaps = new float[resolution, resolution, count];
            var coverage = new float[entries.Length];
            var weights = new float[entries.Length];
            var slots = new int[entries.Length];
            for (int i = 0; i < entries.Length; i++)
                slots[i] = channels.IndexOf(entries[i].LayerIndex);

            for (int y = 0; y < resolution; y++)
                for (int x = 0; x < resolution; x++)
                {
                    float u = (x + 0.5f) / resolution;
                    float rowFromNorth = 1f - (y + 0.5f) / resolution;
                    for (int i = 1; i < entries.Length; i++)
                    {
                        var layer = TerrainAssetImporter.ResolveLayer(masks, entries[i].LayerIndex);
                        coverage[i] = SampleMask(entries[i].Mask, layer.MaskSize, u, rowFromNorth);
                    }
                    coverage[0] = 1f;

                    OverlayWeights(coverage, entries.Length, weights);
                    float dropped = 0f;
                    for (int i = 0; i < entries.Length; i++)
                    {
                        if (slots[i] >= 0) alphamaps[y, x, slots[i]] += weights[i];
                        else dropped += weights[i];
                    }

                    if (dropped > 0f && count > 0)
                    {
                        int best = 0;
                        for (int c = 1; c < count; c++)
                            if (alphamaps[y, x, c] > alphamaps[y, x, best]) best = c;
                        alphamaps[y, x, best] += dropped;
                    }
                }

            return alphamaps;
        }

        private static float SampleMask(byte[] mask, int size, float areaU, float areaVFromNorth)
        {
            if (mask == null || size <= 0 || mask.Length != size * size) return 0f;
            float x = Mathf.Clamp(areaU * size - 0.5f, 0f, size - 1f);
            float y = Mathf.Clamp(areaVFromNorth * size - 0.5f, 0f, size - 1f);
            int x0 = Mathf.FloorToInt(x);
            int y0 = Mathf.FloorToInt(y);
            int x1 = Math.Min(x0 + 1, size - 1);
            int y1 = Math.Min(y0 + 1, size - 1);
            float tx = x - x0;
            float ty = y - y0;
            float v00 = mask[y0 * size + x0] / 255f;
            float v10 = mask[y0 * size + x1] / 255f;
            float v01 = mask[y1 * size + x0] / 255f;
            float v11 = mask[y1 * size + x1] / 255f;
            return Mathf.Lerp(Mathf.Lerp(v00, v10, tx), Mathf.Lerp(v01, v11, tx), ty);
        }

        private static bool[,] BuildHoles(
            TerrainDocument terrain, Dictionary<long, TerrainBlock> blocks, int sectorRow, int sectorColumn,
            int heightResolution, out int visibleAreas, out int hiddenAreas)
        {
            visibleAreas = 0;
            hiddenAreas = 0;
            int quads = heightResolution - 1;
            var holes = new bool[quads, quads];
            for (int y = 0; y < quads; y++)
                for (int x = 0; x < quads; x++)
                    holes[y, x] = true;
            int areasPerSide = terrain.AreasPerSubSide;
            for (int areaRow = 0; areaRow < areasPerSide; areaRow++)
                for (int areaColumn = 0; areaColumn < areasPerSide; areaColumn++)
                {
                    bool areaVisible = false;
                    for (int blockRow = 0; blockRow < terrain.MaskBlock; blockRow++)
                        for (int blockColumn = 0; blockColumn < terrain.MaskBlock; blockColumn++)
                        {
                            int worldBlockRow = (sectorRow * areasPerSide + areaRow) * terrain.MaskBlock + blockRow;
                            int worldBlockColumn = (sectorColumn * areasPerSide + areaColumn) * terrain.MaskBlock + blockColumn;
                            bool render = !blocks.TryGetValue(TerrainBlock.Key(worldBlockRow, worldBlockColumn), out var block) || !block.NoRender;
                            if (render) areaVisible = true;
                            FillBlockHoles(holes, terrain, sectorRow, sectorColumn, worldBlockRow, worldBlockColumn, render);
                        }

                    if (areaVisible) visibleAreas++;
                    else hiddenAreas++;
                }

            return holes;
        }

        private static void FillBlockHoles(
            bool[,] holes, TerrainDocument terrain, int sectorRow, int sectorColumn,
            int worldBlockRow, int worldBlockColumn, bool render)
        {
            int quads = holes.GetLength(0);
            int sourceQuads = terrain.SubGrid;
            int blockOriginRow = worldBlockRow * terrain.BlockGrid - sectorRow * terrain.SubGrid;
            int blockOriginColumn = worldBlockColumn * terrain.BlockGrid - sectorColumn * terrain.SubGrid;
            for (int localRow = 0; localRow < terrain.BlockGrid; localRow++)
                for (int localColumn = 0; localColumn < terrain.BlockGrid; localColumn++)
                {
                    int sourceRow = blockOriginRow + localRow;
                    int sourceColumn = blockOriginColumn + localColumn;
                    if (sourceRow < 0 || sourceColumn < 0 || sourceRow >= sourceQuads || sourceColumn >= sourceQuads)
                        continue;
                    int southRow = sourceQuads - 1 - sourceRow;
                    int x0 = sourceColumn * quads / sourceQuads;
                    int x1 = (sourceColumn + 1) * quads / sourceQuads;
                    int y0 = southRow * quads / sourceQuads;
                    int y1 = (southRow + 1) * quads / sourceQuads;
                    for (int y = y0; y < y1; y++)
                        for (int x = x0; x < x1; x++)
                            holes[y, x] = render;
                }
        }

        private static void ApplyHoles(TerrainData data, bool[,] holes, string name)
        {
            try
            {
                data.SetHoles(0, 0, holes);
            }
            catch (ArgumentException e)
            {
                throw new InvalidOperationException(
                    name + ": SetHoles(" + holes.GetLength(0) + "x" + holes.GetLength(1) +
                    ") on TerrainData heightmapResolution=" + data.heightmapResolution +
                    " size=" + data.size + " path=" + AssetDatabase.GetAssetPath(data), e);
            }
        }

        private static float SampleHeight(
            TerrainDocument terrain, Dictionary<long, TerrainBlock> blocks,
            int sectorRow, int sectorColumn, float sourceRow, float sourceColumn)
        {
            int max = terrain.SubGrid;
            sourceRow = Mathf.Clamp(sourceRow, 0f, max);
            sourceColumn = Mathf.Clamp(sourceColumn, 0f, max);
            int row0 = Mathf.FloorToInt(sourceRow);
            int column0 = Mathf.FloorToInt(sourceColumn);
            int row1 = Math.Min(row0 + 1, max);
            int column1 = Math.Min(column0 + 1, max);
            float rowT = sourceRow - row0;
            float columnT = sourceColumn - column0;
            float h00 = VertexHeight(terrain, blocks, sectorRow, sectorColumn, row0, column0);
            float h10 = VertexHeight(terrain, blocks, sectorRow, sectorColumn, row0, column1);
            float h01 = VertexHeight(terrain, blocks, sectorRow, sectorColumn, row1, column0);
            float h11 = VertexHeight(terrain, blocks, sectorRow, sectorColumn, row1, column1);
            return Mathf.Lerp(Mathf.Lerp(h00, h10, columnT), Mathf.Lerp(h01, h11, columnT), rowT);
        }

        private static float VertexHeight(
            TerrainDocument terrain, Dictionary<long, TerrainBlock> blocks,
            int sectorRow, int sectorColumn, int row, int column)
        {
            int worldRow = sectorRow * terrain.SubGrid + row;
            int worldColumn = sectorColumn * terrain.SubGrid + column;
            // Block files are per sub-terrain. The last vertex row/column of a sector lies on
            // the next sub-terrain's first block, which is not in this sector's dictionary.
            // Clamp into this sector and read the shared edge vertex of its last block, exactly
            // like the client renders each block's own (BlockGrid + 1) vertices.
            int blocksPerSide = terrain.SubGrid / terrain.BlockGrid;
            int blockRow = Mathf.Clamp(worldRow / terrain.BlockGrid,
                sectorRow * blocksPerSide, (sectorRow + 1) * blocksPerSide - 1);
            int blockColumn = Mathf.Clamp(worldColumn / terrain.BlockGrid,
                sectorColumn * blocksPerSide, (sectorColumn + 1) * blocksPerSide - 1);
            if (!blocks.TryGetValue(TerrainBlock.Key(blockRow, blockColumn), out var block))
                return 0f;
            int localRow = worldRow - blockRow * terrain.BlockGrid;
            int localColumn = worldColumn - blockColumn * terrain.BlockGrid;
            int vertex = localRow * (terrain.BlockGrid + 1) + localColumn;
            return vertex >= 0 && vertex < block.Heights.Length ? block.Heights[vertex] : 0f;
        }

        private static Dictionary<int, UnityTerrainLayer> SaveLayers(
            string folder, TerrainDocument terrain, TerrainMasks masks, IEnumerable<int> layerIndices,
            Func<int, Texture2D> groundTexture, Func<int, bool> flipTextureV,
            float originX, float originZ, float sectorSize,
            Dictionary<string, Texture2D> layerBindings, List<string> warnings)
        {
            string layerFolder = folder + "/Layers";
            AngelicaAssetFolders.Ensure(layerFolder);
            var layers = new Dictionary<int, UnityTerrainLayer>();
            foreach (int layerIndex in layerIndices)
            {
                var source = TerrainAssetImporter.ResolveLayer(masks, layerIndex);
                int textureIndex = TerrainAssetImporter.ClampTextureIndex(source.TextureIndex, terrain.Textures.Length);
                bool flipV = flipTextureV != null && flipTextureV(textureIndex);
                float uScale = source.UScale;
                float vScale = flipV ? -source.VScale : source.VScale;
                string assetName = "Layer_" + layerIndex.ToString("D2");
                string layerPath = layerFolder + "/" + assetName + ".terrainlayer";
                var layer = LoadOrCreate<UnityTerrainLayer>(layerPath);
                var texture = groundTexture(textureIndex);
                layer.diffuseTexture = texture;
                string textureName = texture != null ? texture.name : null;
                if (string.IsNullOrWhiteSpace(textureName) && textureIndex < terrain.Textures.Length)
                    textureName = Path.GetFileNameWithoutExtension(terrain.Textures[textureIndex]?.Replace('\\', '/'));
                layer.name = string.IsNullOrWhiteSpace(textureName) ? assetName : textureName;
                if (texture != null)
                {
                    if (layerBindings != null) layerBindings[layerPath] = texture;
                }
                else
                    warnings.Add("Ground texture " + textureIndex + " is null for " + assetName + ".");
                layer.tileSize = TileSize(uScale, vScale, sectorSize, sectorSize);
                layer.tileOffset = TileOffset(uScale, vScale, originX, originZ);
                if (source.Axis != 1)
                    warnings.Add("Terrain layer " + layerIndex + " projects on axis " + source.Axis +
                        "; Unity Terrain tiles it on XZ.");
                EditorUtility.SetDirty(layer);
                layers[layerIndex] = layer;
            }

            return layers;
        }

        private static float TileExtent(float scale, float fallback)
        {
            return Mathf.Abs(scale) < 1e-8f ? fallback : 1f / scale;
        }

        private static void DeleteAssetIfExists(string path)
        {
            if (AssetDatabase.LoadMainAssetAtPath(path) != null)
                AssetDatabase.DeleteAsset(path);
        }

        private static void DeleteObsoleteAreaAssets(string folder, HashSet<string> terrainDataPaths)
        {
            if (!AssetDatabase.IsValidFolder(folder)) return;
            var paths = new List<string>();
            foreach (string guid in AssetDatabase.FindAssets(string.Empty, new[] { folder }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (PathHasAreaPrefix(path) && !terrainDataPaths.Contains(path))
                    paths.Add(path);
            }

            if (paths.Count == 0) return;
            // One DeleteAsset refreshes the whole project. A sector can hold hundreds of
            // leftover area meshes, so delete them in a single editing batch.
            bool batch = !GameDataAssetBatch.IsActive;
            if (batch) AssetDatabase.StartAssetEditing();
            try
            {
                var failed = new List<string>();
                AssetDatabase.DeleteAssets(paths.ToArray(), failed);
                for (int i = 0; i < failed.Count; i++)
                    Debug.LogWarning("Could not remove obsolete terrain area asset: " + failed[i]);
            }
            finally
            {
                if (batch) AssetDatabase.StopAssetEditing();
            }
        }

        private static bool PathHasAreaPrefix(string path)
        {
            string name = System.IO.Path.GetFileName(path);
            return name.StartsWith("Area_", StringComparison.OrdinalIgnoreCase);
        }

        private static T LoadOrCreate<T>(string path) where T : UnityEngine.Object
        {
            var existing = AssetDatabase.LoadAssetAtPath<T>(path);
            if (existing != null) return existing;
            var created = (T)Activator.CreateInstance(typeof(T));
            created.name = System.IO.Path.GetFileNameWithoutExtension(path);
            AngelicaAssetFolders.Ensure(System.IO.Path.GetDirectoryName(path)?.Replace('\\', '/'));
            AssetDatabase.CreateAsset(created, path);
            return created;
        }
    }
}
