// Quest Mocap Recorder - reader for .qmoc take files (works in the Editor and at runtime).
// Part of: quest-mocap-recorder (Sriram Pandian)
//
// File layout (version 1, little-endian, strings are .NET BinaryWriter strings):
//   int    magic ("QMOC" = 0x434F4D51)
//   int    version
//   string characterName
//   string recordedUtc (ISO 8601)
//   bool   humanoid
//   int    muscleCount (0 if not humanoid)
//   int    boneCount
//   boneCount x { string path, int parentIndex, Vector3 restLocalPosition, Quaternion restLocalRotation }
//   int    frameCount
//   frameCount x {
//       float time
//       Vector3 rootPosition, Quaternion rootRotation              (character root, world space)
//       if humanoid: Vector3 bodyPosition, Quaternion bodyRotation, float[muscleCount] muscles
//       boneCount x { Vector3 localPosition, Quaternion localRotation }
//   }

using System;
using System.IO;
using UnityEngine;

namespace QuestMocap
{
    public class QmocBone
    {
        public string path;          // relative to the character root, e.g. "Root/Hips/SpineLower"
        public string name;          // last part of the path
        public int parent;           // index into bones, -1 for the skeleton root
        public Vector3 restPosition; // local position at the start of the take
        public Quaternion restRotation;
    }

    public class QmocFrame
    {
        public float time;
        public Vector3 rootPosition;
        public Quaternion rootRotation;
        public Vector3 bodyPosition;
        public Quaternion bodyRotation;
        public float[] muscles;
        public Vector3[] positions;   // per bone, local
        public Quaternion[] rotations; // per bone, local
    }

    public class QmocTake
    {
        public int version;
        public string characterName;
        public string recordedUtc;
        public bool humanoid;
        public int muscleCount;
        public QmocBone[] bones;
        public QmocFrame[] frames;

        public float Duration => frames.Length > 0 ? frames[frames.Length - 1].time : 0f;

        public static QmocTake Load(string filePath)
        {
            using (var r = new BinaryReader(File.OpenRead(filePath)))
            {
                if (r.ReadInt32() != MocapRecorder.FileMagic)
                    throw new InvalidDataException("Not a .qmoc file: " + filePath);

                var take = new QmocTake();
                take.version = r.ReadInt32();
                if (take.version != 1)
                    throw new InvalidDataException("Unsupported .qmoc version " + take.version);

                take.characterName = r.ReadString();
                take.recordedUtc = r.ReadString();
                take.humanoid = r.ReadBoolean();
                take.muscleCount = r.ReadInt32();

                int boneCount = r.ReadInt32();
                take.bones = new QmocBone[boneCount];
                for (int i = 0; i < boneCount; i++)
                {
                    var b = new QmocBone();
                    b.path = r.ReadString();
                    b.name = b.path.Substring(b.path.LastIndexOf('/') + 1);
                    b.parent = r.ReadInt32();
                    b.restPosition = ReadVector3(r);
                    b.restRotation = ReadQuaternion(r);
                    take.bones[i] = b;
                }

                int frameCount = r.ReadInt32();
                take.frames = new QmocFrame[frameCount];
                for (int f = 0; f < frameCount; f++)
                {
                    var fr = new QmocFrame();
                    fr.time = r.ReadSingle();
                    fr.rootPosition = ReadVector3(r);
                    fr.rootRotation = ReadQuaternion(r);
                    if (take.humanoid)
                    {
                        fr.bodyPosition = ReadVector3(r);
                        fr.bodyRotation = ReadQuaternion(r);
                        fr.muscles = new float[take.muscleCount];
                        for (int m = 0; m < take.muscleCount; m++) fr.muscles[m] = r.ReadSingle();
                    }
                    fr.positions = new Vector3[boneCount];
                    fr.rotations = new Quaternion[boneCount];
                    for (int i = 0; i < boneCount; i++)
                    {
                        fr.positions[i] = ReadVector3(r);
                        fr.rotations[i] = ReadQuaternion(r);
                    }
                    take.frames[f] = fr;
                }
                return take;
            }
        }

        /// <summary>Pose at any time, interpolated between the two nearest recorded frames.</summary>
        public QmocFrame Sample(float t)
        {
            if (frames.Length == 0) return null;
            if (t <= frames[0].time) return frames[0];
            if (t >= Duration) return frames[frames.Length - 1];

            // Binary search for the frame just before t.
            int lo = 0, hi = frames.Length - 1;
            while (hi - lo > 1)
            {
                int mid = (lo + hi) / 2;
                if (frames[mid].time <= t) lo = mid; else hi = mid;
            }
            QmocFrame a = frames[lo], b = frames[hi];
            float k = (t - a.time) / Mathf.Max(1e-6f, b.time - a.time);

            var o = new QmocFrame
            {
                time = t,
                rootPosition = Vector3.Lerp(a.rootPosition, b.rootPosition, k),
                rootRotation = Quaternion.Slerp(a.rootRotation, b.rootRotation, k),
                positions = new Vector3[bones.Length],
                rotations = new Quaternion[bones.Length]
            };
            if (humanoid)
            {
                o.bodyPosition = Vector3.Lerp(a.bodyPosition, b.bodyPosition, k);
                o.bodyRotation = Quaternion.Slerp(a.bodyRotation, b.bodyRotation, k);
                o.muscles = new float[muscleCount];
                for (int m = 0; m < muscleCount; m++) o.muscles[m] = Mathf.Lerp(a.muscles[m], b.muscles[m], k);
            }
            for (int i = 0; i < bones.Length; i++)
            {
                o.positions[i] = Vector3.Lerp(a.positions[i], b.positions[i], k);
                o.rotations[i] = Quaternion.Slerp(a.rotations[i], b.rotations[i], k);
            }
            return o;
        }

        static Vector3 ReadVector3(BinaryReader r) => new Vector3(r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
        static Quaternion ReadQuaternion(BinaryReader r) => new Quaternion(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
    }
}
