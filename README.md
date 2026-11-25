# Quest Mocap Recorder

Turn a **Meta Quest 3** into a standalone motion-capture recorder: full body and fingers at 72 Hz, recorded on the headset, exported to Unity animation clips and **BVH** (Blender, robot retargeting tools).

Built with Unity 6 and Meta's Movement SDK. No PC, cameras or suit needed while recording.

![Demo](docs/demo.gif)

## Features

- **On-headset recorder**: records 117 bones and 95 humanoid muscle values per frame into a documented binary format (`.qmoc`).
- **Exporters**: Unity humanoid clip, generic clip, and BVH. The BVH export reproduces the recorded joint rotations exactly (verified with forward kinematics).
- **Cleanup filter**: glitch repair plus a zero-phase One Euro filter tuned per body part. Hand and finger jitter reduced **13–17x** on a 72-second take.
- **Foot locking**: contact detection, two-bone IK and hip lowering. Planted-foot sliding reduced by **about 97%** (1.99 m to 0.05 m on a 40-second walking take).
- **Ghost replay**: see earlier takes in passthrough, at the right place in the room and in sync with the new take, to record several characters of one scene by yourself.
- **Mirror**: a virtual mirror placed in front of you at startup, to check your performance while recording.

## Results

**Cleanup filter** on a 72-second take: tracking glitches removed and jitter reduced, while staying within about 1.3° of the real motion.

![Filter results](docs/filter_results.png)

**Foot locking**: the ankle stays fixed while the foot is planted (green) and moves only during steps.

![Foot locking results](docs/footlock_results.png)

## How it works

```
Quest 3 body + hand tracking
        |
Movement SDK retargeting  ->  character in Unity
        |
MocapRecorder (LateUpdate, 72 Hz)  ->  take_YYYYMMDD_HHMMSS.qmoc  (on the headset)
        |
Unity Editor: Tools > Quest Mocap > Import
        |-- QmocFilter     glitch repair + zero-phase One Euro filter
        |-- QmocFootLock   contacts -> locked targets -> hip lowering -> two-bone IK
        |
        |-- humanoid .anim   (any humanoid character)
        |-- generic .anim    (this rig)
        `-- .bvh             (Blender, robot retargeting)
```

| Script | Role |
| --- | --- |
| `MocapRecorder.cs` | Records the tracked character every frame (A / X to start and stop, 3 s countdown) |
| `QmocTake.cs` | Reads `.qmoc` files; file format documented at the top |
| `QmocFilter.cs` | Glitch repair and zero-phase One Euro filtering |
| `QmocFootLock.cs` | Foot contact detection, hip lowering and two-bone IK |
| `GhostReplay.cs` | Replays earlier takes as see-through ghosts |
| `MirrorPlacer.cs` | Places the mirror in front of the user |
| `Editor/QmocImporter.cs` | Builds animation clips and BVH from a take |

### Key methods

- **One Euro filter** (Casiez et al., CHI 2012): a low-pass filter whose cut-off rises with speed, so slow motion is smoothed strongly and fast motion keeps little lag. Run forwards and backwards (zero-phase) because takes are processed offline.
- **Two-bone IK**: the law of cosines gives the hip and knee angles that place the ankle on its locked position; a final rotation about the hip points the leg at the target.
- **BVH conversion**: Unity is left-handed, BVH right-handed. Positions are mirrored on X and quaternions converted as (x, y, z, w) -> (x, -y, -z, w), then written as ZXY Euler angles.

## Setup

Requirements: Unity 6 (6000.x) with URP, Meta XR SDK, Meta Movement SDK (`https://github.com/oculus-samples/Unity-Movement.git`), a Meta Quest 3 with developer mode.

1. Add the Camera Rig, Passthrough and Character Retargeter building blocks; enable full-body tracking and hand tracking in OVRManager. Set **Tracking Origin Type** to **Stage**.
2. Add `MocapRecorder` to the scene and assign the retargeted character's Animator and skeleton root.
3. Optional: add `GhostReplay` with one or more ghost copies of the character, and `MirrorPlacer` for the mirror.
4. Build to the Quest. Takes are saved in `Android/data/<package>/files/Takes`.
5. Copy a take to the PC and import it with **Tools > Quest Mocap > Import .qmoc Take (cleaned + foot lock)**.

### Controls

| Button | Action |
| --- | --- |
| A / X | Start countdown / stop recording |
| B | Show older takes as ghosts |
| Y | Show / hide ghosts |
| Left thumbstick click | Place the mirror in front of you |

## Known limitations

- **Legs are generated** by Meta's model from the upper body. Sitting can turn into kneeling, and leg poses are estimates. Measured leg data needs extra sensors (planned).
- **Self-contact**: the retargeter copies joint angles, not hand positions, so hands on the chest or face may not touch on a character with different proportions.
- **No face tracking** on Quest 3; face capture is planned separately.
- Foot locking changes the generic clip and BVH, not the humanoid clip.

## Roadmap

- [x] On-headset recorder, BVH export, cleanup filter
- [x] Foot locking
- [x] Ghost replay for multi-character scenes
- [ ] Record Meta's raw tracking skeleton and correct hand contact with arm IK
- [ ] Robot retargeting: BVH -> GMR -> Unitree G1 in MuJoCo
- [ ] Face capture (phone or webcam)
- [ ] Low-cost IMU leg trackers and finger glove

## Author

Sriram Pandian, M2 Advanced Robotics (CORO-IMARO), Centrale Nantes.
