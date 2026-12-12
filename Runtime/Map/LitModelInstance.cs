using UnityEngine;

namespace SilverEcho.ForsakenWorld
{
    /// <summary>
    /// Attached to every imported litmodel (building) on the map.
    /// Tracks changes for a round-trip export back to .ecwld.
    /// </summary>
    [AddComponentMenu("Angelica 2.x/LitModel Instance")]
    public class LitModelInstance : MonoBehaviour
    {
        [Header("Original Data")]
        public string OriginalBmdPath;
        public BmdAsset SourceData;
        public int OriginalEcwldIndex = -1;     // index in the Models list in .ecwld
        public Vector3 OriginalPosition;
        public Vector3 OriginalRotationEuler;
        public Vector3 OriginalScale = Vector3.one;

        [Header("Current State")]
        public bool HasBeenModified = false;

        public void RecordOriginalTransform()
        {
            OriginalPosition = transform.localPosition;
            OriginalRotationEuler = transform.localEulerAngles;
            OriginalScale = transform.localScale;
            HasBeenModified = false;
        }

        public void MarkAsModified()
        {
            HasBeenModified = true;
        }
    }
}
