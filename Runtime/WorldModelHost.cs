using System;
using System.Collections.Generic;
using UnityEngine;

namespace SilverEcho.ForsakenWorld
{
    /// <summary>
    /// ECModel host on a map: plays the .ecm action named by the map (or its base
    /// actions / sole clip), matching gfx_importer/angelica_world_model.gd.
    /// Prefers an Animator with an Animator Controller (as produced by
    /// AssembledModelAssetExporter) and falls back to a legacy Animation component.
    /// </summary>
    public sealed class WorldModelHost : MonoBehaviour
    {
        [SerializeField] private string actionName = string.Empty;
        [SerializeField] private string[] baseActions = Array.Empty<string>();
        [SerializeField] private string[] clipNames = Array.Empty<string>();
        [SerializeField] private string ecmRelativePath = string.Empty;

        private Animation player;
        private Animator animator;
        private string playing;

        public string ActionName
        {
            get { return actionName; }
            set { actionName = value ?? string.Empty; Restart(); }
        }

        public string[] BaseActions
        {
            get { return baseActions; }
            set { baseActions = value ?? Array.Empty<string>(); Restart(); }
        }

        public string[] ClipNames
        {
            get { return clipNames ?? Array.Empty<string>(); }
            set { clipNames = value ?? Array.Empty<string>(); }
        }

        public string EcmRelativePath
        {
            get { return ecmRelativePath; }
            set { ecmRelativePath = value ?? string.Empty; }
        }

        private void Start()
        {
            Restart();
        }

        public void Restart()
        {
            animator = FindAnimator(transform);
            if (animator != null && animator.runtimeAnimatorController == null)
                animator = null;
            player = animator == null ? FindAnimation(transform) : null;
            if (animator == null && player == null)
                return;

            playing = Match(actionName);
            if (string.IsNullOrEmpty(playing) && baseActions != null)
            {
                foreach (var baseName in baseActions)
                {
                    playing = Match(baseName);
                    if (!string.IsNullOrEmpty(playing))
                        break;
                }
            }

            if (string.IsNullOrEmpty(playing))
                playing = SoleClipName();

            if (string.IsNullOrEmpty(playing) && animator != null &&
                (clipNames == null || clipNames.Length == 0))
            {
                playing = FirstNonEmpty(actionName, baseActions);
            }

            if (string.IsNullOrEmpty(playing))
                return;
            if (animator != null)
                animator.Play(playing);
            else if (player != null)
                player.Play(playing);
        }

        private string Match(string actName)
        {
            if (string.IsNullOrEmpty(actName) || (animator == null && player == null))
                return null;
            foreach (var name in AvailableClipNames())
            {
                if (string.Equals(name, actName, StringComparison.OrdinalIgnoreCase))
                    return name;
                var slash = name.LastIndexOf('/');
                var leaf = slash >= 0 ? name.Substring(slash + 1) : name;
                if (string.Equals(leaf, actName, StringComparison.OrdinalIgnoreCase))
                    return name;
            }

            return null;
        }

        private IEnumerable<string> AvailableClipNames()
        {
            if (animator != null)
            {
                // RuntimeAnimatorController does not expose its states, so the
                // importer stores the Animator Controller state names on the host.
                if (clipNames != null)
                {
                    foreach (var name in clipNames)
                        yield return name;
                }
            }
            else if (player != null)
            {
                foreach (var name in AngelicaAnimationUtil.ClipNames(player))
                    yield return name;
            }
        }

        private static string FirstNonEmpty(string primary, string[] secondary)
        {
            if (!string.IsNullOrEmpty(primary))
                return primary;
            if (secondary != null)
            {
                foreach (var value in secondary)
                {
                    if (!string.IsNullOrEmpty(value))
                        return value;
                }
            }

            return null;
        }

        private string SoleClipName()
        {
            string only = null;
            var count = 0;
            foreach (var name in AvailableClipNames())
            {
                if (string.IsNullOrEmpty(name) ||
                    string.Equals(name, "RESET", StringComparison.OrdinalIgnoreCase))
                    continue;
                only = name;
                count++;
                if (count > 1)
                    return null;
            }

            return only;
        }

        private static Animation FindAnimation(Transform node)
        {
            if (node == null)
                return null;
            if (node.gameObject != null)
            {
                var anim = node.gameObject.GetComponent<Animation>();
                if (anim != null)
                    return anim;
            }
            for (var i = 0; i < node.childCount; i++)
            {
                var found = FindAnimation(node.GetChild(i));
                if (found != null)
                    return found;
            }

            return null;
        }

        private static Animator FindAnimator(Transform node)
        {
            if (node == null)
                return null;
            var found = node.gameObject != null ? node.gameObject.GetComponent<Animator>() : null;
            if (found != null)
                return found;
            for (var i = 0; i < node.childCount; i++)
            {
                var child = FindAnimator(node.GetChild(i));
                if (child != null)
                    return child;
            }

            return null;
        }
    }
}
