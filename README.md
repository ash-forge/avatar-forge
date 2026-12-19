# 🧍 Avatar Forge (`v0.2.1`)

**Zero-NuGet `.NET 10` From-Scratch Humanoid VRM 1.0 / glTF 2.0 & VRoid XWear (`.xwear` / `.xavatar`) Rig, 15-Viseme Real-Time Lip-Sync & Neural Motion Creation Studio for the Ash Forge Sovereign Foundry.**

Built to plug straight into **Haven AI Suite**, **Sanctuary**, VTubing runtimes, Unity, Godot, and Unreal — with zero Python bloat and zero NuGet packages.

---

## ✨ Key Capabilities

- **VRM 1.0 / glTF 2.0 Humanoid Rig Generator & Sanctuary Auditor**:
  - Generates spec-compliant binary **`.vrm`** characters with a 24-bone articulated humanoid rig (`hips` through `toes` + `hairTail` spring bones), normalized `JOINTS_0`/`WEIGHTS_0` skinning, column-major Inverse Bind Matrices, 7 facial morph targets (`aa`/`ih`/`ou`/`ee`/`oh`/`happy`/`blink`), and `VRMC_vrm` + `VRMC_springBone` extensions.
  - Audits any external `.vrm`, `.glb`, `.xavatar`, or `.xwear` file for required humanoid bone coverage, left/right mirror symmetry (mm), skin weight normalization, and Sanctuary/Haven lip-sync readiness (`0–100`).
- **Native VRoid XWear (`.xwear`) & XAvatar (`.xavatar`) Support (`XItemV2`):**
  - Clean-room zero-NuGet reader, auditor, and bidirectional converter for real VRoid Studio v2.0+ **`.xwear`** (Dress / outfits & accessories) and **`.xavatar`** (Base avatars) ZIP containers — decoding `Body/XItem.json`, `Body/XResources/*`, Unity `HumanoidMap`, PNG textures, and little-endian binary `Mesh/*` payloads (vertices, normals, UVs, 4-bone weights, column-major bind poses, submeshes, and blendshapes).
  - Bidirectional conversion: convert `.xwear` / `.xavatar` → **VRM 1.0 (`.vrm`)** (with Unity left-handed → glTF right-handed coordinate, winding, and bind-pose basis conversion + PNG texture embedding), or package `.vrm` / `.glb` → `.xavatar` / `.xwear`.
- **15-Viseme Real-Time Lip-Sync & Expression Engine**:
  - Full Oculus/VRM 15-viseme mapping (`sil`, `PP`, `FF`, `TH`, `DD`, `kk`, `CH`, `SS`, `nn`, `RR`, `aa`, `E`, `ih`, `oh`, `ou`) + periodic natural eye blinking.
  - Converts any `.wav` speech output (e.g., from `haven-voice` or `Vocal Forge`) OR spoken text into 30 fps frame-accurate lip-sync JSON timelines.
- **Biovision (`.bvh`) Motion Capture & `.aflat` FP16 Cache**:
  - Native `.bvh` parser/writer + Forward Kinematics evaluator + 4 procedural starter clips (`idle_breathing`, `friendly_wave`, `nod_listening`, `celebration_cheer`).
- **SIMD Temporal Motion Flow DiT + CUDA/Cloud TPU Kernel Emitter**:
  - Trains prompt-conditioned humanoid motion models locally via `.NET 10` `Vector<float>` SIMD, auditions via 2nd-order Heun ODE to `.bvh` + live 3D rig animation, and emits PyTorch/CUDA & JAX/TPU training scripts.
- **Live 3D Skeleton & Viseme Face Viewport (`:19000`)**:
  - Interactive zero-dependency HTML5 `<canvas>` animated 24-bone skeleton + real-time synchronized mouth-viseme & eye-blink inset.
- **`HavenAvatarBundle` Export**: Packages verified `0 NaN / 0 Inf` **`.safetensors`** + **GGUF v3 (`Q8_0` / `F16` / `F32`)** + bundled **VRM 1.0 `.vrm`** rig with SHA-256 checksums.

## 🚀 Quick Start

```bash
# Desktop Studio (Windows)
AvatarForge.exe

# Headless CLI & Live 3D Rig Workbench (Windows & Linux)
avatar-forge serve --host 127.0.0.1 --port 19000
avatar-forge seed
avatar-forge audit-rig --file outfit.xwear
avatar-forge convert --file avatar.xavatar --to vrm
avatar-forge convert --file character.vrm --to xwear
avatar-forge visemes --text "Hello Haven!"
avatar-forge train --steps 40
avatar-forge export --quant Q8_0
```

## 🏗️ Build & Test
```bash
dotnet build AvatarForge.slnx -c Release --nologo
dotnet run --project AvatarForge.Tests/AvatarForge.Tests.csproj -c Release --no-build
```

## 📜 License
Dual-licensed under **AGPL-3.0-only** or Commercial License (see [LICENSE](LICENSE)).
