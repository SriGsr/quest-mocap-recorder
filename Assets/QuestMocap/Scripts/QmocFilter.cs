// Quest Mocap Recorder - cleanup filter for recorded takes.
// Part of: quest-mocap-recorder (Sriram Pandian)
//
// Two stages, applied per bone (and per humanoid muscle):
//   1. Glitch removal: a jump bigger than `glitchJumpDegrees` in one frame that comes back within
//      `glitchMaxSeconds` is a tracking glitch -> replaced by a smooth in-between.
//      A jump that does NOT come back (e.g. switching from controllers to hands) is eased in over
//      `switchBlendSeconds` instead of snapping.
//   2. Zero-phase One Euro filter (Casiez et al., 2012): smooths strongly when slow, lightly when
//      fast; run forwards and then backwards so the result has no lag.
// Cut-off frequencies are lower (smoother) for fingers and hands, higher for the body.
// The raw .qmoc file is never changed; filtering happens on import.

using System;
using UnityEngine;

namespace QuestMocap
{
    [Serializable]
    public class QmocFilterSettings
    {
        [Header("Glitch removal")]
        public bool removeGlitches = true;
        public float glitchJumpDegrees = 25f;
        public float glitchMaxSeconds = 1f;
        public float switchBlendSeconds = 0.25f;

        [Header("Smoothing (One Euro min cut-off, Hz; lower = smoother)")]
        public bool smooth = true;
        public float fingerCutoff = 1.0f;
        public float handCutoff = 1.5f;
        public float armCutoff = 2.5f;
        public float bodyCutoff = 4.0f;
        public float positionCutoff = 3.0f;
        [Tooltip("How much faster motion raises the cut-off (per degree/second).")]
        public float beta = 0.01f;
    }

    public static class QmocFilter
    {
        // Roughly how many degrees one unit of a Unity humanoid muscle corresponds to.
        const float DegreesPerMuscleUnit = 100f;

        public struct Report
        {
            public int glitchFramesFixed;
            public int switchFramesEased;
            public override string ToString() =>
                $"{glitchFramesFixed} glitch bone-frames repaired, {switchFramesEased} bone-frames eased (tracking source switches); counts add up all bones";
        }

        /// <summary>Cleans the take in place and returns what was fixed.</summary>
        public static Report Apply(QmocTake take, QmocFilterSettings s)
        {
            var report = new Report();
            QmocFrame[] fr = take.frames;
            int n = fr.Length;
            if (n < 3) return report;

            float[] t = new float[n];
            for (int i = 0; i < n; i++) t[i] = fr[i].time;

            // Bones: rotations (with glitch removal) and positions.
            for (int b = 0; b < take.bones.Length; b++)
            {
                int bone = b;
                float cutoff = CutoffFor(take.bones[b].name, s);

                var rot = new Quaternion[n];
                for (int i = 0; i < n; i++) rot[i] = fr[i].rotations[bone];
                FilterRotations(rot, t, cutoff, s, ref report);
                for (int i = 0; i < n; i++) fr[i].rotations[bone] = rot[i];

                if (s.smooth)
                {
                    var pos = new Vector3[n];
                    for (int i = 0; i < n; i++) pos[i] = fr[i].positions[bone];
                    FilterPositions(pos, t, s.positionCutoff);
                    for (int i = 0; i < n; i++) fr[i].positions[bone] = pos[i];
                }
            }

            // Character root and humanoid body.
            {
                var rot = new Quaternion[n];
                var pos = new Vector3[n];
                for (int i = 0; i < n; i++) { rot[i] = fr[i].rootRotation; pos[i] = fr[i].rootPosition; }
                FilterRotations(rot, t, s.bodyCutoff, s, ref report);
                if (s.smooth) FilterPositions(pos, t, s.positionCutoff);
                for (int i = 0; i < n; i++) { fr[i].rootRotation = rot[i]; fr[i].rootPosition = pos[i]; }
            }

            if (take.humanoid)
            {
                var rot = new Quaternion[n];
                var pos = new Vector3[n];
                for (int i = 0; i < n; i++) { rot[i] = fr[i].bodyRotation; pos[i] = fr[i].bodyPosition; }
                FilterRotations(rot, t, s.bodyCutoff, s, ref report);
                if (s.smooth) FilterPositions(pos, t, s.positionCutoff);
                for (int i = 0; i < n; i++) { fr[i].bodyRotation = rot[i]; fr[i].bodyPosition = pos[i]; }

                string[] muscleNames = HumanTrait.MuscleName;
                var v = new float[n];
                for (int m = 0; m < take.muscleCount; m++)
                {
                    string muscleName = m < muscleNames.Length ? muscleNames[m] : "";
                    for (int i = 0; i < n; i++) v[i] = fr[i].muscles[m];
                    if (s.removeGlitches)
                        DespikeScalar(v, t, s.glitchJumpDegrees / DegreesPerMuscleUnit, s, ref report);
                    if (s.smooth)
                        OneEuroScalarZeroPhase(v, t, CutoffFor(muscleName, s), s.beta * DegreesPerMuscleUnit);
                    for (int i = 0; i < n; i++) fr[i].muscles[m] = v[i];
                }
            }

            return report;
        }

        // ------------------------------------------------------------------ categories

        static float CutoffFor(string name, QmocFilterSettings s)
        {
            string n = name.ToLowerInvariant();
            bool finger = !n.Contains("spine") &&
                          (n.Contains("thumb") || n.Contains("index") || n.Contains("middle") ||
                           n.Contains("ring") || n.Contains("pinky") || n.Contains("little"));
            if (finger) return s.fingerCutoff;
            if (n.Contains("wrist") || n.Contains("hand")) return s.handCutoff;
            if (n.Contains("arm") || n.Contains("shoulder") || n.Contains("elbow")) return s.armCutoff;
            return s.bodyCutoff;
        }

        // ------------------------------------------------------------------ rotations

        static void FilterRotations(Quaternion[] q, float[] t, float cutoff, QmocFilterSettings s, ref Report report)
        {
            MakeContinuous(q);
            if (s.removeGlitches) DespikeRotations(q, t, s, ref report);
            if (s.smooth)
            {
                OneEuroRotations(q, t, cutoff, s.beta, forward: true);
                OneEuroRotations(q, t, cutoff, s.beta, forward: false);
            }
        }

        static void MakeContinuous(Quaternion[] q)
        {
            for (int i = 1; i < q.Length; i++)
                if (Quaternion.Dot(q[i], q[i - 1]) < 0f) q[i] = new Quaternion(-q[i].x, -q[i].y, -q[i].z, -q[i].w);
        }

        static void DespikeRotations(Quaternion[] q, float[] t, QmocFilterSettings s, ref Report report)
        {
            int n = q.Length;
            int k = 1;
            while (k < n)
            {
                if (Quaternion.Angle(q[k], q[k - 1]) <= s.glitchJumpDegrees) { k++; continue; }

                Quaternion before = q[k - 1];
                int end = -1;
                for (int j = k + 1; j < n && t[j] - t[k - 1] <= s.glitchMaxSeconds; j++)
                    if (Quaternion.Angle(q[j], before) < s.glitchJumpDegrees * 0.6f) { end = j; break; }

                if (end >= 0) report.glitchFramesFixed += end - k;
                else
                {
                    end = k;
                    while (end < n - 1 && t[end] - t[k - 1] < s.switchBlendSeconds) end++;
                    report.switchFramesEased += end - k;
                }

                Quaternion after = q[end];
                float t0 = t[k - 1], t1 = t[end];
                for (int m = k; m < end; m++)
                    q[m] = Quaternion.Slerp(before, after, SmoothStep((t[m] - t0) / Mathf.Max(1e-6f, t1 - t0)));
                k = Mathf.Max(end, k + 1); // always move forward (a glitch on the last frame must not loop forever)
            }
        }

        static void OneEuroRotations(Quaternion[] q, float[] t, float minCutoff, float beta, bool forward)
        {
            int n = q.Length;
            int start = forward ? 0 : n - 1, step = forward ? 1 : -1;
            Quaternion prev = q[start];
            float speed = 0f;
            for (int i = start + step; i >= 0 && i < n; i += step)
            {
                float dt = Mathf.Max(1e-4f, Mathf.Abs(t[i] - t[i - step]));
                float rawSpeed = Quaternion.Angle(prev, q[i]) / dt; // degrees per second
                speed += Alpha(1f, dt) * (rawSpeed - speed);
                float cutoff = minCutoff + beta * speed;
                prev = Quaternion.Slerp(prev, q[i], Alpha(cutoff, dt));
                q[i] = prev;
            }
        }

        // ------------------------------------------------------------------ positions and scalars

        static void FilterPositions(Vector3[] p, float[] t, float cutoff)
        {
            int n = p.Length;
            var x = new float[n];
            for (int axis = 0; axis < 3; axis++)
            {
                for (int i = 0; i < n; i++) x[i] = p[i][axis];
                OneEuroScalarZeroPhase(x, t, cutoff, 1f);
                for (int i = 0; i < n; i++) p[i][axis] = x[i];
            }
        }

        static void DespikeScalar(float[] v, float[] t, float jump, QmocFilterSettings s, ref Report report)
        {
            int n = v.Length;
            int k = 1;
            while (k < n)
            {
                if (Mathf.Abs(v[k] - v[k - 1]) <= jump) { k++; continue; }

                float before = v[k - 1];
                int end = -1;
                for (int j = k + 1; j < n && t[j] - t[k - 1] <= s.glitchMaxSeconds; j++)
                    if (Mathf.Abs(v[j] - before) < jump * 0.6f) { end = j; break; }

                if (end >= 0) report.glitchFramesFixed += end - k;
                else
                {
                    end = k;
                    while (end < n - 1 && t[end] - t[k - 1] < s.switchBlendSeconds) end++;
                    report.switchFramesEased += end - k;
                }

                float after = v[end], t0 = t[k - 1], t1 = t[end];
                for (int m = k; m < end; m++)
                    v[m] = Mathf.Lerp(before, after, SmoothStep((t[m] - t0) / Mathf.Max(1e-6f, t1 - t0)));
                k = Mathf.Max(end, k + 1); // always move forward (a glitch on the last frame must not loop forever)
            }
        }

        static void OneEuroScalarZeroPhase(float[] v, float[] t, float minCutoff, float beta)
        {
            OneEuroScalar(v, t, minCutoff, beta, forward: true);
            OneEuroScalar(v, t, minCutoff, beta, forward: false);
        }

        static void OneEuroScalar(float[] v, float[] t, float minCutoff, float beta, bool forward)
        {
            int n = v.Length;
            int start = forward ? 0 : n - 1, step = forward ? 1 : -1;
            float prev = v[start], speed = 0f;
            for (int i = start + step; i >= 0 && i < n; i += step)
            {
                float dt = Mathf.Max(1e-4f, Mathf.Abs(t[i] - t[i - step]));
                float rawSpeed = Mathf.Abs(v[i] - prev) / dt;
                speed += Alpha(1f, dt) * (rawSpeed - speed);
                float cutoff = minCutoff + beta * speed;
                prev += Alpha(cutoff, dt) * (v[i] - prev);
                v[i] = prev;
            }
        }

        // ------------------------------------------------------------------ helpers

        static float Alpha(float cutoffHz, float dt)
        {
            float tau = 1f / (2f * Mathf.PI * cutoffHz);
            return 1f / (1f + tau / dt);
        }

        static float SmoothStep(float u)
        {
            u = Mathf.Clamp01(u);
            return u * u * (3f - 2f * u);
        }
    }
}
