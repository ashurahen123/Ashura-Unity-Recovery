<p align="center">
  <img src="docs/assets/banner.svg" alt="Ashura Unity Recovery Banner" width="100%"/>
</p>

<p align="center">
  <a href="README.md">简体中文</a> &nbsp;|&nbsp; <strong>English</strong> &nbsp;|&nbsp; <a href="docs/TECHNICAL_ARCHITECTURE.md">Technical Architecture &amp; Roadmap (ZH)</a> &nbsp;|&nbsp; <a href="SECURITY.md">Security &amp; Compliance Policy</a>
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

**Ashura Unity Recovery** is a **100% local, offline, open-source** Unity IL2CPP binary semantic recovery and Unity project reconstruction toolchain for Windows x64. Given an `.apk`, `.apks`, `.xapk` (including Split-APKs), or unpacked build directory, Ashura reconstructs an offline-openable Unity project complete with lifted C# scripts, scenes, prefabs, serialized settings, official SDK/UPM restorations, and dual-pipeline (URP + Built-in) playable HLSL shaders.

### Engineering Principles

1. **True Semantic Lifting Over Stub Padding**: Never masks missing semantics by emitting `return default;`, `throw null;`, or dropping failing branches — lifts logic faithfully from native instructions, ABI conventions, unwind tables, and IL2CPP metadata.
2. **Hybrid Dual-Track Recovery & Progressive Clean-Room Replacement**: Alongside deeply customized `Cpp2IL-Fork`, `NetSpy`, and `AssetRipper` pipelines, Ashura introduces a zero-dependency clean-room native lifter ([`Ashura.NativeRecovery`](AshuraStudio/Ashura.NativeRecovery/)) that directly parses IL2CPP Metadata v31, ELF64 relocations, and `PT_GNU_EH_FRAME` unwind tables, progressively replacing upstream components module by module.
3. **100% Local Offline & Transparent Static Auditing**: Runs entirely locally offline with zero network uploads or telemetry. Ships as a self-contained single-file `Ashura.exe` with a Roslyn AST diagnostic auditor (`--audit-code`) that exposes unresolved markers, syntax errors, empty bodies, and by-value returns in `ref`-returning members.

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
  - Preserves floating-point return lanes (`V0`–`V3`) across resolved interface dispatches.
  - Restores ARM64 scalar `FSQRT`, full-width 64-bit constant-pool loads, and IEEE-754 NaN-aware `FCMP` NZCV condition lifting.
- **ELF64 `.eh_frame` / LSDA Managed Exception Lifting**:
  - Independently parses Android ELF64 `PT_GNU_EH_FRAME`, CIE/FDE records, and LSDA call-site tables (`Arm64ExceptionMap`) to reconnect protected call ranges and landing pads into managed `try / catch` blocks (`Arm64ManagedCatch`), distinguishing typed catches.
- **Coroutines, Memory Layout & Modern C# Syntax**:
  - Preserves compiler-generated `IEnumerator.Reset`, `Dispose`, and cancellation cleanup instead of hollowing them out; recovers concrete receiver subtypes from SSA single-def field loads for `WaitUntil` predicates and closures.
  - Preserves explicit `[StructLayout]` / `[FieldOffset]` on stripped assemblies, reconstructs `[FixedBuffer]` fields into C# `unsafe fixed` buffers (`CS1716`), emits `where T : unmanaged` constraints (`CS8377`), preserves enclosing backing fields accessed by nested state machines, and forwards `ref` / `ref readonly` return expressions without triggering `CS8150`.
- **Dual-RP Shaders, Official SDK/UPM Restoration & Unity UI Visibility**:
  - Preserves serialized SubShader `Queue` offsets, `RenderType` tags, and per-pass Forward/Shadow `Cull` states (including `[_Cull]` property bindings) with full URP + Built-in HLSL support.
  - **Official SDK & Package Restoration (v9.2.0)**: Bundles official runtime sources for `Adjust SDK 5.0.5`, `Google.Play.Common 1.9.2`, and `Google.Play.Core 1.8.6` while preserving component GUIDs ([`ThirdParty/SOURCES.md`](AshuraStudio/Ashura.LocalV9/ThirdParty/SOURCES.md)); maps pure-code Unity 2022.3 libraries (`Unity.Mathematics`, `Unity.Timeline`, `Newtonsoft.Json`) to UPM dependencies; and SHA-256-verified restores `Unity.Burst.Unsafe.dll` and `CoreRP 14.0.12` containers from local Unity caches when present.
  - Parses binary `AndroidManifest.xml` to pair Split-APKs (`base.apk` + `config.arm64_v8a.apk`) and restore `AndroidPlayerSettings` & active Android `QualitySettings`.
  - Preserves `private` accessibility on `UnityEngine.UI` members referencing internal engine types (`BaseRuntimePanel`), eliminating `CS0051`/`CS0052` compilation blockers.

---

## Engineering Roadmap

<p align="center">
  <img src="docs/assets/roadmap.svg" alt="Ashura Engineering Roadmap" width="100%"/>
</p>

- **Phase 1 (Done · v9.0.0)**: Pure local offline pipeline, Split-APK pairing, Dual-RP HLSL shaders, single-file Windows x64 release.
- **Phase 2 (Done · v9.2.0)**: ARM64 ABI/FP/Vector/FSQRT/EH-Frame/Coroutine/Shader-Cull/StructLayout/`unmanaged`/`fixed`/RefReturn breakthroughs, official SDK/UPM/Burst/CoreRP restoration, redesigned native Studio GUI & `--audit-code`.
- **Phase 3 (Active)**: Expand clean-room `Ashura.NativeRecovery` to multi-block CFG/SSA, nested `finally`, exception object inspection, and Metadata v27–v39 coverage.
- **Phase 4 (Planned)**: Independent Unity asset/YAML serializer, multi-ABI (`ARM64`/`ARMv7`/`x64`) disassembler IR, complex URP/HDRP shader lifting, and cross-platform Windows/Linux/macOS releases.

---

## Quick Start & Build from Source

- **Prebuilt Binary**: Download [`Ashura.exe` (Windows x64)](https://github.com/ashurahen123/Ashura-Unity-Recovery/releases/latest/download/Ashura.exe), verify its hash against [`SHA256SUMS.txt`](https://github.com/ashurahen123/Ashura-Unity-Recovery/releases/latest/download/SHA256SUMS.txt), and drag-and-drop any `.apk` / `.apks` / `.xapk`.
- **CLI Usage**:
  ```powershell
  .\Ashura.exe "D:\Projects\input.xapk" --out "D:\Projects\restored" --zip --no-open --no-pause
  .\Ashura.exe --audit-code "D:\Projects\restored\Assets\Scripts\Assembly-CSharp"
  ```
- **Build from Source** (Windows x64 + .NET 10 SDK):
  ```powershell
  dotnet publish AshuraStudio/Ashura.LocalV9/Ashura.LocalV9.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeAllContentForSelfExtract=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o ./local-release
  ```

---

## Security & Technical Sharing Notice

> [!CAUTION]
> **Please read this notice carefully before downloading, compiling, or running Ashura Unity Recovery. This repository is strictly an open-source technical research and engineering sharing project. By using this software, you agree to these terms.**

1. **Pure Technical Research & No Third-Party Content**: This project focuses strictly on Unity IL2CPP binary analysis, ARM64/x64 semantic lifting, C# AST reconstruction, and asset serialization engineering. Neither this repository nor its release binaries contain, host, distribute, or link to any third-party APKs, copyrighted assets, or proprietary source code.
2. **Authorized & Lawful Use Only**: Intended solely for recovering lost source code of **your own Unity projects**, archival build verification, authorized security/compatibility auditing, and lawful compiler/ABI research. Any unauthorized analysis, extraction, redistribution of third-party works, or violation of applicable laws and software licenses is strictly prohibited.
3. **User Responsibility & Disclaimer (AS IS)**: Provided **"AS IS" without warranty of any kind**. Users are solely responsible for verifying lawful rights over every input file and for any subsequent handling or use of generated outputs. The authors and contributors assume zero liability.
4. **Local Security & Binary Integrity**:
   - **100% Local Offline Execution**: No file uploads, no tracking, no telemetry, no remote control.
   - **Built-in Defenses**: Zip-Slip path traversal protection on archive extraction, strict bounds checking on binary parsers, package/version verification on Split-APK pairing, and automatic stripping of cloud project IDs and crash-reporting bindings.
   - **Download Integrity**: Obtain prebuilt binaries exclusively from official [GitHub Releases](https://github.com/ashurahen123/Ashura-Unity-Recovery/releases) and verify `SHA256SUMS.txt`, or audit and build directly from source. See **[SECURITY.md](SECURITY.md)** for full security policy and reporting guidelines.
5. **Scope & Licensing**: Exporting a project does not guarantee zero compiler errors for arbitrary obfuscated binaries. Ashura-authored code is licensed under **[GPL-3.0](LICENSE)**; bundled upstream components and official runtime sources retain their respective licenses (see [`AshuraStudio/THIRD-PARTY-NOTICES.md`](AshuraStudio/THIRD-PARTY-NOTICES.md) and [`ThirdParty/SOURCES.md`](AshuraStudio/Ashura.LocalV9/ThirdParty/SOURCES.md)).
