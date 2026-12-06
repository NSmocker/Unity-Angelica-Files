using System;
using System.IO;
using System.Text;
using NUnit.Framework;
using SilverEcho.ForsakenWorld.Editor;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace SilverEcho.ForsakenWorld.Tests
{
    public sealed class LitModelFbxRebuildTests
    {
        [Test]
        public void ProjectBmdDeletionRejectsPathsOutsideTheUnityProject()
        {
            string outside = Path.Combine(Path.GetTempPath(), "keep-" + Guid.NewGuid().ToString("N") + ".bmd");
            File.WriteAllBytes(outside, new byte[] { 1, 2, 3 });
            try
            {
                Assert.IsFalse(LitModelFbxExporter.IsDeletableProjectBmd(outside));
                Assert.IsFalse(LitModelFbxExporter.IsDeletableProjectBmd("Packages/com.example/model.bmd"));
                Assert.IsFalse(LitModelFbxExporter.IsDeletableProjectBmd("Assets/../" + Path.GetFileName(outside)));
                Assert.IsFalse(LitModelFbxExporter.IsDeletableProjectBmd("Assets/model.fbx"));
                Assert.AreEqual(0, LitModelFbxExporter.DeleteUnreferencedProjectBmds(new[] { outside }));
                Assert.IsTrue(File.Exists(outside));
                CollectionAssert.AreEqual(new byte[] { 1, 2, 3 }, File.ReadAllBytes(outside));
            }
            finally
            {
                if (File.Exists(outside))
                    File.Delete(outside);
            }
        }

        [Test]
        public void RebuildReplacesSectorBmdWithSharedFbxAndDeletesOnlyTheProjectCopy()
        {
            string folder = "Assets/FbxSectorRebuild_" + Guid.NewGuid().ToString("N");
            string bmdPath = folder + "/Models/model.bmd";
            string texturePath = folder + "/Building/textures/wall.tga";
            string sectorPath = folder + "/Map/Sectors/Sector_0000.prefab";
            string outside = Path.Combine(Path.GetTempPath(), "source-" + Guid.NewGuid().ToString("N") + ".bmd");
            var bytes = BmdWithTexture("Building/textures/wall.tga");
            File.WriteAllBytes(outside, bytes);
            try
            {
                Write(texturePath, TinyTga());
                Write(bmdPath, bytes);
                AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                var source = AssetDatabase.LoadAssetAtPath<GameObject>(bmdPath);
                Assert.IsNotNull(source, "BMD importer did not produce a model.");
                var texture = AssetDatabase.LoadAssetAtPath<Texture2D>(texturePath);
                Assert.AreSame(texture, source.GetComponent<MeshRenderer>().sharedMaterial.PipelineAlbedo());

                var root = new GameObject("Sector_0000");
                try
                {
                    var group = new GameObject("Main");
                    group.transform.SetParent(new GameObject("Buildings").transform, false);
                    group.transform.parent.SetParent(root.transform, false);
                    var instance = (GameObject)PrefabUtility.InstantiatePrefab(source, group.transform);
                    instance.name = "Wall";
                    instance.transform.localPosition = new Vector3(8f, 1f, 2f);
                    AngelicaAssetFolders.Ensure(Path.GetDirectoryName(sectorPath));
                    PrefabUtility.SaveAsPrefabAsset(root, sectorPath);
                }
                finally
                {
                    Object.DestroyImmediate(root);
                }

                var report = MapSectorFbxRebuild.Rebuild(new[] { sectorPath }, false);
                Assert.IsTrue(report.Ready, string.Join("\n", report.Errors));
                Assert.AreEqual(1, report.Models);
                Assert.AreEqual(1, report.Instances);
                Assert.AreEqual(1, report.DeletedBmds);
                Assert.IsNull(AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(bmdPath));
                Assert.IsTrue(File.Exists(outside));

                var sector = AssetDatabase.LoadAssetAtPath<GameObject>(sectorPath);
                var placed = sector.transform.Find("Buildings/Main/Wall");
                Assert.IsNotNull(placed);
                Assert.AreEqual(new Vector3(8f, 1f, 2f), placed.localPosition);
                var lit = placed.GetComponent<LitModelInstance>();
                Assert.IsNotNull(lit);
                Assert.IsNull(lit.SourceData);
                string modelPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(placed.gameObject);
                Assert.IsTrue(modelPath.EndsWith(".fbx", StringComparison.OrdinalIgnoreCase), modelPath);
                var material = placed.GetComponent<MeshRenderer>().sharedMaterial;
                Assert.IsFalse(LitModelPipelineMaterial.UsesAngelicaLitModel(material));
                Assert.AreSame(texture, material.PipelineAlbedo());

                var again = MapSectorFbxRebuild.Rebuild(new[] { sectorPath }, false);
                Assert.IsTrue(again.Ready, string.Join("\n", again.Errors));
                Assert.AreEqual(0, again.Models);
                Assert.AreEqual(0, again.Instances);
            }
            finally
            {
                AssetDatabase.DeleteAsset(folder);
                if (File.Exists(outside))
                    File.Delete(outside);
            }
        }

        private static byte[] BmdWithTexture(string texture)
        {
            var bytes = BmdParserTests.BuildBmd(true, false, BmdParser.MeshVersion04, twoSided: true);
            var offset = Encoding.ASCII.GetString(bytes).IndexOf("building/wall.dds", StringComparison.Ordinal);
            Assert.GreaterOrEqual(offset, 0);
            Array.Clear(bytes, offset, 256);
            Encoding.ASCII.GetBytes(texture).CopyTo(bytes, offset);
            return bytes;
        }

        private static byte[] TinyTga()
        {
            var texture = new byte[18 + 16];
            texture[2] = 2;
            texture[12] = texture[14] = 2;
            texture[16] = 32;
            texture[17] = 8;
            for (var i = 18; i < texture.Length; i++)
                texture[i] = 255;
            return texture;
        }

        private static void Write(string assetPath, byte[] bytes)
        {
            var absolute = AngelicaAssetFolders.AssetPathToAbsolute(assetPath);
            Directory.CreateDirectory(Path.GetDirectoryName(absolute));
            File.WriteAllBytes(absolute, bytes);
        }
    }
}
