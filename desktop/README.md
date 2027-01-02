# desktop — Tonewise Windows 11 原生桌面端

基于 .NET 11 / C# / WinUI 3 的 Windows 11 原生桌面端工程与同步宿主（`Tonewise.sln`）：

- **src/Tonewise.Desktop**：基于 WinUI 3 `ExtendsContentIntoTitleBar` 的暖纸浅色 `#F7F6F2` + Studio Slate `#09090B` / OLED 纯黑双场工作台（`ZuneTonalBorderBrush` 高对比度自适应边界与浅色 `#595751` WCAG AA 墨色；`quickplay · collection · now playing · studio` 一级枢纽与 9 维 `collection` 子视图、Schema v3 FTS5 与歌单/百科索引缓存、加固后的 `FiveDimBitmaskEvaluator` 零 FFI/JSON 位掩码五维筛选、`LazyPanelHost` 可控懒创建 `UserControl` 面板（`Controls/`：`ScenesDeckView`、`FilterDrawerView`、`SyncScrobblePanelView`、`SettingsPanelView`、`ClassicalCollectionView`、`CommandPaletteView`、`SignalPathPopoverView`、`ResizableSplitterBar`、`WrapPanel`）、`Ctrl+E` `680px` Omnibox 结构化五维检索、`Ctrl+Shift+T` 一键明暗切换、`Ctrl+L` 定位在播曲目、`Quickplay` 三段式全景编辑流（Auto-DJ 首曲封面/5 柱能量包络、实名曲目 5 槽跨端接力卡、支持右上角悬停移除与右键解除固定的置顶墙，以及 `210ms` 防抖进详情 / `▶` 双击起播双热区分离）、无框音乐厅编辑级 Now Playing 唱片舞台（经典哑光/封面珠光/微沟槽衍射三质感碟面与半抽出封套双态切换、定宽等宽零抖动遥测槽位）、曲目行悬停快捷操作、`Studio` 双通道近场控制台（支持**按每台已配对设备独立配置同步策略与同步播放队列**、`<1040px` 响应堆叠、平静防护门、车载 USB 预检）与 7 列语义差异分拣台（`Y/N` 自动跳过已批准行）、`Settings` Roon Muse 6 模块双栏信号流母带机架（支持**按每一个音频输出端点独立记忆输出与 DSP 参数**、无嵌套 `<Expander>`、5 阶实时信号链丝带、HiDPI `196px` 对数 10 频段 `DspResponseCanvas` 与 `A/B BYPASS` 叠加提示、4 张视觉主题色卡与 3 列实体键帽矩阵）、中文 IME 组字防打断与 CJK 子串全局检索、动态任务栏播放曲目标题联动、`SKCodec` 降采样与单遍封面探测、全量 SkiaSharp `4.159.0` GPU `SKSwapChainPanel`（DWM VSync 驱动）与 `ZuneMosaicRenderer` 氛围晕染/专辑拼贴画廊、可收起队列、`ZuneMotionHelper` 硬件合成动效、两阶段异步冷启动、属性检查器与独立纯黑 OLED 壁挂钟 `DeskClockWidgetWindow`）。
- **src/Tonewise.Audio**：通过 `TonewiseNativeDsp` 零分配 `fixed (double*)` FFI 接入 Rust 统一 64-bit `TonewiseRtDspEngine`（PEQ / Notch / Crossfeed / Night DRC / 4× True Peak Limiter），并集成原生 **AirPlay 2 实时无损 ALAC 推流输出**（`TonewiseAirPlayOutput`，IEEE 1588v2 PTP / NTP 时钟锁定、`250 ms` 低延迟缓冲、暂停/Seek 即时 `FLUSH` 与 RAOP 硬件音量映射）、EqualizerAPO 解析、128-tap 多相 Kaiser-Sinc 重采样与同晶振族整数倍独占降频回退（`ResolveExclusiveFallbackRate`）、分区 FFT 卷积、DoP v1.1 / DSD 解码与 **ASIO Native DSD**（`AsioNativeDsdOutput`）、**ISO 226:2023 三频段动态等响补偿**（`Iso226LoudnessNode`）、**无锁 SPSC 预读环形缓冲**（`DecodeReadAheadSampleProvider`）、**CUE 分轨与 SACD ISO**（`CueSheetSupport` / `DsdStreamReader`）、**`-14 / -18 LUFS` 响度预设与蓝牙 `-1.0 dBTP` 自动限幅保护**、双向 `IAudioEndpointVolume` 硬件音量/静音同步（切歌、Bit-Perfect 锁定与关闭硬件音量开关时保持 OS 硬件音量不被重置为 100%）、Modern Standby 保活（`WindowsPlaybackPowerGuard` / `WasapiMediaCategoryHelper` / `AudioEndpointReconciler`）、Event-Driven WASAPI Exclusive（`TonewiseWasapiOut` + `AUDCLNT_STREAMOPTIONS_RAW`）/ ASIO 输出与最终级 TPDF/ATH 抖动。
- **src/Tonewise.SyncHost**：mDNS (`_tonewise._tcp`) 服务广播、局域网 HTTP 同步宿主（LAN Sync v2，单趟 `/api/v2/report` 快照、按设备粒度的同步设置与播放队列接力、按需 WAL checkpoint，以及带路径穿越防护的 `/api/v1/dsp-profiles` 设备 DSP 配置同步端点）、基于 ADB Reverse 的 USB 自动双向同步组件（`Usb/`）及双语种歌单匹配与 Zune 导航/聚合逻辑（`Workbench/`）。
- **src/Tonewise.Interop**：对接 `core/` 产出的 `tonewise_core.dll` P/Invoke 封装（`SafeHandle` 原生句柄生命周期加固、`TonewiseNativeAirPlay` 局域网设备发现与推流会话封装，以及供 `ClassicalMetadataEngine` 薄门面调用的 `tonewise_classical_dispatch_json`）。
- **tests/Tonewise.Desktop.Tests**：桌面端核心模块单元测试集。

```powershell
dotnet test desktop/Tonewise.sln -p:Platform=x64
```

## 界面设计预览 (Zune / Metro UI Mockups)

| Quickplay 速播全景与封面直达墙 | Collection 馆藏 · 古典作品与属性检查器 |
| :---: | :---: |
| <img src="../docs/assets/screenshots/desktop-01-library-workbench.png" alt="Quickplay 速播全景与封面直达墙" width="460"> | <img src="../docs/assets/screenshots/desktop-02-classical-works.png" alt="Collection 馆藏古典作品与属性检查器" width="460"> |
| **Now Playing 专辑拼贴画廊与可收起队列** | **Studio 工坊 · 局域网与 USB 自动双向同步** |
| <img src="../docs/assets/screenshots/desktop-03-scenes-autodj.png" alt="Now Playing 专辑拼贴画廊与可收起队列" width="460"> | <img src="../docs/assets/screenshots/desktop-04-lan-sync.png" alt="Studio 工坊局域网与 USB 自动双向同步" width="460"> |
