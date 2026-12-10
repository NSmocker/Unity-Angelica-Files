using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;
using SilverEcho.ForsakenWorld.Editor;
using UnityEditor;
using UnityEditor.Animations;
using UnityEngine;

namespace SilverEcho.ForsakenWorld.Tests
{
    public sealed class AssembledModelAssetExporterTests
    {
        [Test]
        public void MeshAndPrefabPathsMatchGodotSuffixConvention()
        {
            Assert.AreEqual(
                "Assets/ForsakenWorld/Imported/Meshes/models/npc/Body_mesh.asset",
                AssembledModelAssetExporter.GetMeshAssetPath("models/npc/Body.ski"));
            Assert.AreEqual(
                "Assets/ForsakenWorld/Imported/Models/models/npc/Guard_model.prefab",
                AssembledModelAssetExporter.GetPrefabAssetPath("models/npc/Guard.smd", fromEcm: false));
            Assert.AreEqual(
                "Assets/ForsakenWorld/Imported/ECM/models/npc/Guard.prefab",
                AssembledModelAssetExporter.GetPrefabAssetPath("models/npc/Guard.ecm", fromEcm: true));
            Assert.AreEqual(
                "Assets/ForsakenWorld/Imported/Animations/models/npc/Guard/Run.anim",
                AssembledModelAssetExporter.GetAnimationClipAssetPath("models/npc/Guard.smd", "Run"));
        }

        [Test]
        public void ExportWritesPrefabAndMeshThroughAssetDatabase()
        {
            var testPath = "__tests/" + System.Guid.NewGuid().ToString("N");
            var decoder = new GfxTextDecoder(() => Encoding.GetEncoding(28591));
            var ski = new SkiParser(decoder).Parse(
                SkiParserTests.BuildFixture(),
                "models/npc/Body.ski");
            var smd = new SmdParser(decoder).Parse(SmdParserTests.BuildFixture());
            var bon = new BonParser(decoder).Parse(BonParserTests.BuildFixture());
            var model = new ModelAssembler().Assemble(
                smd,
                testPath + "/Guard.smd",
                bon,
                "models/npc/Skeleton.bon",
                new[] { ski },
                new[] { testPath + "/Body.ski" });
            Assert.IsTrue(model.IsValid);

            // Minimal temp index so texture import reports missing rather than throwing.
            var root = Path.Combine(Path.GetTempPath(), "ForsakenPrefabExport", System.Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                var index = new GameDataIndex(root);
                index.Scan();
                var result = AssembledModelAssetExporter.Export(
                    model,
                    index,
                    testPath + "/Guard.smd",
                    fromEcm: false,
                    rootName: "Guard");

                if (!result.Succeeded)
                    Assert.Fail(result.Error ?? "(export failed with empty error)");
                Assert.IsTrue(string.IsNullOrEmpty(result.Error));
                Assert.AreEqual(
                    AssembledModelAssetExporter.GetPrefabAssetPath(testPath + "/Guard.smd", false),
                    result.PrefabPath);
                Assert.Greater(result.MeshPaths.Count, 0);
                Assert.IsTrue(result.PrefabCreated || result.PrefabUpdated);
                Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<GameObject>(result.PrefabPath));
                foreach (var meshPath in result.MeshPaths)
                    Assert.IsNotNull(AssetDatabase.LoadAssetAtPath<Mesh>(meshPath));
            }
            finally
            {
                foreach (var category in new[] { "Models", "Meshes", "Materials", "Animations" })
                    AssetDatabase.DeleteAsset("Assets/ForsakenWorld/Imported/" + category + "/" + testPath);
                if (Directory.Exists(root))
                    Directory.Delete(root, true);
            }
        }

        [Test]
        public void HumanoidReimportKeepsTheAvatarAndController()
        {
            string source = "__tests/" + System.Guid.NewGuid().ToString("N") + "/Guard.ecm";
            var model = Biped(source);
            var index = new GameDataIndex(Path.GetTempPath());
            string prefabFolder = Path.GetDirectoryName(AssembledModelAssetExporter.GetPrefabAssetPath(source, true))
                .Replace('\\', '/');
            try
            {
                var first = AssembledModelAssetExporter.Export(model, index, source, fromEcm: true, tryHumanoid: true);
                Assert.IsTrue(first.Succeeded, first.Error);
                Assert.IsNotEmpty(first.AvatarPath, first.HumanoidFallbackReason);
                var avatar = AssetDatabase.LoadAssetAtPath<Avatar>(first.AvatarPath);
                Assert.IsTrue(avatar != null && avatar.isValid && avatar.isHuman);
                string avatarGuid = AssetDatabase.AssetPathToGUID(first.AvatarPath);

                string expectedControllerPath = Path.ChangeExtension(first.PrefabPath, null) + ".controller";
                Assert.AreEqual(expectedControllerPath, first.AnimatorControllerPath);
                var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(expectedControllerPath);
                Assert.IsNotNull(controller);
                Assert.AreEqual("Guard", controller.name);
                AssertControllerHasIdleState(controller);
                string controllerGuid = AssetDatabase.AssetPathToGUID(expectedControllerPath);
                controller.AddParameter("ManualParameter", AnimatorControllerParameterType.Float);
                EditorUtility.SetDirty(controller);
                AssetDatabase.SaveAssetIfDirty(controller);

                var second = AssembledModelAssetExporter.Export(model, index, source, fromEcm: true, tryHumanoid: true);
                Assert.IsTrue(second.Succeeded, second.Error);
                Assert.AreEqual(first.AvatarPath, second.AvatarPath);
                Assert.AreEqual(avatarGuid, AssetDatabase.AssetPathToGUID(second.AvatarPath));
                Assert.AreEqual(expectedControllerPath, second.AnimatorControllerPath);
                Assert.AreEqual(controllerGuid, AssetDatabase.AssetPathToGUID(second.AnimatorControllerPath));
                Assert.IsTrue(controller.parameters.Any(parameter => parameter.name == "ManualParameter"));
                AssertControllerHasIdleState(controller);
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(second.PrefabPath);
                var animator = prefab.GetComponent<Animator>();
                Assert.IsNotNull(animator);
                Assert.AreSame(avatar, animator.avatar);
                Assert.AreSame(controller, animator.runtimeAnimatorController);
                Assert.IsNull(prefab.GetComponent<Animation>());

                var native = AssembledModelAssetExporter.Export(model, index, source, fromEcm: true);
                Assert.IsTrue(native.Succeeded, native.Error);
                Assert.AreEqual(expectedControllerPath, native.AnimatorControllerPath);
                var nativePrefab = AssetDatabase.LoadAssetAtPath<GameObject>(native.PrefabPath);
                var nativeAnimator = nativePrefab.GetComponent<Animator>();
                Assert.IsNotNull(nativeAnimator);
                Assert.IsNull(nativeAnimator.avatar);
                Assert.AreSame(controller, nativeAnimator.runtimeAnimatorController);
                Assert.IsNull(nativePrefab.GetComponent<Animation>());
                AssertControllerHasIdleState(controller);
            }
            finally { DeleteRigFixture(prefabFolder, model.SourceSmdPath); }
        }

        [TestCase("horizontal", "upright rest pose")]
        [TestCase("horseLink", "HorseLink")]
        [TestCase("missingFoot", "RightFoot")]
        public void TryHumanoidFallsBackToNativeAnimation(string rig, string expectedReason)
        {
            string source = "__tests/" + System.Guid.NewGuid().ToString("N") + "/Creature.ecm";
            var model = Biped(source, rig);
            string prefabFolder = Path.GetDirectoryName(AssembledModelAssetExporter.GetPrefabAssetPath(source, true))
                .Replace('\\', '/');
            try
            {
                var result = AssembledModelAssetExporter.Export(model, new GameDataIndex(Path.GetTempPath()),
                    source, fromEcm: true, tryHumanoid: true);
                Assert.IsTrue(result.Succeeded, result.Error);
                Assert.IsEmpty(result.AvatarPath);
                StringAssert.Contains(expectedReason, result.HumanoidFallbackReason);
                Assert.IsFalse(string.IsNullOrEmpty(result.AnimatorControllerPath));
                var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(result.PrefabPath);
                Assert.IsNotNull(prefab.GetComponent<Animator>());
                Assert.IsNull(prefab.GetComponent<Animation>());
                var controller = AssetDatabase.LoadAssetAtPath<AnimatorController>(result.AnimatorControllerPath);
                Assert.IsNotNull(controller);
                AssertControllerHasIdleState(controller);
            }
            finally { DeleteRigFixture(prefabFolder, model.SourceSmdPath); }
        }

        private static void AssertControllerHasIdleState(AnimatorController controller)
        {
            Assert.AreEqual(1, controller.layers.Length);
            var stateMachine = controller.layers[0].stateMachine;
            Assert.AreEqual(1, stateMachine.states.Length);
            var state = stateMachine.states[0].state;
            Assert.AreEqual("Idle", state.name);
            Assert.IsNotNull(state.motion);
            Assert.AreEqual("Idle", state.motion.name);
            Assert.AreSame(state, stateMachine.defaultState);
        }

        private static AssembledModel Biped(string ecmPath, string rig = "upright")
        {
            var model = new AssembledModel { SourceSmdPath = Path.ChangeExtension(ecmPath, ".smd") };
            int Add(string suffix, int parent, Vector3 offset)
            {
                var rotation = parent < 0 && rig == "horizontal" ? Quaternion.Euler(90f, 0f, 0f) : Quaternion.identity;
                int index = model.Bones.Count;
                model.Bones.Add(new AssembledBone
                {
                    Name = string.IsNullOrEmpty(suffix) ? "Bip02" : "Bip02 " + suffix,
                    ParentIndex = parent,
                    LocalPosition = new[] { offset.x, offset.y, offset.z },
                    LocalRotation = new[] { rotation.x, rotation.y, rotation.z, rotation.w },
                    LocalScale = new[] { 1f, 1f, 1f }
                });
                return index;
            }

            int root = Add(string.Empty, -1, Vector3.zero);
            int hips = Add("Pelvis", root, new Vector3(0f, 1f, 0f));
            int spine = Add("Spine", hips, new Vector3(0f, 0.2f, 0f));
            int chest = Add("Spine1", spine, new Vector3(0f, 0.25f, 0f));
            int neck = Add("Neck", chest, new Vector3(0f, 0.15f, 0f));
            Add("Head", neck, new Vector3(0f, 0.17f, 0f));
            foreach (var (side, x) in new[] { ("L", -1f), ("R", 1f) })
            {
                int upperArm = Add(side + " UpperArm", chest, new Vector3(x * 0.2f, 0.12f, 0f));
                int forearm = Add(side + " Forearm", upperArm, new Vector3(x * 0.3f, 0f, 0f));
                Add(side + " Hand", forearm, new Vector3(x * 0.3f, 0f, 0f));
                int thigh = Add(side + " Thigh", hips, new Vector3(x * 0.12f, -0.06f, 0f));
                int calf = Add(side + " Calf", thigh, new Vector3(0f, -0.4f, 0.02f));
                int ankleParent = rig == "horseLink" ? Add(side + " HorseLink", calf, new Vector3(0f, -0.08f, 0f)) : calf;
                if (rig != "missingFoot" || side != "R")
                    Add(side + " Foot", ankleParent, new Vector3(0f, -0.4f, 0.03f));
            }

            var idle = new AssembledAnimation { Name = "Idle", LengthSeconds = 1f, SampleFramesPerSecond = 30f };
            var motion = new AssembledBoneAnimation { HierarchyPath = "Skeleton/Bip02" };
            motion.PositionKeys.Add(new AssembledVector3Key());
            motion.PositionKeys.Add(new AssembledVector3Key { TimeSeconds = 1f });
            idle.Bones.Add(motion);
            model.Animations.Add(idle);
            return model;
        }

        private static void DeleteRigFixture(string prefabFolder, string smdPath)
        {
            AssetDatabase.DeleteAsset(prefabFolder);
            var animationFolder = Path.GetDirectoryName(AssembledModelAssetExporter.GetAnimationClipAssetPath(smdPath, "Idle"));
            AssetDatabase.DeleteAsset(Path.GetDirectoryName(animationFolder).Replace('\\', '/'));
        }
    }
}
