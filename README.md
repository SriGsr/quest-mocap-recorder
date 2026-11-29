# Quest Mocap Recorder

Motion capture with just a **Meta Quest 3**: record full-body and finger motion on the headset, then export it to Unity and Blender (BVH).

Built with Unity 6 and Meta's Movement SDK.

## What it does

- **Records** body and finger motion at 72 Hz on the headset, without a PC, cameras or suit.
- **Cleans** the recording: removes tracking glitches and smooths jitter.
- **Locks the feet** to the floor, so they don't slide while standing.
- **Ghost replay**: shows earlier takes in the headset, so one person can record several characters in the same scene.
- **Exports** Unity animation clips and BVH files.

## Results

Measured on the exported BVH files in MATLAB.

**Cleanup filter**: wrist jitter reduced **6.5x**, with no delay.

<img src="docs/filter_matlab.png" width="600" alt="Cleanup filter: raw vs cleaned wrist motion">

**Foot locking**: while the foot was planted, drift fell from **744.5 cm to 0.6 cm** over a 70-second take.

<img src="docs/footlock_matlab.png" width="600" alt="Foot locking: raw vs locked foot position">

## How to use

1. Open the project in Unity 6 with the Meta XR SDK and Movement SDK installed.
2. Build to a Quest 3 and record: **A / X** start and stop, **B** shows older takes as ghosts, **Y** shows or hides them.
3. Copy a take from the headset (`Android/data/<package>/files/Takes`) to your PC.
4. In Unity: **Tools > Quest Mocap > Import .qmoc Take (cleaned + foot lock)**.

## Next steps

- Record Meta's raw tracking skeleton and fix hand contact with arm IK
- Retarget the motion to a humanoid robot in simulation
- Add low-cost leg trackers and a finger glove

## Author

Sriram Pandian, M2 Advanced Robotics (CORO-IMARO), Centrale Nantes.
