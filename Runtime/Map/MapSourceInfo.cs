using System;
using UnityEngine;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace SilverEcho.ForsakenWorld
{
    /// <summary>
    /// Attached to the root of an imported map.
    /// Stores references to the original files so changes can be saved back.
    /// </summary>
    [AddComponentMenu("Angelica 2.x/Map Source Info")]
    public class MapSourceInfo : MonoBehaviour
    {
        [Header("Original Game Data Paths")]
        [Tooltip("Full path to the .trn2 file")]
        public string Trn2FullPath;

        [Tooltip("Full path to the .ecwld file (if any)")]
        public string EcwldFullPath;

        [Tooltip("Full path to the .ecbsd file (if any)")]
        public string EcbsdFullPath;

        [Header("Import Info")]
        public string ImportDate;
        public string ImporterVersion = "Angelica 2.x - 0.2.0";

        [HideInInspector]
        public bool HasChanges = false;

        public bool IsValid => !string.IsNullOrEmpty(Trn2FullPath);

        public void MarkAsChanged()
        {
            HasChanges = true;
#if UNITY_EDITOR
            UnityEditor.EditorUtility.SetDirty(this);
#endif
        }
    }
}
