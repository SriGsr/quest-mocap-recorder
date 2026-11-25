// Quest Mocap Recorder - Editor importer: .qmoc take -> Unity animation clips + BVH.
// Part of: quest-mocap-recorder (Sriram Pandian)
//
// Menu: Tools > Quest Mocap > Import .qmoc Take...
// Output (in Assets/QuestMocap/Takes):
//   <take>_humanoid.anim  - Unity humanoid clip (muscles). Plays on ANY humanoid character.
//   <take>_generic.anim   - exact bone-by-bone clip for the character that was recorded.
//   <take>.bvh            - BVH for Blender and other tools (centimetres, Y-up).

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using UnityEditor;
using UnityEngine;

namespace QuestMocap.EditorTools
{
    public static class QmocImporter
    {
        const string OutputFolder = "Assets/QuestMocap/Takes";
        const float BvhFps = 60f;
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        [MenuItem("Tools/Quest Mocap/Import .qmoc Take (cleaned)...")]
        static void ImportMenu()
        {
            string path = EditorUtility.OpenFilePanel("Select a .qmoc take", "", "qmoc");
            if (!string.IsNullOrEmpty(path)) Import(path, new QmocFilterSettings());
        }

        [MenuItem("Tools/Quest Mocap/Import .qmoc Take (cleaned + foot lock)...")]
        static void ImportFootLockMenu()
        {
            string path = EditorUtility.OpenFilePanel("Select a .qmoc take", "", "qmoc");
            if (!string.IsNullOrEmpty(path)) Import(path, new QmocFilterSettings(), new QmocFootLockSettings());
        }

        [MenuItem("Tools/Quest Mocap/Import .qmoc Take (raw, no filtering)...")]
        static void ImportRawMenu()
        {
            string path = EditorUtility.OpenFilePanel("Select a .qmoc take", "", "qmoc");
            if (!string.IsNullOrEmpty(path)) Import(path, null);
        }

        /// <param name="filter">Cleanup settings, or null to import the raw tracking data.</param>
        /// <param name="footLock">Foot-locking settings, or null to leave the feet as recorded.</param>
        public static void Import(string qmocPath, QmocFilterSettings filter, QmocFootLockSettings footLock = null)
        {
            QmocTake take;
            try { take = QmocTake.Load(qmocPath); }
            catch (Exception e)
            {
                EditorUtility.DisplayDialog("Quest Mocap", "Could not read the take:\n" + e.Message, "OK");
                return;
            }

            string filterInfo = "raw (no filtering)";
            if (filter != null)
            {
                EditorUtility.DisplayProgressBar("Quest Mocap", "Cleaning up tracking data...", 0.05f);
                filterInfo = "cleaned: " + QmocFilter.Apply(take, filter);
            }

            if (footLock != null)
            {
                EditorUtility.DisplayProgressBar("Quest Mocap", "Locking planted feet...", 0.08f);
                filterInfo += "\n  " + QmocFootLock.Apply(take, footLock) +
                              "\n  (foot lock changes the generic clip and BVH; the humanoid clip uses muscle values and is unchanged)";
            }

            EnsureFolder(OutputFolder);
            string name = Path.GetFileNameWithoutExtension(qmocPath) + (filter != null ? "" : "_raw") +
                          (footLock != null ? "_footlock" : "");
            var created = new List<string>();

            try
            {
                EditorUtility.DisplayProgressBar("Quest Mocap", "Building humanoid clip...", 0.1f);
                if (take.humanoid && footLock == null) // foot lock does not change muscle values
                    created.Add(SaveClip(BuildHumanoidClip(take), $"{OutputFolder}/{name}_humanoid.anim"));

                EditorUtility.DisplayProgressBar("Quest Mocap", "Building generic clip...", 0.4f);
                created.Add(SaveClip(BuildGenericClip(take), $"{OutputFolder}/{name}_generic.anim"));

                EditorUtility.DisplayProgressBar("Quest Mocap", "Writing BVH...", 0.8f);
                string bvhPath = $"{OutputFolder}/{name}.bvh";
                File.WriteAllText(bvhPath, BuildBvh(take, BvhFps));
                created.Add(bvhPath);
            }
            finally
            {
                EditorUtility.ClearProgressBar();
            }

            AssetDatabase.Refresh();
            Debug.Log($"[Quest Mocap] Imported '{name}': {take.frames.Length} frames, {take.Duration:F1} s, {filterInfo}\n  " +
                      string.Join("\n  ", created));
            EditorGUIUtility.PingObject(AssetDatabase.LoadMainAssetAtPath(created[0]));
        }

        // Creates "Assets/A/B/C" one level at a time so the AssetDatabase knows about every folder.
        static void EnsureFolder(string folder)
        {
            if (AssetDatabase.IsValidFolder(folder)) return;
            string parent = Path.GetDirectoryName(folder).Replace('\\', '/');
            EnsureFolder(parent);
            AssetDatabase.CreateFolder(parent, Path.GetFileName(folder));
        }

        static string SaveClip(AnimationClip clip, string assetPath)
        {
            if (AssetDatabase.LoadMainAssetAtPath(assetPath) != null) AssetDatabase.DeleteAsset(assetPath);
            AssetDatabase.CreateAsset(clip, assetPath);
            return assetPath;
        }

        // ---------------------------------------------------------------- humanoid clip

        static AnimationClip BuildHumanoidClip(QmocTake take)
        {
            var clip = new AnimationClip { frameRate = 60f };
            var frames = take.frames;
            int n = frames.Length;
            var bindings = new List<EditorCurveBinding>();
            var curves = new List<AnimationCurve>();

            void Add(string property, Func<int, float> value)
            {
                bindings.Add(EditorCurveBinding.FloatCurve("", typeof(Animator), property));
                curves.Add(MakeCurve(frames, value));
            }

            // Body (root) motion. Quaternions are made sign-continuous so interpolation never flips.
            Quaternion[] bodyRot = Continuous(n, i => frames[i].bodyRotation);
            Add("RootT.x", i => frames[i].bodyPosition.x);
            Add("RootT.y", i => frames[i].bodyPosition.y);
            Add("RootT.z", i => frames[i].bodyPosition.z);
            Add("RootQ.x", i => bodyRot[i].x);
            Add("RootQ.y", i => bodyRot[i].y);
            Add("RootQ.z", i => bodyRot[i].z);
            Add("RootQ.w", i => bodyRot[i].w);

            string[] muscleNames = HumanTrait.MuscleName;
            for (int m = 0; m < take.muscleCount && m < muscleNames.Length; m++)
            {
                int index = m;
                Add(MuscleToProperty(muscleNames[m]), i => frames[i].muscles[index]);
            }

            AnimationUtility.SetEditorCurves(clip, bindings.ToArray(), curves.ToArray());
            return clip;
        }

        // HumanTrait names fingers like "Left Index 1 Stretched", but clip curves use "LeftHand.Index.1 Stretched".
        static string MuscleToProperty(string muscle)
        {
            string[] fingers = { "Thumb", "Index", "Middle", "Ring", "Little" };
            foreach (string side in new[] { "Left", "Right" })
                foreach (string finger in fingers)
                {
                    string prefix = side + " " + finger + " ";
                    if (muscle.StartsWith(prefix, StringComparison.Ordinal))
                        return side + "Hand." + finger + "." + muscle.Substring(prefix.Length);
                }
            return muscle;
        }

        // ---------------------------------------------------------------- generic clip

        static AnimationClip BuildGenericClip(QmocTake take)
        {
            var clip = new AnimationClip { frameRate = 60f };
            var frames = take.frames;
            int n = frames.Length;
            var bindings = new List<EditorCurveBinding>();
            var curves = new List<AnimationCurve>();

            for (int b = 0; b < take.bones.Length; b++)
            {
                int bone = b;
                string path = take.bones[b].path;
                Quaternion[] rot = Continuous(n, i => frames[i].rotations[bone]);

                void Add(string property, Func<int, float> value)
                {
                    bindings.Add(EditorCurveBinding.FloatCurve(path, typeof(Transform), property));
                    curves.Add(MakeCurve(frames, value));
                }

                Add("m_LocalPosition.x", i => frames[i].positions[bone].x);
                Add("m_LocalPosition.y", i => frames[i].positions[bone].y);
                Add("m_LocalPosition.z", i => frames[i].positions[bone].z);
                Add("m_LocalRotation.x", i => rot[i].x);
                Add("m_LocalRotation.y", i => rot[i].y);
                Add("m_LocalRotation.z", i => rot[i].z);
                Add("m_LocalRotation.w", i => rot[i].w);
            }

            AnimationUtility.SetEditorCurves(clip, bindings.ToArray(), curves.ToArray());
            clip.EnsureQuaternionContinuity();
            return clip;
        }

        // ---------------------------------------------------------------- BVH

        static string BuildBvh(QmocTake take, float fps)
        {
            int boneCount = take.bones.Length;
            var children = new List<int>[boneCount];
            for (int i = 0; i < boneCount; i++) children[i] = new List<int>();
            int skeletonRoot = -1;
            for (int i = 0; i < boneCount; i++)
            {
                int p = take.bones[i].parent;
                if (p >= 0) children[p].Add(i); else if (skeletonRoot < 0) skeletonRoot = i;
            }

            // BVH only allows translation on its root joint. Fold single-child wrapper bones (like "Root")
            // into the first real joint (usually "Hips"), so its full motion is kept exactly.
            var ancestors = new List<int>();
            int bvhRoot = skeletonRoot;
            while (children[bvhRoot].Count == 1)
            {
                ancestors.Add(bvhRoot);
                bvhRoot = children[bvhRoot][0];
            }

            // The Movement SDK retargeter stretches bones slightly to fit the performer. BVH stores fixed
            // bone lengths, so use each bone's average length over the take (rotations stay exact).
            var offsets = new Vector3[boneCount];
            foreach (QmocFrame f in take.frames)
                for (int i = 0; i < boneCount; i++) offsets[i] += f.positions[i];
            for (int i = 0; i < boneCount; i++) offsets[i] /= Mathf.Max(1, take.frames.Length);

            // Unique, space-free joint names.
            var names = new string[boneCount];
            var used = new HashSet<string>();
            for (int i = 0; i < boneCount; i++)
            {
                string nm = take.bones[i].name.Replace(' ', '_');
                if (!used.Add(nm)) { nm = nm + "_" + i; used.Add(nm); }
                names[i] = nm;
            }

            var sb = new StringBuilder();
            var order = new List<int>();
            sb.AppendLine("HIERARCHY");
            WriteJoint(sb, offsets, children, names, bvhRoot, 0, true, order);

            int frameCount = Mathf.Max(1, Mathf.FloorToInt(take.Duration * fps) + 1);
            sb.AppendLine("MOTION");
            sb.AppendLine("Frames: " + frameCount);
            sb.AppendLine("Frame Time: " + (1f / fps).ToString("0.000000", Inv));

            for (int k = 0; k < frameCount; k++)
            {
                QmocFrame f = take.Sample(k / fps);

                // Root joint transform in character space: character root * static ancestors * bvhRoot.
                Vector3 pos = f.rootPosition;
                Quaternion rot = f.rootRotation;
                foreach (int a in ancestors)
                {
                    pos += rot * f.positions[a];
                    rot *= f.rotations[a];
                }
                pos += rot * f.positions[bvhRoot];
                rot *= f.rotations[bvhRoot];

                Vector3 p = ToBvhPosition(pos);
                sb.Append(F(p.x)).Append(' ').Append(F(p.y)).Append(' ').Append(F(p.z));
                AppendRotation(sb, rot);

                for (int j = 1; j < order.Count; j++) AppendRotation(sb, f.rotations[order[j]]);
                sb.AppendLine();
            }
            return sb.ToString();
        }

        static void WriteJoint(StringBuilder sb, Vector3[] offsets, List<int>[] children, string[] names,
                               int bone, int depth, bool isRoot, List<int> order)
        {
            string indent = new string('\t', depth);
            order.Add(bone);
            Vector3 offset = isRoot ? Vector3.zero : ToBvhPosition(offsets[bone]);

            sb.Append(indent).AppendLine((isRoot ? "ROOT " : "JOINT ") + names[bone]);
            sb.Append(indent).AppendLine("{");
            sb.Append(indent).Append("\tOFFSET ").Append(F(offset.x)).Append(' ').Append(F(offset.y)).Append(' ').AppendLine(F(offset.z));
            sb.Append(indent).AppendLine(isRoot
                ? "\tCHANNELS 6 Xposition Yposition Zposition Zrotation Xrotation Yrotation"
                : "\tCHANNELS 3 Zrotation Xrotation Yrotation");

            if (children[bone].Count == 0)
            {
                // Leaf: give the end a short length along the bone's own direction so tools draw it.
                Vector3 dir = offset.sqrMagnitude > 1e-6f ? offset.normalized : Vector3.up;
                Vector3 end = dir * 3f;
                sb.Append(indent).AppendLine("\tEnd Site");
                sb.Append(indent).AppendLine("\t{");
                sb.Append(indent).Append("\t\tOFFSET ").Append(F(end.x)).Append(' ').Append(F(end.y)).Append(' ').AppendLine(F(end.z));
                sb.Append(indent).AppendLine("\t}");
            }
            else
            {
                foreach (int c in children[bone])
                    WriteJoint(sb, offsets, children, names, c, depth + 1, false, order);
            }
            sb.Append(indent).AppendLine("}");
        }

        // Unity is left-handed (Y up, Z forward); BVH is right-handed (Y up). Mirror the X axis.
        static Vector3 ToBvhPosition(Vector3 v) => new Vector3(-v.x, v.y, v.z) * 100f; // metres -> cm
        static Quaternion ToBvhRotation(Quaternion q) => new Quaternion(q.x, -q.y, -q.z, q.w);

        // Writes " z x y" Euler angles (degrees) for BVH channel order Zrotation Xrotation Yrotation (R = Rz * Rx * Ry).
        static void AppendRotation(StringBuilder sb, Quaternion unityRotation)
        {
            Quaternion q = ToBvhRotation(unityRotation);
            float x = q.x, y = q.y, z = q.z, w = q.w;
            float m01 = 2f * (x * y - z * w);
            float m11 = 1f - 2f * (x * x + z * z);
            float m20 = 2f * (x * z - y * w);
            float m21 = 2f * (y * z + x * w);
            float m22 = 1f - 2f * (x * x + y * y);

            float rx = Mathf.Asin(Mathf.Clamp(m21, -1f, 1f));
            float rz = Mathf.Atan2(-m01, m11);
            float ry = Mathf.Atan2(-m20, m22);

            sb.Append(' ').Append(F(rz * Mathf.Rad2Deg))
              .Append(' ').Append(F(rx * Mathf.Rad2Deg))
              .Append(' ').Append(F(ry * Mathf.Rad2Deg));
        }

        // ---------------------------------------------------------------- helpers

        static string F(float v) => v.ToString("0.#####", Inv);

        static Quaternion[] Continuous(int n, Func<int, Quaternion> get)
        {
            var result = new Quaternion[n];
            for (int i = 0; i < n; i++)
            {
                Quaternion q = get(i);
                if (i > 0 && Quaternion.Dot(q, result[i - 1]) < 0f) q = new Quaternion(-q.x, -q.y, -q.z, -q.w);
                result[i] = q;
            }
            return result;
        }

        // One key per recorded frame (at its real timestamp), with linear-style tangents
        // so the curve follows the data without overshooting.
        static AnimationCurve MakeCurve(QmocFrame[] frames, Func<int, float> value)
        {
            int n = frames.Length;
            var keys = new Keyframe[n];
            for (int i = 0; i < n; i++) keys[i] = new Keyframe(frames[i].time, value(i));
            for (int i = 0; i < n; i++)
            {
                float inT = i > 0 ? Slope(keys[i - 1], keys[i]) : 0f;
                float outT = i < n - 1 ? Slope(keys[i], keys[i + 1]) : inT;
                if (i == 0) inT = outT;
                keys[i].inTangent = inT;
                keys[i].outTangent = outT;
            }
            return new AnimationCurve(keys);
        }

        static float Slope(Keyframe a, Keyframe b) => (b.value - a.value) / Mathf.Max(1e-6f, b.time - a.time);
    }
}
