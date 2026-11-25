// Quest Mocap Recorder - places the mirror in front of you when the app starts.
// Part of: quest-mocap-recorder (Sriram Pandian)
//
// With the "Stage" tracking origin (needed so ghost takes line up between sessions), world space is
// fixed to the guardian, not to where you stand. A mirror placed at a fixed scene position therefore
// appears off to the side. This script moves the whole mirror (screen + its camera) so it faces you.
//
// Setup: put MirrorScreen and MirrorCam under one empty parent ("MirrorRig"), arranged as they work now,
// and drag that parent into `mirrorRig`. Press the left thumbstick to re-place the mirror at any time.

using System.Collections;
using UnityEngine;

namespace QuestMocap
{
    public class MirrorPlacer : MonoBehaviour
    {
        [Tooltip("Parent object holding the mirror screen and the mirror camera.")]
        public Transform mirrorRig;

        [Tooltip("The headset camera (CenterEyeAnchor). Left empty = Camera.main.")]
        public Transform head;

        [Tooltip("Distance from your eyes to the mirror (m). 0 = keep the distance it has in the scene.")]
        public float distance = 0f;

        [Tooltip("Keep the mirror's own height instead of moving it to eye level.")]
        public bool keepHeight = true;

        public OVRInput.Button replaceButton = OVRInput.Button.PrimaryThumbstick; // left stick click

        void Start()
        {
            if (head == null && Camera.main != null) head = Camera.main.transform;
            StartCoroutine(PlaceWhenTracking());
        }

        // The headset pose is not valid in the first frames; wait until the head is above the floor.
        IEnumerator PlaceWhenTracking()
        {
            float timeout = Time.time + 5f;
            while (head != null && head.position.y < 0.5f && Time.time < timeout) yield return null;
            yield return new WaitForSeconds(0.5f);
            Place();
        }

        void Update()
        {
            if (OVRInput.GetDown(replaceButton)) Place();
        }

        public void Place()
        {
            if (mirrorRig == null || head == null) return;

            Vector3 forward = head.forward;
            forward.y = 0f;
            if (forward.sqrMagnitude < 1e-4f) forward = Vector3.forward;
            forward.Normalize();

            Vector3 pos = head.position + forward * distance;
            pos.y = keepHeight ? mirrorRig.position.y : head.position.y;

            // The rig's forward axis keeps pointing the way it did in the scene relative to the viewer:
            // turn it by the yaw between the scene's default viewing direction (+Z) and the current one.
            Quaternion yaw = Quaternion.LookRotation(forward, Vector3.up); // pure rotation about the vertical axis
            mirrorRig.SetPositionAndRotation(pos, yaw * _initialRotation);
        }

        Quaternion _initialRotation = Quaternion.identity;
        void Awake()
        {
            if (mirrorRig == null) return;
            _initialRotation = mirrorRig.rotation;
            if (distance <= 0f)
            {
                Vector3 p = mirrorRig.position; p.y = 0f;
                distance = p.magnitude > 0.3f ? p.magnitude : 2f; // scene layout assumes you start at the origin facing +Z
            }
        }
    }
}
