# scripts — 跨端联合构建与工作流脚本

集中放置 PowerShell 7 跨端联调脚本：

- `apply-media-patch.ps1`：幂等应用 `android/patches/` 下的 Media3 补丁（Windows FFmpeg 构建修复、32-bit 浮点管线与 24/32-bit 整型源码直通）。
- `build-core-desktop.ps1`：编译 `tonewise-ffi` / `tonewise-cli` Release 产物供 Windows 桌面端引用。
- `build-core-android.ps1`：交叉编译全四架构（`arm64-v8a` / `armeabi-v7a` / `x86` / `x86_64`）`libtonewise_core.so` 并分发至 `android/musikr/src/main/jniLibs/`。
