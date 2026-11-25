// Quest Mocap Recorder - foot locking for recorded takes.
// Part of: quest-mocap-recorder (Sriram Pandian)
//
// Problem: the headset generates the legs, so feet slide over the floor while they should be planted,
// rotate whenever the hips turn, and float when the tracked hips are higher than the character's legs
// can reach.
//
// Steps:
//   1. Contact detection per ankle: planted when it is low (height above the floor) AND slow
//      (horizontal speed), with two thresholds per test (hysteresis) so it does not flicker.
//   2. Each contact gets ONE locked ankle position (mean over the contact, at the planted floor height)
//      and ONE locked foot rotation (the rotation when the foot landed).
//   3. A blend weight w goes 0 -> 1 -> 0 with smoothstep ramps around each contact.
//   4. Hip lowering: if a planted foot cannot reach its target even with the leg straight, the whole
//      body is lowered just enough (smoothed). Never raised.
//   5. Two-bone IK (law of cosines) turns hip and knee so the ankle reaches the blended target.
//   6. The foot's world rotation is slerped towards the locked rotation by w.
//
// Applies to the bone data, so it affects the generic clip and the BVH export.
// Humanoid clips are built from muscle values and are NOT changed by this step.

using System;
using System.Collections.Generic;
using UnityEngine;

namespace QuestMocap
{
    [Serializable]
    public class QmocFootLockSettings
    {
        [Tooltip("Ankle counts as planted below floor + heightOn, released above floor + heightOff (m).")]
        public float heightOn = 0.03f;
        public float heightOff = 0.06f;
        [Tooltip("Ankle counts as planted below speedOn, released above speedOff (m/s, horizontal).")]
        public float speedOn = 0.15f;
        public float speedOff = 0.30f;
        [Tooltip("Contacts shorter than this are ignored (s).")]
        public float minContactSeconds = 0.10f;
        [Tooltip("Ease in/out time around each contact (s).")]
        public float blendSeconds = 0.15f;
        [Tooltip("Also freeze the foot's rotation while planted (stops feet turning with the hips).")]
        public bool lockRotation = true;
        [Tooltip("Floor height = this percentile of ankle heights while the ankle is slow (speed < speedOn).")]
        public float floorPercentile = 10f;
        [Tooltip("Planted feet are held at the same (floor) height every time, instead of their average height.")]
        public bool constantPlantedHeight = true;
        [Tooltip("Lower the body when the tracked hips are too high for the legs to reach a planted foot.")]
        public bool lowerHipsToReach = true;
        [Tooltip("Moves the whole character up (+) or down (-) by this many metres, to make the soles touch your floor.")]
        public float floorOffset = 0f;
        [Tooltip("Give every bone its average length first (as BVH does). Without this, Meta's per-frame bone " +
                 "stretching moves locked feet again in the BVH export.")]
        public bool fixedBoneLengths = true;
    }

    public static class QmocFootLock
    {
        // Bone-name suffixes tried in order (Meta skeleton first, then Mixamo / Unity-style names).
        static readonly string[] UpperNames = { "LegUpper", "UpLeg", "UpperLeg" };
        static readonly string[] LowerNames = { "LegLower", "Leg", "LowerLeg" };
        static readonly string[] AnkleNames = { "FootTwist", "Foot" };

        class Leg
        {
            public string side;
            public int up, lo, an;
            public int contacts;
            public float[] weight;
            public Vector3[] targetP;
            public Quaternion[] targetQ;
            public Vector3[] origP;     // ankle as recorded
            public Quaternion[] origQ;
            public float[] speed;       // horizontal ankle speed, m/s (smoothed)
        }

        /// <summary>Locks planted feet in place. Returns a short report for the console.</summary>
        public static string Apply(QmocTake take, QmocFootLockSettings s)
        {
            int n = take.frames.Length;
            if (n < 3) return "foot lock skipped (take too short)";

            var parts = new List<string>();
            var legs = new List<Leg>();
            foreach (var side in new[] { "Left", "Right" })
            {
                int up = Find(take, side, UpperNames), lo = Find(take, side, LowerNames), an = Find(take, side, AnkleNames);
                if (up < 0 || lo < 0 || an < 0) { parts.Add($"{side}: leg bones not found"); continue; }
                legs.Add(new Leg { side = side, up = up, lo = lo, an = an });
            }
            if (legs.Count == 0) return "foot lock skipped (" + string.Join(", ", parts) + ")";

            if (s.fixedBoneLengths) parts.Add(UseAverageBoneLengths(take));

            // Record the original ankles and their speeds.
            var world = new WorldPose(take);
            foreach (var leg in legs) { leg.origP = new Vector3[n]; leg.origQ = new Quaternion[n]; }
            for (int f = 0; f < n; f++)
            {
                world.Compute(f);
                foreach (var leg in legs)
                {
                    leg.origP[f] = world.pos[leg.an];
                    leg.origQ[f] = world.rot[leg.an];
                }
            }
            foreach (var leg in legs) leg.speed = HorizontalSpeed(take, leg.origP);

            // Floor = low percentile of ankle heights while the ankle is slow (i.e. probably planted).
            // Using only slow frames keeps crouching, sitting or tracking dips from dragging the floor down.
            var heights = new List<float>();
            foreach (var leg in legs)
                for (int f = 0; f < n; f++)
                    if (leg.speed[f] < s.speedOn) heights.Add(leg.origP[f].y);
            if (heights.Count < 10)
                foreach (var leg in legs) foreach (var p in leg.origP) heights.Add(p.y);
            heights.Sort();
            float floor = heights[Mathf.Clamp((int)(heights.Count * s.floorPercentile / 100f), 0, heights.Count - 1)];

            foreach (var leg in legs) FindContacts(take, s, leg, floor);

            float maxDrop = s.lowerHipsToReach ? LowerHips(take, legs) : 0f;

            foreach (var leg in legs) parts.Add(SolveLeg(take, s, leg));

            if (maxDrop > 0f) parts.Add($"body lowered up to {maxDrop * 100f:F1} cm so planted feet reach the floor");

            if (Mathf.Abs(s.floorOffset) > 1e-6f)
            {
                ShiftBody(take, s.floorOffset);
                parts.Add($"whole body moved {s.floorOffset * 100f:+0.0;-0.0} cm");
            }

            return $"foot lock (floor {floor:F3} m):\n    " + string.Join("\n    ", parts);
        }

        // ------------------------------------------------------------------ 1-3: contacts and targets

        static void FindContacts(QmocTake take, QmocFootLockSettings s, Leg leg, float floor)
        {
            int n = take.frames.Length;
            float[] speed = leg.speed;

            var segments = new List<(int start, int end)>(); // end exclusive
            bool on = false; int segStart = 0;
            for (int f = 0; f <= n; f++)
            {
                bool next = false;
                if (f < n)
                {
                    float h = leg.origP[f].y - floor;
                    next = on ? !(h > s.heightOff || speed[f] > s.speedOff)
                              : (h < s.heightOn && speed[f] < s.speedOn);
                }
                if (next && !on) segStart = f;
                if (!next && on && take.frames[f - 1].time - take.frames[segStart].time >= s.minContactSeconds)
                    segments.Add((segStart, f));
                on = next;
            }

            leg.contacts = segments.Count;
            leg.weight = new float[n];
            leg.targetP = (Vector3[])leg.origP.Clone();
            leg.targetQ = (Quaternion[])leg.origQ.Clone();
            foreach (var (start, end) in segments)
            {
                Vector3 lockP = Vector3.zero;
                for (int f = start; f < end; f++) lockP += leg.origP[f];
                lockP /= end - start;
                lockP.y = s.constantPlantedHeight ? floor : Mathf.Max(lockP.y, floor);
                Quaternion lockQ = leg.origQ[start];
                float t0 = take.frames[start].time, t1 = take.frames[end - 1].time;

                for (int f = 0; f < n; f++)
                {
                    float t = take.frames[f].time, w;
                    if (f >= start && f < end) w = 1f;
                    else if (t < t0 && t >= t0 - s.blendSeconds) w = SmoothStep(1f - (t0 - t) / s.blendSeconds);
                    else if (t > t1 && t <= t1 + s.blendSeconds) w = SmoothStep(1f - (t - t1) / s.blendSeconds);
                    else continue;
                    if (w > leg.weight[f]) { leg.weight[f] = w; leg.targetP[f] = lockP; leg.targetQ[f] = lockQ; }
                }
            }
        }

        // ------------------------------------------------------------------ 4: hip lowering

        // For a straight leg of length L, the highest hip that still reaches target T is
        //   hipY_max = T.y + sqrt(L^2 - horizontal distance^2).
        // If the tracked hip is higher, lower the body by the difference (weighted by contact).
        static float LowerHips(QmocTake take, List<Leg> legs)
        {
            const float reach = 0.995f; // keep the knee very slightly bent: avoids snapping at full extension
            int n = take.frames.Length;
            var drop = new float[n];
            var world = new WorldPose(take);
            for (int f = 0; f < n; f++)
            {
                world.Compute(f);
                foreach (var leg in legs)
                {
                    float w = leg.weight[f];
                    if (w <= 0f) continue;
                    Vector3 hip = world.pos[leg.up];
                    float L = reach * ((world.pos[leg.lo] - hip).magnitude + (world.pos[leg.an] - world.pos[leg.lo]).magnitude);
                    Vector3 target = Vector3.Lerp(leg.origP[f], leg.targetP[f], w);
                    Vector3 d = target - hip;
                    float horiz2 = d.x * d.x + d.z * d.z;
                    float maxHipY = target.y + Mathf.Sqrt(Mathf.Max(L * L - horiz2, 0f));
                    drop[f] = Mathf.Max(drop[f], w * Mathf.Max(hip.y - maxHipY, 0f));
                }
            }
            drop = MovingAverage(drop, 9);

            float maxDrop = 0f;
            for (int f = 0; f < n; f++)
            {
                if (drop[f] <= 0f) continue;
                var fr = take.frames[f];
                fr.positions[0] += Quaternion.Inverse(fr.rootRotation) * new Vector3(0f, -drop[f], 0f);
                maxDrop = Mathf.Max(maxDrop, drop[f]);
            }
            return maxDrop;
        }

        // ------------------------------------------------------------------ 5-6: IK and foot rotation

        static string SolveLeg(QmocTake take, QmocFootLockSettings s, Leg leg)
        {
            int n = take.frames.Length;
            var world = new WorldPose(take);
            float slideBefore = 0f, slideAfter = 0f, floatSum = 0f; int planted = 0;
            Vector3 lastAxis = Vector3.right, prevAfter = Vector3.zero;

            for (int f = 0; f < n; f++)
            {
                var frame = take.frames[f];
                float w = leg.weight[f];
                world.Compute(f);

                if (w > 0f)
                {
                    Vector3 a = world.pos[leg.up], b = world.pos[leg.lo], c = world.pos[leg.an];
                    Vector3 target = Vector3.Lerp(leg.origP[f], leg.targetP[f], w);

                    Vector3 bendAxis = Vector3.Cross(c - a, b - a);
                    if (bendAxis.sqrMagnitude < 1e-12f) bendAxis = lastAxis; // straight leg: keep last bend plane
                    bendAxis.Normalize(); lastAxis = bendAxis;

                    TwoBoneIK(a, b, c, target, bendAxis, out Quaternion rHip, out Quaternion rKnee);
                    // A world-space rotation R on a bone: newLocal = local * inverse(world) * R * world
                    frame.rotations[leg.up] = frame.rotations[leg.up] * (Quaternion.Inverse(world.rot[leg.up]) * rHip * world.rot[leg.up]);
                    frame.rotations[leg.lo] = frame.rotations[leg.lo] * (Quaternion.Inverse(world.rot[leg.lo]) * rKnee * world.rot[leg.lo]);

                    if (s.lockRotation)
                    {
                        world.Compute(f); // the ankle's parents have moved
                        Quaternion want = Quaternion.Slerp(leg.origQ[f], leg.targetQ[f], w);
                        int parent = take.bones[leg.an].parent;
                        Quaternion parentWorld = parent >= 0 ? world.rot[parent] : frame.rootRotation;
                        frame.rotations[leg.an] = Quaternion.Inverse(parentWorld) * want;
                    }
                    world.Compute(f);
                }

                Vector3 after = world.pos[leg.an];
                if (w > 0.999f && f > 0)
                {
                    slideBefore += Flat(leg.origP[f] - leg.origP[f - 1]);
                    slideAfter += Flat(after - prevAfter);
                    floatSum += Mathf.Max(after.y - leg.targetP[f].y, 0f);
                    planted++;
                }
                prevAfter = after;
            }

            float meanFloat = planted > 0 ? floatSum / planted : 0f;
            return $"{leg.side}: {leg.contacts} contacts, planted sliding {slideBefore:F2} -> {slideAfter:F2} m, " +
                   $"mean float while planted {meanFloat * 100f:F1} cm";
        }

        /// <summary>
        /// Analytic two-bone IK. a = hip, b = knee, c = ankle, t = target.
        /// Law of cosines gives the hip and knee angles that put the ankle at distance |t - a|;
        /// a final rotation about the hip swings the leg to point at t.
        /// Outputs world-space rotations for the hip (rHip) and knee (rKnee) joints.
        /// </summary>
        public static void TwoBoneIK(Vector3 a, Vector3 b, Vector3 c, Vector3 t, Vector3 bendAxis,
                                     out Quaternion rHip, out Quaternion rKnee)
        {
            float lab = (b - a).magnitude, lcb = (b - c).magnitude;
            float lat = Mathf.Clamp((t - a).magnitude, Mathf.Abs(lab - lcb) + 1e-4f, lab + lcb - 1e-4f);

            float hip0 = Angle(c - a, b - a);   // current angle at the hip, between thigh and hip->ankle
            float knee0 = Angle(a - b, c - b);  // current knee angle
            float swing = Angle(c - a, t - a);  // angle between hip->ankle and hip->target

            // law of cosines: lcb^2 = lab^2 + lat^2 - 2 lab lat cos(hip1)
            float hip1 = Mathf.Acos(Mathf.Clamp((lcb * lcb - lab * lab - lat * lat) / (-2f * lab * lat), -1f, 1f));
            // lat^2 = lab^2 + lcb^2 - 2 lab lcb cos(knee1)
            float knee1 = Mathf.Acos(Mathf.Clamp((lat * lat - lab * lab - lcb * lcb) / (-2f * lab * lcb), -1f, 1f));

            Vector3 swingAxis = Vector3.Cross(c - a, t - a);
            swingAxis = swingAxis.sqrMagnitude < 1e-12f ? bendAxis : swingAxis.normalized;

            Quaternion r0 = Quaternion.AngleAxis((hip1 - hip0) * Mathf.Rad2Deg, bendAxis);
            Quaternion r2 = Quaternion.AngleAxis(swing * Mathf.Rad2Deg, swingAxis);
            rHip = r2 * r0;
            rKnee = Quaternion.AngleAxis((knee1 - knee0) * Mathf.Rad2Deg, bendAxis);
        }

        // ------------------------------------------------------------------ helpers

        /// <summary>
        /// The retargeter stretches bones every frame (a thigh varied 30-44 cm in one take). BVH can only
        /// store one length per bone, its average, so a foot locked with the stretching bones moves again
        /// in the BVH. Setting every bone to its average length first makes Unity and BVH agree.
        /// The root chain (e.g. Root -> Hips) keeps its per-frame position: that is the body's motion.
        /// </summary>
        public static string UseAverageBoneLengths(QmocTake take)
        {
            int nb = take.bones.Length, n = take.frames.Length;
            var childCount = new int[nb];
            int root = -1;
            for (int i = 0; i < nb; i++)
            {
                int p = take.bones[i].parent;
                if (p >= 0) childCount[p]++; else if (root < 0) root = i;
            }
            // Same folding as the BVH export: single-child bones from the root down to the first branch.
            var keep = new bool[nb];
            int b = root;
            while (true)
            {
                keep[b] = true;
                if (childCount[b] != 1) break;
                int next = -1;
                for (int i = 0; i < nb; i++) if (take.bones[i].parent == b) { next = i; break; }
                b = next;
            }

            var mean = new Vector3[nb];
            foreach (var fr in take.frames)
                for (int i = 0; i < nb; i++) mean[i] += fr.positions[i];
            for (int i = 0; i < nb; i++) mean[i] /= Mathf.Max(1, n);

            float maxChange = 0f;
            foreach (var fr in take.frames)
                for (int i = 0; i < nb; i++)
                {
                    if (keep[i]) continue;
                    maxChange = Mathf.Max(maxChange, (fr.positions[i] - mean[i]).magnitude);
                    fr.positions[i] = mean[i];
                }
            return $"bones set to average length (largest change {maxChange * 100f:F1} cm)";
        }

        static float[] HorizontalSpeed(QmocTake take, Vector3[] p)
        {
            int n = p.Length;
            var speed = new float[n];
            for (int f = 0; f < n; f++)
            {
                int a = Mathf.Max(f - 1, 0), b = Mathf.Min(f + 1, n - 1);
                float dt = Mathf.Max(take.frames[b].time - take.frames[a].time, 1e-4f);
                Vector3 d = p[b] - p[a]; d.y = 0f;
                speed[f] = d.magnitude / dt;
            }
            return MovingAverage(speed, 5);
        }

        static void ShiftBody(QmocTake take, float dy)
        {
            // Move the skeleton root (bone 0) in world space; everything below it follows.
            foreach (var fr in take.frames)
                fr.positions[0] += Quaternion.Inverse(fr.rootRotation) * new Vector3(0f, dy, 0f);
        }

        static int Find(QmocTake take, string side, string[] suffixes)
        {
            foreach (var suffix in suffixes)
                for (int i = 0; i < take.bones.Length; i++)
                {
                    string nm = take.bones[i].name;
                    int colon = nm.LastIndexOf(':'); // e.g. "mixamorig:LeftUpLeg"
                    if (colon >= 0) nm = nm.Substring(colon + 1);
                    if (nm == side + suffix) return i;
                }
            return -1;
        }

        static float Angle(Vector3 u, Vector3 v)
        {
            return Mathf.Acos(Mathf.Clamp(Vector3.Dot(u.normalized, v.normalized), -1f, 1f));
        }

        static float SmoothStep(float x)
        {
            x = Mathf.Clamp01(x);
            return x * x * (3f - 2f * x);
        }

        static float Flat(Vector3 d)
        {
            d.y = 0f;
            return d.magnitude;
        }

        static float[] MovingAverage(float[] x, int width)
        {
            var y = new float[x.Length];
            int h = width / 2;
            for (int i = 0; i < x.Length; i++)
            {
                float sum = 0f; int count = 0;
                for (int k = i - h; k <= i + h; k++) { sum += x[Mathf.Clamp(k, 0, x.Length - 1)]; count++; }
                y[i] = sum / count;
            }
            return y;
        }

        /// <summary>World-space pose of every bone for one frame (forward kinematics).</summary>
        class WorldPose
        {
            readonly QmocTake take;
            public readonly Vector3[] pos;
            public readonly Quaternion[] rot;

            public WorldPose(QmocTake take)
            {
                this.take = take;
                pos = new Vector3[take.bones.Length];
                rot = new Quaternion[take.bones.Length];
            }

            // Bones are stored parents-first (GetComponentsInChildren order), so one pass is enough.
            public void Compute(int f)
            {
                var fr = take.frames[f];
                for (int i = 0; i < take.bones.Length; i++)
                {
                    int p = take.bones[i].parent;
                    Vector3 pp = p >= 0 ? pos[p] : fr.rootPosition;
                    Quaternion pq = p >= 0 ? rot[p] : fr.rootRotation;
                    rot[i] = pq * fr.rotations[i];
                    pos[i] = pp + pq * fr.positions[i];
                }
            }
        }
    }
}
