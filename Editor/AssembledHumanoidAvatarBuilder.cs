using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace SilverEcho.ForsakenWorld.Editor
{
    internal static class AssembledHumanoidAvatarBuilder
    {
        private const string Pelvis = "Pelvis";
        private const float MinimumTorsoUp = 0.85f;
        private const float MinimumLegDrop = 0.55f;

        private static readonly (HumanBodyBones Role, string Bone)[] BipedBones =
        {
            (HumanBodyBones.Hips, Pelvis),
            (HumanBodyBones.Spine, "Spine"),
            (HumanBodyBones.Chest, "Spine1"),
            (HumanBodyBones.UpperChest, "Spine2"),
            (HumanBodyBones.Neck, "Neck"),
            (HumanBodyBones.Head, "Head"),
            (HumanBodyBones.LeftShoulder, "L Clavicle"),
            (HumanBodyBones.RightShoulder, "R Clavicle"),
            (HumanBodyBones.LeftUpperArm, "L UpperArm"),
            (HumanBodyBones.RightUpperArm, "R UpperArm"),
            (HumanBodyBones.LeftLowerArm, "L Forearm"),
            (HumanBodyBones.RightLowerArm, "R Forearm"),
            (HumanBodyBones.LeftHand, "L Hand"),
            (HumanBodyBones.RightHand, "R Hand"),
            (HumanBodyBones.LeftUpperLeg, "L Thigh"),
            (HumanBodyBones.RightUpperLeg, "R Thigh"),
            (HumanBodyBones.LeftLowerLeg, "L Calf"),
            (HumanBodyBones.RightLowerLeg, "R Calf"),
            (HumanBodyBones.LeftFoot, "L Foot"),
            (HumanBodyBones.RightFoot, "R Foot"),
            (HumanBodyBones.LeftToes, "L Toe0"),
            (HumanBodyBones.RightToes, "R Toe0")
        };

        internal static bool TryBuild(GameObject root, out Avatar avatar, out string reason)
        {
            avatar = null;
            var transforms = root.GetComponentsInChildren<Transform>(true);
            var pelvis = transforms.Where(bone => bone != root.transform &&
                (bone.name.Equals(Pelvis, StringComparison.OrdinalIgnoreCase) ||
                 bone.name.EndsWith(" " + Pelvis, StringComparison.OrdinalIgnoreCase))).Take(2).ToArray();
            if (pelvis.Length != 1)
            {
                reason = "Expected one pelvis bone in the skeleton.";
                return false;
            }

            string prefix = pelvis[0].name.Substring(0, pelvis[0].name.Length - Pelvis.Length);
            var transformsByName = transforms.ToLookup(bone => bone.name, StringComparer.OrdinalIgnoreCase);
            var mapped = new Dictionary<HumanBodyBones, Transform>();
            foreach (var (role, name) in BipedBones)
            {
                var matches = transformsByName[prefix + name];
                if (matches.Count() == 1)
                    mapped.Add(role, matches.First());
            }

            var humanNames = HumanTrait.BoneName;
            var missing = Enumerable.Range(0, humanNames.Length)
                .Where(i => HumanTrait.RequiredBone(i) && !mapped.ContainsKey((HumanBodyBones)i))
                .Select(i => humanNames[i]).ToArray();
            if (missing.Length != 0)
            {
                reason = "Missing or ambiguous Humanoid bones: " + string.Join(", ", missing) + ".";
                return false;
            }

            var hips = mapped[HumanBodyBones.Hips];
            var head = mapped[HumanBodyBones.Head];
            var spine = mapped[HumanBodyBones.Spine];
            var rig = root.transform;
            var torso = rig.InverseTransformPoint(head.position) - rig.InverseTransformPoint(hips.position);
            // Some quadrupeds and flying creatures reuse every Biped name, including both feet.
            if (!spine.IsChildOf(hips) || !head.IsChildOf(spine) || !(torso.normalized.y >= MinimumTorsoUp))
            {
                reason = "The pelvis, spine and head do not form an upright rest pose.";
                return false;
            }

            reason = LegIssue(rig, hips, mapped[HumanBodyBones.LeftUpperLeg], mapped[HumanBodyBones.LeftLowerLeg],
                mapped[HumanBodyBones.LeftFoot], "Left") ??
                LegIssue(rig, hips, mapped[HumanBodyBones.RightUpperLeg], mapped[HumanBodyBones.RightLowerLeg],
                    mapped[HumanBodyBones.RightFoot], "Right");
            if (reason != null)
                return false;

            var description = new HumanDescription
            {
                human = mapped.Select(pair => new HumanBone
                {
                    humanName = humanNames[(int)pair.Key],
                    boneName = pair.Value.name,
                    limit = new HumanLimit { useDefaultValues = true }
                }).ToArray(),
                skeleton = transforms.Select(bone => new SkeletonBone
                {
                    name = bone.name,
                    position = bone.localPosition,
                    rotation = bone.localRotation,
                    scale = bone.localScale
                }).ToArray(),
                upperArmTwist = 0.5f,
                lowerArmTwist = 0.5f,
                upperLegTwist = 0.5f,
                lowerLegTwist = 0.5f,
                armStretch = 0.05f,
                legStretch = 0.05f
            };
            avatar = AvatarBuilder.BuildHumanAvatar(root, description);
            if (avatar != null && avatar.isValid && avatar.isHuman)
                return true;

            if (avatar != null) UnityEngine.Object.DestroyImmediate(avatar);
            avatar = null;
            reason = "Unity could not create a valid Humanoid Avatar.";
            return false;
        }

        private static string LegIssue(Transform root, Transform hips, Transform thigh, Transform calf,
            Transform foot, string side)
        {
            if (!thigh.IsChildOf(hips) || !calf.IsChildOf(thigh) || !foot.IsChildOf(calf))
                return side + " leg needs a thigh, calf and foot in one chain under the pelvis.";

            for (var joint = foot.parent; joint != calf; joint = joint.parent)
                if (joint.name.IndexOf("HorseLink", StringComparison.OrdinalIgnoreCase) >= 0)
                    return side + " leg uses a HorseLink joint.";

            var upper = root.InverseTransformPoint(thigh.position);
            var knee = root.InverseTransformPoint(calf.position);
            var ankle = root.InverseTransformPoint(foot.position);
            float length = Vector3.Distance(upper, knee) + Vector3.Distance(knee, ankle);
            if (!(upper.y > knee.y && knee.y > ankle.y && upper.y - ankle.y >= length * MinimumLegDrop))
                return side + " leg needs a descending thigh, knee and foot in the rest pose.";

            return null;
        }
    }
}
