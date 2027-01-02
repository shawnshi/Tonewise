# core — `tonewise-core` (Rust Workspace)

双端同源核心业务库与离线算力 CLI（Rust Workspace，通过 [build-core-android.ps1](../scripts/build-core-android.ps1) 与 [build-core-desktop.ps1](../scripts/build-core-desktop.ps1) 分别向 Android JNI 与桌面端导出原生动态库）：

- **crates/tonewise-metadata**：TagLib FFI、古典元数据单一内核 `classical.rs`（SSOT）、五维扩展字段（`DJ_ENERGY` / `DJ_SCENE` / `DJ_VOCALS` / `Tempo` / `Mood`）读写、**`iTunNORM` / `R128_*_GAIN`** 解析（`probe.rs`）、**CUE 分轨**（`cue.rs`）、**SACD ISO 探测**（`sacd_iso.rs`）、斜杠艺人（保护专名白名单）与 ISO 日期清洗。
- **crates/tonewise-rules**：Mood 五簇同义词字典、`Tempo IS NULL` 容错 AST 求值与能量弧线排序。
- **crates/tonewise-dsp-core**：统一 `TonewiseRtDspEngine` 实时 DSP（64-bit DF2T Biquad 含 `Notch`/L/R 作用域、四模型 Crossfeed、Night DRC、3 ms 4× True Peak Lookahead Limiter）、**ISO 226:2023 三频段动态等响补偿**（`iso226.rs`）、**分区 FFT 重叠保留 `.wav` FIR 卷积器**（`fir_convolver.rs`）、**纯 Rust Kaiser-Sinc 流式重采样器**（`resampler.rs`，线性相位 / Apodizing / 最小相位）、EqualizerAPO `.txt` 解析、BS.1770-5 / EBU R128 多声道响度、150 点 RMS 包络提取、BPM 瞬态检测、批量并行五维声学特征提取（`analysis.rs`）与 `symphonia` 无损 `f64` 流式解码（启用 AIFF 与 `open_range` 区间读取）。
- **crates/tonewise-sync**：Blake3 分块哈希、Header-Only 微补丁、`.m3u8` 三路归并与 `history.jsonl` 幂等合并。
- **crates/tonewise-airplay**：纯 Rust 原生 **AirPlay 2 实时无损推流引擎**（ALAC `16-bit / 44.1 kHz / 352 frames`、SRP-6a + HAP 瞬态配对、ChaCha20-Poly1305 控制与音频加密、桌面端 IEEE 1588v2 PTP 时钟主从追踪与移动端 3 包 NTP 跨纪元握手、`250 ms` 低延迟 `Armed → Streaming → Paused` 状态机、原子 `FLUSH` + `0x90/0xE0` 重锚定、`1.6 ms` 防微突发限速及 `0x80 0xD5` 重传环）。
- **crates/tonewise-ffi**：对外导出 Windows C-FFI (`.dll`) 与 Android JNI (`libtonewise_core.so`)，涵盖零分配 `f64` RT DSP（`tonewise_dsp_*` / `nativeDsp*` Direct `ByteBuffer`）、**`tonewise_classical_dispatch_json` / `nativeClassicalDispatchJson`（统一古典元数据单一内核 SSOT，覆盖全部 27 项操作）**、**`nativeDspSetIso226` / `nativeDspLoadFirIr` / `nativeResampler*` / `nativeUac2*` / `nativeAirplay*`（`tonewise_airplay_*`）**、Android 用户态 **UAC2 USB 等时传输**（`uac2_usb.rs`，`SpscByteRing` + `usbdevfs`）、`nativeParseApoJson`、批处理场景评估、批量轨道与五维声学并行探测、LWW 变更与零 JSON 二进制波形查表。
- **crates/tonewise-cli**：PC 多核离线回填工具、车载 U 盘导出与局域网 AirPlay 2 探测/连通测试（`airplay-probe` / `airplay-test`）CLI。

```powershell
Set-Location core
cargo test --workspace
```
