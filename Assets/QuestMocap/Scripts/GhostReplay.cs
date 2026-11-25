// Quest Mocap Recorder - ghost replay of earlier takes inside the headset.
// Part of: quest-mocap-recorder (Sriram Pandian)
//
// Purpose: record several characters of one scene one after another, by yourself.
// While you record character B, a see-through "ghost" replays character A from an earlier take,
// at the same place in the room and in sync with your new take, so you can react to it.
//
// How it lines up:
//   - Space: every take stores the character root's world pose and each bone's local pose.
//     With the OVRManager tracking origin set to "Stage", world space is the guardian's floor centre,
//     which stays the same between sessions (as long as the guardian is not redrawn).
//   - Time: when the countdown starts, every ghost jumps to frame 0 and waits; when recording starts,
//     all ghosts play from t = 0 together with the new take.
//
// Which takes are shown: ghost i shows the i-th most recent take (ghost 0 = latest), skipping
// `skip` takes. So after recording A, ghost 0 shows A; after recording B, ghost 0 shows B and ghost 1
// shows A. Press B to skip one more take (e.g. to hide a failed take); Y shows/hides all ghosts.
//
// Setup: duplicate the retargeted character, remove/disable its retargeting and body-tracking
// components, give it a transparent material, and drag its root into `ghosts`.

using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace QuestMocap
{
    public class GhostReplay : MonoBehaviour
    {
        [Tooltip("The recorder in the scene (used to start ghosts in sync with a new take).")]
        public MocapRecorder recorder;

        [Tooltip("Ghost characters: copies of the recorded character (same bone names), without tracking components.")]
        public Transform[] ghosts;

        [Tooltip("Optional see-through material put on every renderer of the ghosts.")]
        public Material ghostMaterial;

        public OVRInput.Button skipButton = OVRInput.Button.Two;   // B: show older takes
        public OVRInput.Button toggleButton = OVRInput.Button.Four; // Y: show / hide ghosts

        [Tooltip("Loop the ghosts while not recording, as a preview.")]
        public bool loopWhenIdle = true;

        // ------------------------------------------------------------------ state
        class Ghost
        {
            public Transform root;
            public QmocTake take;
            public string takePath;
            public Transform[] boneTransforms; // take bone index -> transform in this ghost (null if missing)
        }

        readonly List<Ghost> _ghosts = new List<Ghost>();
        List<string> _takeFiles = new List<string>();
        int _skip;
        bool _visible = true;
        float _playStart;   // Time.time at which the ghosts' t = 0
        bool _holdAtStart;  // during the countdown: wait on frame 0

        string TakeFolder => Path.Combine(Application.persistentDataPath, "Takes");

        void Start()
        {
            foreach (var root in ghosts)
            {
                if (root == null) continue;
                if (ghostMaterial != null) ApplyMaterial(root, ghostMaterial);
                _ghosts.Add(new Ghost { root = root });
            }

            if (recorder != null)
            {
                recorder.CountdownStarted += OnCountdown;
                recorder.RecordingStarted += OnRecordingStarted;
                recorder.RecordingSaved += OnRecordingSaved;
            }

            RefreshTakes();
            _playStart = Time.time;
        }

        void OnDestroy()
        {
            if (recorder == null) return;
            recorder.CountdownStarted -= OnCountdown;
            recorder.RecordingStarted -= OnRecordingStarted;
            recorder.RecordingSaved -= OnRecordingSaved;
        }

        // ------------------------------------------------------------------ recorder events
        void OnCountdown() { _holdAtStart = true; }

        void OnRecordingStarted()
        {
            _holdAtStart = false;
            _playStart = Time.time;
        }

        void OnRecordingSaved(string path)
        {
            RefreshTakes();       // the new take becomes ghost 0, earlier ones move down
            _playStart = Time.time;
        }

        // ------------------------------------------------------------------ update
        void Update()
        {
            if (OVRInput.GetDown(skipButton) && _takeFiles.Count > 0)
            {
                _skip = (_skip + 1) % _takeFiles.Count;
                AssignTakes();
                _playStart = Time.time;
            }
            if (OVRInput.GetDown(toggleButton))
            {
                _visible = !_visible;
                foreach (var g in _ghosts) g.root.gameObject.SetActive(_visible && g.take != null);
            }
        }

        // After the recorder and the body tracking, so ghosts are posed last.
        void LateUpdate()
        {
            if (!_visible) return;
            bool recording = recorder != null && recorder.IsRecording;
            float t = _holdAtStart ? 0f : Time.time - _playStart;

            foreach (var g in _ghosts)
            {
                if (g.take == null || g.take.frames.Length == 0) continue;
                float duration = g.take.Duration;
                float tg = t;
                if (!recording && loopWhenIdle && duration > 0f) tg = t % duration;
                Pose(g, tg); // past the end while recording: the ghost holds its last frame
            }
        }

        // ------------------------------------------------------------------ takes
        void RefreshTakes()
        {
            _takeFiles = Directory.Exists(TakeFolder)
                ? new List<string>(Directory.GetFiles(TakeFolder, "*.qmoc"))
                : new List<string>();
            // take_yyyyMMdd_HHmmss.qmoc: name order = time order; newest first
            _takeFiles.Sort((x, y) => string.CompareOrdinal(Path.GetFileName(y), Path.GetFileName(x)));
            _skip = Mathf.Clamp(_skip, 0, Mathf.Max(0, _takeFiles.Count - 1));
            AssignTakes();
        }

        void AssignTakes()
        {
            for (int i = 0; i < _ghosts.Count; i++)
            {
                var g = _ghosts[i];
                int k = _skip + i;
                string path = k < _takeFiles.Count ? _takeFiles[k] : null;
                if (path != g.takePath) Load(g, path);
                g.root.gameObject.SetActive(_visible && g.take != null);
            }
        }

        void Load(Ghost g, string path)
        {
            g.takePath = path;
            g.take = null;
            g.boneTransforms = null;
            if (path == null) return;

            try { g.take = QmocTake.Load(path); }
            catch (Exception e)
            {
                Debug.LogWarning($"[GhostReplay] Could not load {path}: {e.Message}");
                return;
            }

            // Bone paths are relative to the character root, e.g. "Root/Hips/SpineLower".
            g.boneTransforms = new Transform[g.take.bones.Length];
            int missing = 0;
            for (int b = 0; b < g.take.bones.Length; b++)
            {
                g.boneTransforms[b] = g.root.Find(g.take.bones[b].path);
                if (g.boneTransforms[b] == null) missing++;
            }
            if (missing > 0)
                Debug.LogWarning($"[GhostReplay] {g.root.name}: {missing} bones of {Path.GetFileName(path)} not found on the ghost.");
            Debug.Log($"[GhostReplay] {g.root.name} shows {Path.GetFileName(path)} ({g.take.Duration:F1} s)");
        }

        // Interpolates between the two nearest frames and writes straight into the transforms
        // (no per-frame allocation, so no garbage-collection hitches in the headset).
        static void Pose(Ghost g, float t)
        {
            var frames = g.take.frames;
            int lo = 0, hi = frames.Length - 1;
            if (t <= frames[0].time) hi = 0;
            else if (t >= frames[hi].time) lo = hi;
            else
            {
                while (hi - lo > 1)
                {
                    int mid = (lo + hi) / 2;
                    if (frames[mid].time <= t) lo = mid; else hi = mid;
                }
            }
            QmocFrame a = frames[lo], b = frames[hi];
            float k = hi == lo ? 0f : Mathf.Clamp01((t - a.time) / Mathf.Max(1e-6f, b.time - a.time));

            g.root.SetPositionAndRotation(Vector3.Lerp(a.rootPosition, b.rootPosition, k),
                                          Quaternion.Slerp(a.rootRotation, b.rootRotation, k));
            for (int i = 0; i < g.boneTransforms.Length; i++)
            {
                var tr = g.boneTransforms[i];
                if (tr == null) continue;
                tr.SetLocalPositionAndRotation(Vector3.Lerp(a.positions[i], b.positions[i], k),
                                               Quaternion.Slerp(a.rotations[i], b.rotations[i], k));
            }
        }

        static void ApplyMaterial(Transform root, Material m)
        {
            foreach (var r in root.GetComponentsInChildren<Renderer>(true))
            {
                var mats = new Material[r.sharedMaterials.Length];
                for (int i = 0; i < mats.Length; i++) mats[i] = m;
                r.sharedMaterials = mats;
            }
        }
    }
}
