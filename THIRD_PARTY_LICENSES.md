# Third-Party Components and Licenses

This port relies on the following open-source projects and components. None of the copyrighted
game assets of *SKALD: Against the Black Priory* (High North Studios / Raw Fury) or Unity
Technologies proprietary player binaries are stored in this repository.

## Open-Source Components

- **[portmaster-unity](https://github.com/wild1walker/portmaster-unity)** — MIT License
  Provides `ua_host` (native Linux ARM64 ELF/JNI/SDL2 host), `libil2cpp_mono.so` (IL2CPP-to-Mono
  bridge), `pmu` (Unity asset/shader/APK converter), and `pmhlslcc` front end.
- **[libhybris](https://github.com/libhybris/libhybris)** — Apache-2.0 License
  Bionic/glibc dynamic linker compatibility used inside `ua_host`.
- **[Unity-Technologies/mono](https://github.com/Unity-Technologies/mono)** (`unity-2020.3-mbe`) — MIT / LGPL-2.1
  ARM64 Linux Mono runtime (`libmonobdwgc-2.0.so`, `libMonoPosixHelper.so`).
- **[Unity-Technologies/HLSLcc](https://github.com/Unity-Technologies/HLSLcc)** — MIT License
  Translates Windows Direct3D 11 (`DXBC`) shader bytecode to OpenGL ES 3.00 (`GLSL ES`).
- **[Mono.Cecil](https://github.com/jbevain/cecil)** — MIT License
  Used by `SkaldPatcher` to patch `SKALDAssembly.dll`.
- **[UnityPy](https://github.com/K0lb3/UnityPy)** (`resources/lzma.tpk` class database) — MIT License
  Type-tree database used by `pmu` when reading Unity 2020.3 serialized files.

## Proprietary Components Not Included

- **SKALD: Against the Black Priory** (and optional **Reinforcement Pack** DLC) — Copyright High
  North Studios / Raw Fury. Users must supply their own legally owned copy.
- **Unity 2020.3.36f1 Android Player** (`libunity.so`, `libmain.so`, engine modules) — Copyright
  Unity Technologies. Downloaded directly from Unity's official release servers during local
  packaging by `build.sh`.
