// Quest Mocap Recorder - records a body-tracked character to a .qmoc file on the headset.
// Part of: quest-mocap-recorder (Sriram Pandian)
//
// What it saves every frame (after body tracking + retargeting have updated the character):
//   - time since the take started
//   - the character root's world position/rotation
//   - Unity humanoid pose (body position/rotation + all muscle values), if the character is humanoid
//     -> retargets onto ANY humanoid character later
//   - local position/rotation of every bone under the skeleton root
//     -> exact copy of this rig, and the source for BVH export
//
// Controls: A or X on a controller (or Space in the Editor) = start countdown / stop recording.
// Files go to: Application.persistentDataPath/Takes  (on Quest: Android/data/<package>/files/Takes)

using System;
using System.IO;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

namespace QuestMocap
{
    // Run late, so we read the bones AFTER the Movement SDK has posed the character this frame.
    [DefaultExecutionOrder(10000)]
    public class MocapRecorder : MonoBehaviour
    {
        public const int FileMagic = 0x434F4D51; // "QMOC" in little-endian
        public const int FileVersion = 1;

        [Header("What to record")]
        [Tooltip("The Animator on the tracked character (Retargeting_Realistic). Humanoid data is saved if its avatar is humanoid.")]
        public Animator animator;

        [Tooltip("Top bone of the character's skeleton (e.g. 'Root'). Every bone below it is recorded.")]
        public Transform skeletonRoot;

        [Header("Controls")]
        public OVRInput.Button toggleButton = OVRInput.Button.One;     // A (right controller)
        public OVRInput.Button altToggleButton = OVRInput.Button.Three; // X (left controller)
        [Tooltip("Seconds between pressing the button and the take starting, so you can get into position.")]
        public float countdownSeconds = 3f;

        [Header("Feedback (optional)")]
        [Tooltip("Shown while recording (e.g. a small red sphere).")]
        public GameObject recordingIndicator;
        [Tooltip("Shown during the countdown (e.g. a small yellow sphere).")]
        public GameObject countdownIndicator;

        /// <summary>Raised when the countdown starts, when frames start being written, and when a take is saved.</summary>
        public event Action CountdownStarted;
        public event Action RecordingStarted;
        public event Action<string> RecordingSaved;

        public bool IsRecording => _writer != null;
        public bool IsCountingDown => _countdownEnd > 0f;
        public string LastFilePath { get; private set; }
        public float CurrentTakeSeconds => IsRecording ? Time.time - _startTime : 0f;

        Transform[] _bones;
        string[] _bonePaths;
        int[] _parents;

        HumanPoseHandler _poseHandler;
        HumanPose _pose;
        bool _humanoid;

        BinaryWriter _writer;
        long _frameCountPosition;
        int _frameCount;
        float _startTime;
        float _countdownEnd = -1f;

        void Start()
        {
            if (animator == null || skeletonRoot == null)
            {
                Debug.LogError("[MocapRecorder] Assign both 'Animator' and 'Skeleton Root' in the Inspector.");
                enabled = false;
                return;
            }

            CollectBones();

            _humanoid = animator.avatar != null && animator.avatar.isHuman;
            if (_humanoid)
                _poseHandler = new HumanPoseHandler(animator.avatar, animator.transform);
            else
                Debug.LogWarning("[MocapRecorder] Character is not humanoid: only bone data will be saved.");

            SetIndicators();
            Debug.Log($"[MocapRecorder] Ready. {_bones.Length} bones, humanoid = {_humanoid}.");
        }

        void CollectBones()
        {
            _bones = skeletonRoot.GetComponentsInChildren<Transform>(true);
            _bonePaths = new string[_bones.Length];
            _parents = new int[_bones.Length];

            for (int i = 0; i < _bones.Length; i++)
            {
                _bonePaths[i] = GetPath(animator.transform, _bones[i]);
                _parents[i] = Array.IndexOf(_bones, _bones[i].parent); // -1 for the skeleton root
            }
        }

        // Path relative to the Animator, in the format AnimationClip curves expect ("Root/Hips/Spine").
        static string GetPath(Transform root, Transform t)
        {
            if (t == root) return "";
            string path = t.name;
            while (t.parent != null && t.parent != root)
            {
                t = t.parent;
                path = t.name + "/" + path;
            }
            return path;
        }

        void Update()
        {
            if (TogglePressed())
            {
                if (IsRecording) StopRecording();
                else if (IsCountingDown) CancelCountdown();
                else StartCountdown();
            }

            if (IsCountingDown && Time.time >= _countdownEnd)
            {
                _countdownEnd = -1f;
                BeginRecording();
            }
        }

        bool TogglePressed()
        {
            bool pressed = OVRInput.GetDown(toggleButton) || OVRInput.GetDown(altToggleButton);
#if ENABLE_INPUT_SYSTEM
            if (Keyboard.current != null && Keyboard.current.spaceKey.wasPressedThisFrame) pressed = true;
#endif
            return pressed;
        }

        void LateUpdate()
        {
            if (IsRecording) WriteFrame();
        }

        public void StartCountdown()
        {
            _countdownEnd = Time.time + Mathf.Max(0f, countdownSeconds);
            CountdownStarted?.Invoke();
            SetIndicators();
        }

        public void CancelCountdown()
        {
            _countdownEnd = -1f;
            SetIndicators();
        }

        void BeginRecording()
        {
            string folder = Path.Combine(Application.persistentDataPath, "Takes");
            Directory.CreateDirectory(folder);
            LastFilePath = Path.Combine(folder, $"take_{DateTime.Now:yyyyMMdd_HHmmss}.qmoc");

            _writer = new BinaryWriter(new FileStream(LastFilePath, FileMode.Create, FileAccess.Write, FileShare.Read, 1 << 16));
            WriteHeader();
            _frameCount = 0;
            _startTime = Time.time;
            SetIndicators();
            Debug.Log($"[MocapRecorder] Recording to {LastFilePath}");
            RecordingStarted?.Invoke();
        }

        void WriteHeader()
        {
            var w = _writer;
            w.Write(FileMagic);
            w.Write(FileVersion);
            w.Write(animator.gameObject.name);
            w.Write(DateTime.UtcNow.ToString("o"));

            w.Write(_humanoid);
            w.Write(_humanoid ? HumanTrait.MuscleCount : 0);

            w.Write(_bones.Length);
            for (int i = 0; i < _bones.Length; i++)
            {
                w.Write(_bonePaths[i]);
                w.Write(_parents[i]);
                // Pose at the start of the take; used as joint offsets for BVH export.
                WriteVector3(_bones[i].localPosition);
                WriteQuaternion(_bones[i].localRotation);
            }

            // Placeholder for the frame count; filled in when the take stops.
            _frameCountPosition = w.BaseStream.Position;
            w.Write(0);
        }

        void WriteFrame()
        {
            var w = _writer;
            w.Write(Time.time - _startTime);

            WriteVector3(animator.transform.position);
            WriteQuaternion(animator.transform.rotation);

            if (_humanoid)
            {
                _poseHandler.GetHumanPose(ref _pose);
                WriteVector3(_pose.bodyPosition);
                WriteQuaternion(_pose.bodyRotation);
                for (int m = 0; m < _pose.muscles.Length; m++) w.Write(_pose.muscles[m]);
            }

            for (int i = 0; i < _bones.Length; i++)
            {
                WriteVector3(_bones[i].localPosition);
                WriteQuaternion(_bones[i].localRotation);
            }

            _frameCount++;
        }

        public void StopRecording()
        {
            if (_writer == null) return;

            _writer.Seek((int)_frameCountPosition, SeekOrigin.Begin);
            _writer.Write(_frameCount);
            _writer.Flush();
            _writer.Close();
            _writer = null;

            SetIndicators();
            Debug.Log($"[MocapRecorder] Saved {_frameCount} frames ({Time.time - _startTime:F1} s) to {LastFilePath}");
            RecordingSaved?.Invoke(LastFilePath);
        }

        void SetIndicators()
        {
            if (recordingIndicator != null) recordingIndicator.SetActive(IsRecording);
            if (countdownIndicator != null) countdownIndicator.SetActive(IsCountingDown);
        }

        void WriteVector3(Vector3 v) { _writer.Write(v.x); _writer.Write(v.y); _writer.Write(v.z); }
        void WriteQuaternion(Quaternion q) { _writer.Write(q.x); _writer.Write(q.y); _writer.Write(q.z); _writer.Write(q.w); }

        // Opening the Quest menu pauses the app; close the file so a take is never left corrupted.
        void OnApplicationPause(bool paused) { if (paused) StopRecording(); }
        void OnDisable() { StopRecording(); }
        void OnDestroy() { _poseHandler?.Dispose(); }
    }
}
