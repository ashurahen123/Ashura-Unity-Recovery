<p align="center">
  <img src="docs/assets/banner.svg" alt="Ashura Unity Recovery Banner" width="100%"/>
</p>

<p align="center">
  <a href="README.md">简体中文</a> &nbsp;|&nbsp; <strong>English</strong> &nbsp;|&nbsp; <a href="docs/TECHNICAL_ARCHITECTURE.md">Technical Architecture &amp; Roadmap (ZH)</a>
</p>

<p align="center">
  <a href="https://github.com/ashurahen123/Ashura-Unity-Recovery/releases/latest"><img src="https://img.shields.io/github/v/release/ashurahen123/Ashura-Unity-Recovery?style=for-the-badge&color=38e8ff&labelColor=0b1224&label=Release" alt="Latest Release"/></a>
  <img src="https://img.shields.io/badge/Platform-Windows%20x64%20(Offline)-34d399?style=for-the-badge&labelColor=0b1224" alt="Windows x64 Offline"/>
  <img src="https://img.shields.io/badge/Unity-2021%20%7C%202022%20%7C%206000-818cf8?style=for-the-badge&labelColor=0b1224" alt="Unity Support"/>
  <img src="https://img.shields.io/badge/IL2CPP-ARM64%20%7C%20x64%20(v27--v39)-a78bfa?style=for-the-badge&labelColor=0b1224" alt="IL2CPP Support"/>
  <img src="https://img.shields.io/badge/License-GPL--3.0-fbbf24?style=for-the-badge&labelColor=0b1224" alt="GPL-3.0"/>
</p>

---

## Overview

**Ashura Unity Recovery** is a **100% local, offline, open-source** Unity IL2CPP binary semantic recovery and Unity project reconstruction toolchain for Windows x64. Given an `.apk`, `.apks`, `.xapk` (including Split-APKs), or unpacked build directory, Ashura reconstructs an offline-openable Unity project complete with lifted C# scripts, scenes, prefabs, serialized settings, and dual-pipeline (URP + Built-in) playable HLSL shaders.

### Engineering Principles

1. **Behavioral Equivalence Over Vanity Compile Scores**: Our gold-standard acceptance bar is closed-loop execution equivalence — *Source Project → ARM64 IL2CPP APK → Black-Box Recovery → Rebuild Android APK → Same Device & Same Input Stream Comparison* — never stubbing out broken bodies with `return default;` or hardcoding game-specific branches.
2. **Hybrid Dual-Track Recovery & Progressive Clean-Room Replacement**: Alongside deeply customized `Cpp2IL-Fork`, `NetSpy`, and `AssetRipper` pipelines, Ashura introduces a zero-dependency clean-room native lifter ([`Ashura.NativeRecovery`](AshuraStudio/Ashura.NativeRecovery/)) that directly parses IL2CPP Metadata v31, ELF64 relocations, and `PT_GNU_EH_FRAME` unwind tables, progressively replacing upstream components module by module behind behavioral regression gates.
3. **100% Local Offline & Transparent Static Auditing**: Zero cloud server, zero accounts, zero paywall. Ships with a self-contained single-file `Ashura.exe` and a Roslyn AST diagnostic auditor (`--audit-code`) that exposes unresolved markers, syntax errors, empty bodies, and by-value returns in `ref`-returning members.

---

## Desktop Studio UI

<p align="center">
  <img src="docs/assets/gui-preview.png" alt="Ashura Desktop Studio UI" width="92%"/>
</p>

- Native Win32 DWM dark titlebar + custom high-DPI vector interface (zero WebView2 / Electron runtime overhead).
- Live 5-stage pipeline telemetry (`Unpack → IL2CPP Lift → Semantics & Assets → Export → Shaders & Sanitize`), collapsible real-time engine console, batch drag-and-drop queue, and built-in interactive `ScriptAudit` JSON report viewer.

---

## End-to-End Architecture

<p align="center">
  <img src="docs/assets/architecture.svg" alt="Ashura Technical Architecture" width="100%"/>
</p>

### Key Low-Level & Compiler Recovery Highlights

- **AAPCS64 ABI & Floating-Point Precision**:
  - Coalesces ARM64 implicit `X8` return-buffer struct copies (e.g., `Matrix4x4` via paired 128-bit NEON transfers) only after proving full non-overlapping coverage.
  - Preserves floating-point return lanes (`V0`–`V3`) across resolved interface dispatches (`8,192 / 8,192` bitwise IEEE-754 verified; previously `0 / 8,192`).
  - Restores ARM64 scalar `FSQRT`, full-width 64-bit constant-pool loads (`36,888 / 36,888` bitwise verified), and IEEE-754 NaN-aware `FCMP` NZCV condition lifting (`850 / 850` verified across 514 clang-compiled methods).
- **ELF64 `.eh_frame` / LSDA Managed Exception Lifting**:
  - Independently parses Android ELF64 `PT_GNU_EH_FRAME`, CIE/FDE records, and LSDA call-site tables (`Arm64ExceptionMap`) to reconnect protected call ranges and landing pads into managed `try / catch` blocks (`Arm64ManagedCatch`), distinguishing typed catches (e.g., `InvalidOperationException` vs `ArgumentException`).
- **Coroutines, Closures, Memory Layout & References**:
  - Preserves compiler-generated `IEnumerator.Reset`, `Dispose`, and cancellation cleanup instead of hollowing them out; recovers concrete receiver subtypes from SSA single-def field loads for `WaitUntil` predicates and physics updates.
  - Preserves explicit `[StructLayout]` / `[FieldOffset]` on stripped assemblies, reconstructs `[FixedBuffer]` fields into C# `unsafe fixed` buffers (`CS1716`), emits `where T : unmanaged` constraints (`CS8377`), preserves enclosing backing fields accessed by nested state machines, and forwards `ref` / `ref readonly` return expressions without triggering `CS8150`.
- **Dual-RP Shaders, Official SDK/UPM Restoration & Unity UI Visibility**:
  - Preserves serialized SubShader `Queue` offsets, `RenderType` tags, and per-pass Forward/Shadow `Cull` states (including `[_Cull]` property bindings), achieving `0` pixel diffs across `8 / 8` front/back culling verification views.
  - **Official SDK & Package Restoration (v9.2.0)**: Bundles official runtime sources for `Adjust SDK 5.0.5`, `Google.Play.Common 1.9.2`, and `Google.Play.Core 1.8.6` while preserving component GUIDs ([`ThirdParty/SOURCES.md`](AshuraStudio/Ashura.LocalV9/ThirdParty/SOURCES.md)); maps pure-code Unity 2022.3 libraries (`Unity.Mathematics`, `Unity.Timeline`, `Newtonsoft.Json`) to UPM dependencies; and SHA-256-verified restores `Unity.Burst.Unsafe.dll` and `CoreRP 14.0.12` containers from local Unity caches when present.
  - Parses binary `AndroidManifest.xml` to pair Split-APKs (`base.apk` + `config.arm64_v8a.apk`) and restore `AndroidPlayerSettings` & active Android `QualitySettings`.
  - Preserves `private` accessibility on UnityEngine.UI members referencing internal engine types (`BaseRuntimePanel`), eliminating `CS0051`/`CS0052` PlayMode blockers.

---

## Ground-Truth Behavioral Verification Summary

| Benchmark Suite | Legacy v9 Baseline | **Ashura v9.2.0 (Open-Source)** |
| :--- | :--- | :--- |
| **Garden Full-Game Deterministic Replay** | Failed to compile (13 compiler errors) | **0 errors · `0 / 729` session diffs** (+ 36,864 flood-fill / 256 board / 960 undo checks) |
| **Garden Android 324-Tap Device Replay** | Broken `GUI.matrix` (board offset & unclickable) | **63 frame pairs max RGB channel delta ≤ 2/255** (same as native rerun noise) |
| **Garden Ad Clock & Managed Exception Callbacks** | Failed to compile (`CS0191` & missing `catch`) | **`78 / 78` clock rows & `22 / 22` exception rows matched (Desktop & Android)** |
| **SceneReward Typed Catch + Coroutine + UnloadSceneAsync** | Exception escaped / `RewardGate` `CS0019` | **34 scene events + 6 catch + 4 lifetime + 4 cross-scene unload events matched** |
| **ARM64 `FSQRT` + 64-bit Constant Pool (`tests/ScalarRoots`)** | `7,836 / 36,888` (21.2%) | **`36,888 / 36,888` (100% bitwise)** |
| **ARM64 Interface Vector Returns (`tests/IndirectVector`)** | `0 / 8,192` (0%) | **`8,192 / 8,192` (100% bitwise)** |
| **Shader Per-Pass Culling Render Verification** | 6 / 8 views wrong (256 px diff each) | **`8 / 8` views `0` pixel diffs** |
| **Commercial XAPK (`Ragdoll+Shooting 0.51`)** | 263 empty / 99 marked / 3 UI CS0051-52 / 0 Android settings / dropped `FSQRT` in `Easing.EaseInCirc` | **198 empty (-65) / 92 marked / 0 UI CS0051-52 / full Android settings / 69 clean-room native bodies / exact `Math.Sqrt` restored** |

---

## Engineering Roadmap

<p align="center">
  <img src="docs/assets/roadmap.svg" alt="Ashura Engineering Roadmap" width="100%"/>
</p>

- **Phase 1 (Done · v9.0.0)**: Pure local offline pipeline, Split-APK pairing, Dual-RP HLSL shaders, single-file Windows x64 release.
- **Phase 2 (Done · v9.1.9)**: Closed-loop Android behavioral equivalence suite, ARM64 ABI/FP/Vector/FSQRT/EH-Frame/Coroutine/Shader-Cull/StructLayout/RefReturn breakthroughs, redesigned native Studio GUI & `--audit-code`.
- **Phase 3 (Active)**: Expand clean-room `Ashura.NativeRecovery` to multi-block CFG/SSA, nested `finally`, exception object inspection, and Metadata v27–v39 coverage behind strict regression gates.
- **Phase 4 (Planned)**: Independent Unity asset/YAML serializer, multi-ABI (`ARM64`/`ARMv7`/`x64`) disassembler IR, complex URP/HDRP shader lifting, and cross-platform Windows/Linux/macOS releases.

---

## Quick Start & Build from Source

- **Prebuilt Binary**: Download [`Ashura.exe` (Windows x64)](https://github.com/ashurahen123/Ashura-Unity-Recovery/releases/latest/download/Ashura.exe) and drag-and-drop any `.apk` / `.apks` / `.xapk`.
- **CLI Usage**:
  ```powershell
  .\Ashura.exe "D:\Games\sample.xapk" --out "D:\Projects\sample" --zip --no-open --no-pause
  .\Ashura.exe --audit-code "D:\Projects\sample\Assets\Scripts\Assembly-CSharp"
  ```
- **Build from Source** (Windows x64 + .NET 10 SDK):
  ```powershell
  dotnet publish AshuraStudio/Ashura.LocalV9/Ashura.LocalV9.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true -p:EnableCompressionInSingleFile=true -o ./local-release
  ```

---

## Scope Boundaries & Licensing

- Exporting a project does not guarantee zero compiler errors or gameplay equivalence for arbitrary obfuscated commercial binaries; use `--audit-code` and behavioral tests to verify target assemblies.
- Ashura-authored components are licensed under **[GPL-3.0](LICENSE)**. Bundled customized upstream components (`AssetRipper`, `Cpp2IL`, `NetSpy`) retain their respective licenses; see [`AshuraStudio/THIRD-PARTY-NOTICES.md`](AshuraStudio/THIRD-PARTY-NOTICES.md).
- Intended strictly for lawful recovery of owned projects, build archival verification, and authorized technical research.
