using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityTerrainLayer = UnityEngine.TerrainLayer;

namespace SilverEcho.ForsakenWorld.Editor
{
    /// <summary>
    /// One Unity Terrain per sub-terrain. Layer tiles repeat in world XZ the way Loader B
    /// scales projected coordinates, and overlay masks become normalized alphamap weights.
    /// </summary>
    internal static class UnityTerrainSectorBuilder
    {
        private static readonly int[] HeightResolutions = { 33, 65, 129, 257, 513, 1025, 2049, 4097 };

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
            string sectorFolder, List<string> warnings, out int visibleAreas, out int hiddenAreas)
        {
            visibleAreas = 0;
            hiddenAreas = 0;
            int areasPerSide = terrain.AreasPerSubSide;
            int sectorRow = sector / terrain.SubColumns;
            int sectorColumn = sector % terrain.SubColumns;
            float sectorSize = terrain.SubGrid * terrain.GridSize;
            float originX = -terrain.Width * 0.5f + sectorColumn * sectorSize;
            float originZ = terrain.Length * 0.5f - (sectorRow + 1) * sectorSize;
            var sub = terrain.Subs[sector];
            float minHeight = sub.MinHeight;
            float maxHeight = sub.MaxHeight;
            if (maxHeight < minHeight)
            {
                float swap = minHeight;
                minHeight = maxHeight;
                maxHeight = swap;
            }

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

            var slots = CollectLayers(masks);
            int maskSize = MaxMaskSize(masks, slots);
            int alphaResolution = AlphamapResolution(Math.Max(1, areasPerSide * maskSize));
            var alphamaps = BuildAlphamaps(terrain, sectorRow, sectorColumn, masks, slots, alphaResolution);
            bool[,] holes = BuildHoles(terrain, blocks, sectorRow, sectorColumn, resolution, out visibleAreas, out hiddenAreas);
            if (visibleAreas == 0)
                return null;

            AngelicaAssetFolders.Ensure(sectorFolder);
            DeleteObsoleteAreaAssets(sectorFolder);
            var data = LoadOrCreate<TerrainData>(sectorFolder + "/Terrain.asset");
            data.heightmapResolution = resolution;
            resolution = data.heightmapResolution;
            if (heights.GetLength(0) != resolution)
                heights = Resample(heights, resolution);
            data.size = new Vector3(sectorSize, range, sectorSize);
            data.terrainLayers = SaveLayers(sectorFolder, terrain, masks, slots, groundTexture, flipTextureV,
                originX, originZ, sectorSize, warnings);
            data.alphamapResolution = alphaResolution;
            if (alphamaps.GetLength(0) != data.alphamapResolution)
                alphamaps = ResampleAlphamaps(alphamaps, data.alphamapResolution);
            if (data.alphamapLayers == slots.Count)
                data.SetAlphamaps(0, 0, alphamaps);
            else
                warnings.Add(sub.Name + ": Unity accepted " + data.alphamapLayers +
                    " terrain layers, source uses " + slots.Count + ".");
            if (holes.GetLength(0) != resolution - 1)
                holes = ResampleHoles(holes, resolution - 1);
            data.SetHoles(0, 0, holes);
            data.SetHeights(0, 0, heights);
            EditorUtility.SetDirty(data);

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
            // CreateAsset persists an empty TerrainData shell. Heights, holes, alphamaps and
            // layer tiles live only in memory until a save, so a crash before the caller's
            // final SaveAssets leaves every sector flat.
            if (!GameDataAssetBatch.IsActive)
                AssetDatabase.SaveAssets();
            var terrainObject = new GameObject(sub.Name);
            terrainObject.transform.position = new Vector3(originX, minHeight, originZ);
            var component = terrainObject.AddComponent<Terrain>();
            component.terrainData = data;
            component.materialTemplate = shader != null ? material : null;
            terrainObject.AddComponent<TerrainCollider>().terrainData = data;
            return terrainObject;
        }

        private static List<int> CollectLayers(TerrainMasks masks)
        {
            var slots = new List<int>();
            int areas = masks?.Areas?.Length ?? 0;
            for (int area = 0; area < areas; area++)
            {
                var entries = Entries(masks, area);
                for (int i = 0; i < entries.Length; i++)
                    if (!slots.Contains(entries[i].LayerIndex))
                        slots.Add(entries[i].LayerIndex);
            }

            if (slots.Count == 0) slots.Add(0);
            return slots;
        }

        private static TerrainAreaLayer[] Entries(TerrainMasks masks, int area)
        {
            var entries = masks?.Areas != null && area >= 0 && area < masks.Areas.Length ? masks.Areas[area] : null;
            if (entries == null || entries.Length == 0)
                return new[] { new TerrainAreaLayer { LayerIndex = 0 } };
            return entries;
        }

        private static int MaxMaskSize(TerrainMasks masks, List<int> slots)
        {
            int size = 1;
            for (int i = 0; i < slots.Count; i++)
                size = Math.Max(size, TerrainAssetImporter.ResolveLayer(masks, slots[i]).MaskSize);
            return size;
        }

        private static float[,,] BuildAlphamaps(
            TerrainDocument terrain, int sectorRow, int sectorColumn, TerrainMasks masks,
            List<int> slots, int resolution)
        {
            int areasPerSide = terrain.AreasPerSubSide;
            var alphamaps = new float[resolution, resolution, slots.Count];
            var coverage = new float[16];
            var weights = new float[16];
            for (int y = 0; y < resolution; y++)
                for (int x = 0; x < resolution; x++)
                {
                    float u = (x + 0.5f) / resolution;
                    float v = (y + 0.5f) / resolution;
                    float column = Mathf.Min(u * areasPerSide, areasPerSide - 0.0001f);
                    float rowFromNorth = Mathf.Min((1f - v) * areasPerSide, areasPerSide - 0.0001f);
                    int localColumn = Mathf.FloorToInt(column);
                    int localRow = Mathf.FloorToInt(rowFromNorth);
                    int area = localRow * areasPerSide + localColumn;
                    var entries = Entries(masks, area);
                    if (coverage.Length < entries.Length)
                    {
                        coverage = new float[entries.Length];
                        weights = new float[entries.Length];
                    }

                    for (int i = 0; i < entries.Length; i++)
                    {
                        if (i == 0)
                        {
                            coverage[i] = 1f;
                            continue;
                        }

                        var layer = TerrainAssetImporter.ResolveLayer(masks, entries[i].LayerIndex);
                        coverage[i] = SampleMask(entries[i].Mask, layer.MaskSize, column - localColumn, rowFromNorth - localRow);
                    }

                    OverlayWeights(coverage, entries.Length, weights);
                    for (int i = 0; i < slots.Count; i++) alphamaps[y, x, i] = 0f;
                    for (int i = 0; i < entries.Length; i++)
                    {
                        int slot = slots.IndexOf(entries[i].LayerIndex);
                        if (slot >= 0) alphamaps[y, x, slot] += weights[i];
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
            int blockRow = Math.Min(worldRow / terrain.BlockGrid, terrain.BlockRows - 1);
            int blockColumn = Math.Min(worldColumn / terrain.BlockGrid, terrain.BlockColumns - 1);
            if (!blocks.TryGetValue(TerrainBlock.Key(blockRow, blockColumn), out var block))
                return 0f;
            int localRow = worldRow - blockRow * terrain.BlockGrid;
            int localColumn = worldColumn - blockColumn * terrain.BlockGrid;
            int vertex = localRow * (terrain.BlockGrid + 1) + localColumn;
            return vertex >= 0 && vertex < block.Heights.Length ? block.Heights[vertex] : 0f;
        }

        private static UnityTerrainLayer[] SaveLayers(
            string folder, TerrainDocument terrain, TerrainMasks masks, List<int> slots,
            Func<int, Texture2D> groundTexture, Func<int, bool> flipTextureV,
            float originX, float originZ, float sectorSize, List<string> warnings)
        {
            string layerFolder = folder + "/Layers";
            AngelicaAssetFolders.Ensure(layerFolder);
            var layers = new UnityTerrainLayer[slots.Count];
            for (int i = 0; i < slots.Count; i++)
            {
                var source = TerrainAssetImporter.ResolveLayer(masks, slots[i]);
                int textureIndex = TerrainAssetImporter.ClampTextureIndex(source.TextureIndex, terrain.Textures.Length);
                bool flipV = flipTextureV != null && flipTextureV(textureIndex);
                float uScale = source.UScale;
                float vScale = flipV ? -source.VScale : source.VScale;
                var layer = LoadOrCreate<UnityTerrainLayer>(layerFolder + "/Layer_" + i.ToString("D2") + ".terrainlayer");
                layer.diffuseTexture = groundTexture(textureIndex);
                layer.tileSize = TileSize(uScale, vScale, sectorSize, sectorSize);
                layer.tileOffset = TileOffset(uScale, vScale, originX, originZ);
                if (source.Axis != 1)
                    warnings.Add("Terrain layer " + slots[i] + " projects on axis " + source.Axis +
                        "; Unity Terrain tiles it on XZ.");
                EditorUtility.SetDirty(layer);
                layers[i] = layer;
            }

            return layers;
        }

        private static float[,] Resample(float[,] source, int resolution)
        {
            int sourceResolution = source.GetLength(0);
            var result = new float[resolution, resolution];
            for (int z = 0; z < resolution; z++)
                for (int x = 0; x < resolution; x++)
                {
                    float u = x * (sourceResolution - 1) / (float)(resolution - 1);
                    float v = z * (sourceResolution - 1) / (float)(resolution - 1);
                    result[z, x] = Bilinear(source, u, v);
                }

            return result;
        }

        private static float Bilinear(float[,] source, float x, float v)
        {
            int max = source.GetLength(0) - 1;
            int x0 = Mathf.Clamp(Mathf.FloorToInt(x), 0, max);
            int v0 = Mathf.Clamp(Mathf.FloorToInt(v), 0, max);
            int x1 = Math.Min(x0 + 1, max);
            int v1 = Math.Min(v0 + 1, max);
            float tx = x - x0;
            float tv = v - v0;
            return Mathf.Lerp(Mathf.Lerp(source[v0, x0], source[v0, x1], tx),
                Mathf.Lerp(source[v1, x0], source[v1, x1], tx), tv);
        }

        private static float[,,] ResampleAlphamaps(float[,,] source, int resolution)
        {
            int layers = source.GetLength(2);
            var result = new float[resolution, resolution, layers];
            int sourceResolution = source.GetLength(0);
            for (int y = 0; y < resolution; y++)
                for (int x = 0; x < resolution; x++)
                {
                    int sy = Mathf.Clamp(y * sourceResolution / resolution, 0, sourceResolution - 1);
                    int sx = Mathf.Clamp(x * sourceResolution / resolution, 0, sourceResolution - 1);
                    for (int layer = 0; layer < layers; layer++)
                        result[y, x, layer] = source[sy, sx, layer];
                }

            return result;
        }

        private static bool[,] ResampleHoles(bool[,] source, int resolution)
        {
            var result = new bool[resolution, resolution];
            int sourceResolution = source.GetLength(0);
            for (int y = 0; y < resolution; y++)
                for (int x = 0; x < resolution; x++)
                {
                    int sy = Mathf.Clamp(y * sourceResolution / Math.Max(1, resolution), 0, sourceResolution - 1);
                    int sx = Mathf.Clamp(x * sourceResolution / Math.Max(1, resolution), 0, sourceResolution - 1);
                    result[y, x] = source[sy, sx];
                }

            return result;
        }

        private static float TileExtent(float scale, float fallback)
        {
            return Mathf.Abs(scale) < 1e-8f ? fallback : 1f / scale;
        }

        private static void DeleteObsoleteAreaAssets(string folder)
        {
            if (!AssetDatabase.IsValidFolder(folder)) return;
            var paths = new List<string>();
            foreach (string guid in AssetDatabase.FindAssets(string.Empty, new[] { folder }))
            {
                string path = AssetDatabase.GUIDToAssetPath(guid);
                if (PathHasAreaPrefix(path))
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
