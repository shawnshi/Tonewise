<p align="center"><img src="docs/assets/tonewise-icon.jpg" width="140" alt="Tonewise Icon"></p>
<h1 align="center"><b>Tonewise 知律</b></h1>
<h4 align="center">懂作品的章法，亦懂入景的直觉。Structured for works. Built for scenes. Bit-perfect to the ear.</h4>
<p align="center"><code>v1.0.15</code> · <code>GPL-3.0</code> · <code>Rust 2024</code> · <code>WinUI 3 (.NET 11)</code> · <code>Android Kotlin / Compose</code></p>

<p align="center"><img src="docs/assets/tonewise-banner.jpg" width="640" alt="Tonewise Banner"></p>

## 定位与设计原则

流媒体时代不缺音乐入口，缺的是尊重专辑叙事与录音本貌的本地听音器物。通用播放器常以流行单曲为默认单位：交响曲的乐章被洗牌拆散，三重奏里的独奏与指挥无从检索，精心抓轨的无损专辑最终沉睡在目录层级里。

**Tonewise（知律）** 是一套面向古典、爵士与摇滚本地无损曲库构建的开源跨端音频系统。项目由 **Rust 同源内核（`core/`）+ Windows 11 原生桌面端（`desktop/`）+ Android 移动端（`android/`）+ `.tonewise/` 同步协议（`protocol/`）** 组成，围绕“桌面端重算力策展与母带直通 + 手机端随身零摩擦入景 + 原生 AirPlay 2 局域网无损推流与 LAN / USB 无云同步”演进。

---

## 核心能力

### 1. 64-bit 声学引擎与发烧级音频管线

项目基于统一 Rust DSP 内核与双端 64-bit IEEE-754 浮点热路径，完整覆盖**传输直通、无损解码、多相重采样、物理与耳放校准、心理声学整形及实时遥测**：

| 能力域 | Windows 11 桌面端（`Tonewise.Audio` + `tonewise-dsp-core`） | Android 移动端（`Media3 Float` + `TonewiseDspEngine`） |
| :--- | :--- | :--- |
| **硬件直通与独占传输** | Event-Driven **WASAPI Exclusive**（`TonewiseWasapiOut` 原生格式直匹配，严禁隐式 DMO 回退，30 ms 周期对齐、`24-in-32`/`24-bit`/`16-bit`/`32-bit float` 零分配最终级量化适配）+ **`AUDCLNT_STREAMOPTIONS_RAW`** 绕过系统 APO（`SystemApoConflictDetector` 核验 `Disable_SysFx`）+ 独立 STA 线程 **ASIO**（`TonewiseAsioOutput`）与 **ASIO Native DSD**（`AsioNativeDsdOutput`）；双层音量安全护栏与 **`IAudioEndpointVolume`** 硬件支持掩码校验、双向 OS 音量/静音同步（`ExternalVolumeChanged` / `ExternalMuteChanged`，切歌、Bit-Perfect 锁定与关闭硬件音量开关时严禁重置 OS 音量至 100% / 0 dB） | `media-float-dsp-processors.patch` + `media-bitperfect-integer-pcm.patch` 打通 **Media3 32-bit 浮点与 16/24/32-bit 整型源码直通动态切换**（蓝牙/有线保留 32-bit 浮点），叠加可选 **Tier-1 用户态 USB Audio Class 2.0**（`Uac2DelegatingAudioSink` 常驻包裹、`Uac2DescriptorParser` 解析 `AC_FEATURE_UNIT` 硬件音量/静音、`Uac2UsbSession` 运行时 USB 权限申请与硬件衰减同步）与多级回退链（`UAC2 → Android 14+ MIXER_BEHAVIOR_BIT_PERFECT → Float / Oboe`）及 `AudioTrack` 实际规格核验 |
| **原生 AirPlay 2 推流与多端点独立记忆** | 纯 Rust **`tonewise-airplay` 实时无损 ALAC（`16-bit / 44.1 kHz`）推流**（`TonewiseAirPlayOutput`，零虚拟声卡、SRP-6a + HAP ChaCha20-Poly1305 加密、IEEE 1588v2 PTP 主从时钟追踪、`250 ms` 低延迟状态机、暂停/Seek 即时 `FLUSH` + `0x90/0xE0` 重锚定与 RAOP 硬件音量映射）；**按每一个音频输出端点（WASAPI / ASIO / 蓝牙 / AirPlay 2）独立记忆并自动切换输出模式、升频、相位与 DSP 参数** | 同源 Rust **`tonewise-airplay` JNI 直驱推流**（`AirPlayDiscoveryManager` 基于 `NsdManager` `_airplay._tcp` 发现 + 手动端点 + `WIFI_MODE_FULL_LOW_LATENCY` 低时延锁；`AirPlayDelegatingAudioSink` `32 ms` 有界切片经 64-bit DSP + Kaiser-Sinc 重采样至 `44.1 kHz` + 5 阶 ATH TPDF 量化；完整 3 包 NTP 跨纪元握手与 `1.6 ms` 防微突发限速消除无线延迟与抖动）；`EndpointSettingsRepository` + `DspRepository` **按输出设备指纹独立记忆并自动恢复专属输出与 DSP 配置** |
| **多格式解码与无缝衔接** | Rust **`symphonia`** 纯解码引擎（`stream_decoder.rs` 无损 `f64` 输出、AIFF 支持、`open_range` 区间读取与安全 Seek）+ **CUE 分轨虚拟曲目**（`cue.rs` / `CueSheetSupport`）+ **SACD ISO**（`sacd_iso.rs` / `DsdStreamReader`）+ **DSD64/128/256** 独立快速 **DoP v1.1**（`DoPStreamProvider` 支持进度/Seek/淡出排空）与动态阶数 FIR DXD 抽取（`352.8 kHz / 64-bit`）+ **`GaplessSampleProvider`** 跨曲无隙拼接 + **无锁 SPSC 预读环形缓冲**（`DecodeReadAheadSampleProvider`） | MediaCodec + **FFmpeg (`OUTPUT_MODE` 16/FLT/24/32-bit) 软解** + 原生 **DSD (`.dsf`/`.dff`) `DsdPcmExtractor`**（256 项字节 LUT Blackman-Harris 抽取、30/50 kHz 低通与目标 PCM 采样率）+ **CUE 分轨解析与 `ClippingConfiguration`**（`CueSheetParser`），`onQueueEndOfStream` 3 ms 限幅器与重采样器尾帧联合排空 |
| **重采样与滤波校准** | **128-tap 多相 Kaiser-Sinc 重采样器**与统一 Rust **`resampler.rs`**（Linear / Apodizing / Minimum Phase，零首样本截断、`2×/4×/整数倍` WASAPI/ASIO 升频，以及同晶振族整数倍独占降频回退 `ResolveExclusiveFallbackRate`，避免 `352.8 kHz` DXD 等源回落至共享混音 APO）；统一 Rust FFI 零分配 `TonewiseRtDspEngine`（`Notch` + 左右声道作用域、分区 FFT 重叠保留 **`.wav` FIR 卷积** `fir_convolver.rs`）；双层串联 **Auto-EQ** | 同源 Rust **`TonewiseRtDspEngine` Direct `ByteBuffer` 零分配 JNI**（64-bit DF2T Biquad、L/R 作用域、15 ms 无爆音系数斜坡、**`NO`/`NOTCH` 陷波**）+ 统一 Rust **Kaiser-Sinc 流式重采样**（支持 `Linear / Apodizing / Minimum Phase` 相位模式与 `2× / 4× / 最大整数倍` 升频）+ **`FirImpulseLoader`** 分区 FFT **`.wav` FIR 卷积**（支持 16/24/32-bit PCM 及 IEEE Float 至 65,536 taps 与 SAF 导入）+ **EqualizerAPO / REW** 扩展指令（`ISO226` / `ReferenceSPL` / `Convolution` / `FIR`、`*` 注释、`Channel: L/R/ALL`、`BW Oct`、`S` 斜率）+ **`.tonewise/dsp_profiles` 设备配置自动加载与局域网同步** + 双层串联 **Auto-EQ**（最多 64 频段） |
| **余量、增益与防削波** | **BS.1770-5 / ReplayGain 2.0**（兼容 **`iTunNORM` / `R128_*_GAIN`**、`REPLAYGAIN_*_PEAK` 钳位正增益、安静古典乐章动态护栏与后台无损 `BackfillReplayGainBatch` 补写 `manifest.db`）+ **`-14 / -18 LUFS`** 目标预设 + **`-6.0 ~ 0.0 dB` 数字 Headroom** + 蓝牙 **`-1.0 dBTP`** 自动真实峰值保护 + 3 ms 前瞻 **4× True Peak `C¹` 软限幅** | `musikr` 解析 Xiph/MP4/ID3v2（含 **`iTunNORM`**）音轨峰值 + Room `CacheDatabase v76` 持久化 + **`-14 / -18 LUFS`** 目标预设与 **Peak-Aware ReplayGain**（默认开启防削波）+ **`-6.0 ~ 0.0 dB` 独立 Headroom** + 蓝牙 **`-1.0 dBTP`** 自动限幅护栏 + 4× True Peak 限幅 |
| **心理声学与声场** | **Bauer / BS2B（Cmoy、Jan Meier，含直接高架补偿）/ Linkwitz Crossfeed** + **Night DRC**（统一 RMS `-24 dBFS` 软拐点，轻/中/强三档）+ **最终级 64-bit TPDF 与 5 阶 ATH / 2 阶 Lipshitz 噪声整形**（仅整型 PCM 量化生效，Float32 免抖动）+ **ISO 226:2023 三频段动态等响补偿**（`iso226.rs` / `Iso226LoudnessNode`，70–90 phon 参考声压级） | 同一 Rust 内核驱动 **Bauer / BS2B Cmoy / BS2B Jmeier / Linkwitz 四模型 Crossfeed**、**Night DRC** 三档、联动系统音量（`VOLUME_CHANGED_ACTION`）的 **ISO 226:2023 三频段动态等响补偿**（`nativeDspSetIso226`，支持 `PreAmpCustomizeDialog` / `DspControlDialog` 调节）与 **自适应 5 阶 ATH / 2 阶 Lipshitz / 平坦 TPDF** 三档 16-bit 心理声学噪声整形；禁用 Android Spatializer 音频着色（`SPATIALIZATION_BEHAVIOR_NEVER`） |
| **零爆音与健康遥测** | `1 ms` 定时器与 MMCSS `Pro Audio` 调度、硬件 DMA 排空微淡入、IIR 非正规数归零、锁屏 Modern Standby 保活，以及 Skia 对数频响与实时 **`dBTP / Limiter GR / ISP Clips / Underruns`** 遥测（`AudioHealthTelemetry`） | 无锁 **`AtomicReference`** DSP 配置切换、`ReplayGainAudioProcessor` **`EMPTY_BUFFER` 防护**与重采样器句柄原子切换、暂停/切歌**双向微淡出与微淡入**（4 状态 `TransportFadeState` Fade-Out + Fade-In，Flat/RG=0 模式下同样生效）、DAC 采样率重锁前导静音延时（`sampleRateResyncDelayMs`，Bit-Perfect 下亦生效）、`NaN`/非正规数净化，Release 构建 `TonewisePlayback` 错误日志直出，以及 `SignalPathDialog` / `DspControlDialog` 实时 **`4× True Peak / Limiter GR / ISP Clips / Underruns / Dither / BT -1.0 dBTP / 重采样 / UAC2`** 链路审计与等响度 A/B 盲听 |

---

### 2. 古典与专辑一等公民索引

* **多维度古典建模与 Schema v3 加速**：`manifest.db` 采用 Schema v3（内置 `tracks_fts` SQLite FTS5 全文检索触发器、`dj_scene_mask` / `mood_cluster_mask` 位掩码与复合索引）；Rust FFI 提供批处理场景求值与零 JSON 二进制波形查表；Android `:musikr` 启用 `JNI_OnLoad` 全局缓存与 `32 KB pread()` 文件描述符直读扫描。
* **三栈一致的作品归并规则**：深度解析 `WORK`、`MOVEMENTNAME`、`MOVEMENTNUMBER`、`MUSICBRAINZ_WORKID` 与作曲家 / 指挥字段，支持罗马数字乐章序号（`I–XCIX`）与复合姓氏规整；`ClassicalMetadataEngine` 已下沉至统一 Rust `tonewise-ffi` 单一内核（`tonewise_classical_dispatch_json` / `nativeClassicalDispatchJson`，C# / Kotlin 退化为带有界缓存的薄门面，消除三栈规则漂移），统一以 `normalizedComposer::rawWork` 作为作品聚合主键（通过 `protocol/fixtures/classical_golden.json` 黄金用例校验），避免乐章级 ID 拆裂同部作品；播放与洗牌时自动按作品整部展开，并按指挥维度隔离合辑中的同作品录音。
* **版本对比与数码画册**：同一作品的多版本演绎可一键对比、按比例进度切换；内置原生 `PdfRenderer` 专辑 `booklet.pdf` 阅读器（Android 支持 `1×–4×` 缩放平移与 Warm Paper 底色，桌面端支持播放态与编辑态解耦）。
* **安全原子标签策展**：桌面端审校台基于 Rust `lofty` 原地事务写回标签（维持纯音频 `audio_frame_blake3` 指纹不变，规避 ID3v1 30 字节截断，并可将 FLAC 非标准前置 ID3v2 回填为 `VorbisComments` 后剥离），配合高性能批量目录整理（`LibraryFolderOrganizerService`，含写前日志事务 `organize_journal.json`）、曲库重复曲目审查清理（`LibraryDuplicateAuditService`）、OGG 转无损 FLAC 原地替换（`OggToFlacConversionService`）、多源基础元数据消歧、Rust 原生并行五维声学特征推理、多瀑布流高清专辑封面补齐与多语种共享词典同步。

---

### 3. 双端 Zune / Metro 界面体系（`v1.0.15`）

* **Windows 11 桌面端（WinUI 3 / `.NET 11`）**：暖纸浅色 `#F7F6F2` + OLED 纯黑 `#000000` / Studio Slate `#09090B` 双场高对比工作台（三字典对齐 `ZuneTonalBorderBrush` 高对比度实线边界，浅色 `ZuneInkTertiaryBrush` `#595751` 通过 WCAG AA `>6.1:1`），集成启动首帧主题预载、`ResizableSplitterBar` 可拖拽分栏、`Ctrl+Shift+T` 一键明暗切换、`Ctrl+E` `680px` 全局 Omnibox 命令面板（`CommandPaletteView` + `CommandPaletteMatcher` 融合结构化五维 Facet 检索与指令过滤）、`Ctrl+L` 一键定位当前在播曲目、5 级连通信号链路弹出面板（`SignalPathPopoverView`，按窗口覆盖主题动态解析字典画刷）、DWM / 任务栏双图标绑定与动态播放曲目窗口标题联动；顶部 **`quickplay · collection · now playing · studio`** 四大枢纽（`quickplay` 重构为三段自适应全景编辑流：Auto-DJ 首曲封面/配方/5 柱能量包络与实名曲目 5 槽跨端接力卡、支持右上角悬停移除徽标与右键即时解除固定的非对称 Bento 置顶与常听墙、新入库/尘封重温双联画报，并落实单击 `210ms` 防抖进详情、右下角 `▶`/双击直通起播的双热区分离），以及 9 维馆藏子视图（含独立 **`ClassicalCollectionView`** 古典层级视图与自适应 `WrapPanel`，支持 `164×164` 专辑墙悬停微抬升与底部渐隐遮罩、曲目行悬停直达播放 / 红心 / 插队按钮与在播行着色、中文 IME 组字防打断与 CJK 子串全局检索）；`studio` 净空冗余命令栏，升级为 `1380px` 双通道近场控制台（支持**为每台已配对设备独立配置同步策略与同步队列**、`<1040px` 自动单列堆叠、一键复制 LAN 端点、平静防护门镜像清理开关、拖拽 Outbox 空态引导、Last.fm 协议规格卡与车载 USB 导出预检清单）与 **`inbox` 7 列语义差异分拣台**（曲库健康度丝带、收纳式智能补全/维护菜单、原值 → 建议值差异与置信度进度条、`Y/N` 自动跳过已批准行）；`settings` 重构为 **`1260px` Roon Muse 6 模块双栏信号流母带机架**（支持按每一个音频输出设备独立记忆配置、清零嵌套 `<Expander>`，含 `← 返回工作台 (Esc)` 空间返回、5 阶实时信号链丝带、6 模块信号栈、HiDPI 自适应 `196px` 对数 10 频段 `DspResponseCanvas` 与 `A/B BYPASS` 直通对比叠加提示、存储格式分布、4 张带 `● 启用中` 状态的视觉主题色卡与 3 列实体键帽快捷键矩阵）；`now playing` 采用无框音乐厅编辑级唱片舞台（`42–46px` 标题排印、双焦点氛围晕染画布、静默底栏、三行自适应古典舞台、经典哑光/封面珠光/微沟槽衍射旋转碟面与半抽出封套双态切换，并锁定元数据区宽 + 定宽等宽实时遥测槽位消除播放抖动）、精简去重后的底部 72px 一体化波形播控栏（支持封面悬停交互与音量滚轮调节）、SMTC 古典时间线与支持封面主色联动和波形指针拖拽的 `F11` OLED 壁挂钟。双窗体全部 6 处画布运行于 **SkiaSharp `4.159.0` GPU `SKSwapChainPanel`**（ANGLE `d39da9a2abc4` + DWM VSync 驱动，零空闲渲染），`ScenesDeck` / `FilterDrawer` / `SyncScrobble` / `Settings` 四大重型面板采用 **`LazyPanelHost` 可控懒创建 `UserControl`**，并辅以加固后的零 FFI/JSON 位掩码五维筛选（`FiveDimBitmaskEvaluator`）、惰性分组/古典子集合及零重连乐观红心标定。
* **Android 移动端（Kotlin / Jetpack Compose + Material 3）**：暖纸浅色 `#F7F6F2` + Studio Slate `#09090B` / OLED 纯黑双栈（XML + Compose）主题统一与紧凑列表密度选项（`compactListDensity`），集成动态派生容器色（`TonewiseComposeTheme`）与共享手势交互工具（`ComposeGestures`），顶部 **`quickplay · collection · autodj`** 三大枢纽（`quickplay` 启用 `sync_kv` 快照首帧直出、冷启动提速与后台稳定性加固，重构无框色阶声场入口头卡——配 `3dp` 强调色竖条、5 柱时间能量包络条、`48dp` 方形封面开场预览/重骰 `Start Mix`、暂停态 `34dp` 静默续播条，支持跟随 `roundMode` 动态圆角响应的专辑 / 歌单堆叠 / 艺人拼贴 Pins 置顶封面与双热区交互（主体/标题进详情、右下角 `44dp` 缓冲热区直接起播），以及优先展示落针曲名、过滤协议 UUID 的 `Relay Slots` 接力卡；`collection` 涵盖 `albums · tracks · artists · genres · classical · conductors · playlists` 七维视图，支持横向渐隐、再次点击当前枢纽平滑回顶、曲目行 `TonewiseTrackSwipeCallback` 双向弹簧滑轨、时长与声学规格微徽标 `192k`/`96k`/`FLAC`/`DSD`、专辑详情多行标题与规格/固定胶囊及可水平滚动古典面包屑与作品编号徽标 `BWV`/`Op.`/`K.`；`autodj` 提供吸底启动栏与能量曲线微图）；横屏宽屏启用双栏适配（`layout-w600dp-land` / `layout-w720dp-land` / `layout-w720dp-h520dp`）；`SearchFragment` Mobile Omnibox 提供一键清空、一键五维 Facet 过滤条与快捷指令/零输入发现面板；队列页新增实时在播定位、剩余时长遥测与导出 M3U8；竖屏 `Now Playing` 采用双瓣 `+28°` 光影背景、光学护底蒙版、离屏缓存旋转唱片舞台（零闪烁切态、三质感碟面切换与可摆动唱臂）、原生 `AirPlayPickerDialog` 无线音箱直连面板、`21sp` 两行作品标题与行内 `5D` 标签胶囊（古典四行清晰展示`作曲家 · 作品名（自动剥离重复作曲家前缀）· 乐章 · 演绎/年份`，非古典严格三行展示`歌曲名 · 艺人 · 专辑/时间`，底部迷你播控条支持上滑展开、切歌方向滑入与古典作品标题同步）以及带 `elapsed · -remaining` 精准拖拽提示的 `WavySlider`；`···` 全局指令抽屉集成在播迷你控制卡及 `System / Light / Dark` 与封面取色快切；`SignalPathDialog` 升级为 5 级连通信号链路拓扑并内联 64-bit DSP / Crossfeed / Limiter 开关（同步展示 AirPlay 2 ALAC 无损链路、蓝牙 `-1.0 dBTP` 保护、应用内重采样与 UAC2 直通状态徽标）；`ScenesAndSyncDialog` 升级为无框色阶 + `3dp` 强调轨双分页控制台（支持**按每台同步设备独立开启配置同步与播放队列同步**、`LAN & USB` 近场直连 + 一键复制 Host URL + 5 槽位实名曲目接力 / `Last.fm` 三列制表账本与协议规格卡）；`DspControlDialog` 内联 5 阶实时信号链微丝带、`184dp` 带 dB/Hz 刻度与 `A/B BYPASS` 叠加提示的对数频响仪、一键「归零 EQ」及 ISO 226:2023 等响度调节（拆解 `DspSheetCallbacks` 与 `DspAutoEqTabSection` 根治 Android 17 R8/ART `VerifyError`）；`Settings` 根页、音频页（含当前输出设备独立记忆状态卡与一键重置）与外观页挂载 Compose 头部仪表盘，提供实时信号纯净度裁决、快捷机架直达按钮与 4 张双场光学主题视觉色卡（`OLED 纯黑` / `柔黑工作室` / `典藏暖纸` / `跟随系统`），全部适配大字号缩放、三键系统导航栏 Edge-to-Edge 避让与 48 dp TalkBack 无障碍交互。UI 渲染链路启用 `ViewOutlineProvider` 硬件位图封面与 `48 MiB` Coil 磁盘缓存、离屏马赛克/唱片碟面异步合成、`ZunePanoramaHeaderView` 零 `saveLayer` 渐变融底、详情/队列后台排序与词典懒加载、按需 `OnPreDrawListener` 及 `O(1)` 队列索引回执。
* **双端 AutoDJ 场景化与多样化编排**：基于 Gumbel-Top-K 随机采样、近期播放衰减、Top-10 Softmax 首曲加权、8 首冷却窗口及分能量桶弧线编排，在严格保持五维场景规则与古典整部作品展开前提下避免重复首曲。

---

### 4. 无云双端同步（LAN Sync v2 & USB ADB）

* **双通道近场直连**：基于 `_tonewise._tcp` mDNS + 6 位配对码建立局域网传输（`Range` 断点续传、`/api/v2/report` 状态快照与页脚快检），并支持 USB ADB 自动隧道直推（批量 `stat` 封面查漏、`PARTIAL_WAKE_LOCK` 保活、90 s 停滞看门狗与 45 s 僵尸会话接管）。
* **双向清晰账本与按设备独立同步策略**：支持**为每一台已配对的同步设备独立配置「同步偏好设置 / 同步播放队列 / 歌单镜像策略」**；PC → 手机执行单向防污染歌单与音频镜像（SAF/URI 缓存、`(1)` 副本拦截、`NFC/NFD` O(N) 对齐、BLAKE3 指纹免重复传、五道清理熔断开关与失效歌单自动剪除），并支持 **`.tonewise/dsp_profiles` 设备 DSP 配置同步**（`/api/v1/dsp-profiles` 与 `/api/v1/dsp-profiles/{*name}`，内置路径穿越防护）；手机 ⇄ PC 双向同步播放次数 / Last.fm 账本、基于 `*_device` 的 LWW 五维标签、Auto-EQ 规则、在播队列及 5 槽位场景接力。

---

## 系统架构与仓库目录

| 目录 | 技术栈 | 核心职责 |
| :--- | :--- | :--- |
| [core/](core) | Rust 2024 | `tonewise-metadata`、`tonewise-rules`、`tonewise-dsp-core`（统一 `TonewiseRtDspEngine` 64-bit RT DSP / BS.1770-4 v2 响度 / `symphonia` `f64` 解码）、`tonewise-airplay`（原生 AirPlay 2 实时无损 ALAC 推流）、`tonewise-sync`、`tonewise-ffi`、`tonewise-cli` |
| [desktop/](desktop) | .NET 11 / C# / WinUI 3 | Windows 11 工作台、WASAPI Exclusive / ASIO / DoP / AirPlay 2 / 卷积声学引擎、多端点记忆、LAN / USB 同步宿主与测试集 |
| [android/](android) | Kotlin / Jetpack Compose / Media3 | Android 客户端（`:app`、`:musikr` 标签引擎、定制 `media/` 与 `patches/`） |
| [protocol/](protocol) | SQL / JSON / Fixture | `manifest.db` Schema v3 DDL、五维场景定义、共享词典与古典归并黄金夹具 |
| [scripts/](scripts) | PowerShell 7 | Media3 补丁应用与 Rust 双端产物（`.dll` / `.so`）编译分发脚本 |
| [docs/assets/](docs/assets) | Assets | 品牌图标、横幅与双端界面预览图 |

---

## 发行包下载（`v1.0.15.1`）

最新构建并校验的双端发行包通过 [GitHub Releases (`v1.0.15.1`)](https://github.com/shawnshi/Tonewise/releases/tag/v1.0.15.1) 附件分发：

| 平台 | 安装包 / 发行归档 | 版本与运行环境 | 文件大小 | SHA-256 |
| :--- | :--- | :--- | :--- | :--- |
| **Android** | [tonewise-android-release.apk](https://github.com/shawnshi/Tonewise/releases/download/v1.0.15.1/tonewise-android-release.apk) | `com.shawnshi.tonewise` · `v1.0.15`（`versionCode 115`） | `21,934,619` bytes（~`20.92` MiB） | `ae6ef4025aeda0e81369720a920b2474ba1d54b263277dd53f99c598281a28ba` |
| **Windows x64** | [tonewise-windows-x64-release.zip](https://github.com/shawnshi/Tonewise/releases/download/v1.0.15.1/tonewise-windows-x64-release.zip) | `v1.0.15` · WinUI 3（`net11.0-windows10.0.26100.0`） | `53,949,326` bytes（~`51.45` MiB） | `7d727122876fc730498c5c6996d7663f669b0809e8267af7980c9fcefec13e3f` |

* **Android 签名与升级说明**：已通过 R8 优化、`zipalign` 对齐与 `apksigner` 校验（`arm64-v8a` / `armeabi-v7a` / `x86` / `x86_64`）；发行包沿用本地调试密钥封装以支持同签名无损覆盖升级（Room `CacheDatabase v75 → v76` 与 `PersistenceDatabase v27–37 → v38` 自动无损迁移）；如需独立发布签名可通过 `TONEWISE_RELEASE_*` 环境变量配合 `-PrequireReleaseSigning` 构建。
* **Windows x64 运行说明**：解压后运行 `Tonewise.Desktop.exe`（需安装 .NET 11 Desktop Runtime；Windows App SDK 1.7、SkiaSharp `4.159.0`（ANGLE GPU）、Rust `tonewise_core.dll` 与 `tonewise-cli.exe` 已内置；USB 自动同步自动探测 `adb.exe`）。

---

## 界面预览

### Android 移动端

| Quickplay 速播与固定直达墙 | Collection 馆藏与古典索引 | Now Playing 播放舞台与四元组 |
| :---: | :---: | :---: |
| <img src="docs/assets/screenshots/mobile-01-scenes.png" alt="Android Quickplay 速播与固定直达墙" width="260"> | <img src="docs/assets/screenshots/mobile-02-library.png" alt="Android Collection 馆藏与古典索引" width="260"> | <img src="docs/assets/screenshots/mobile-03-playback-classical.png" alt="Android Now Playing 播放舞台与四元组" width="260"> |
| **64-bit 浮点参量均衡与 Auto-EQ** | **五维 Focus 漏斗与快速标定** | **精简版右上角 `···` 工具抽屉** |
| <img src="docs/assets/screenshots/mobile-04-dsp.png" alt="Android 64-bit 浮点参量均衡与 Auto-EQ" width="260"> | <img src="docs/assets/screenshots/mobile-05-focus-quicktag.png" alt="Android 五维 Focus 漏斗与快速标定" width="260"> | <img src="docs/assets/screenshots/mobile-06-sync-hub.png" alt="Android 精简版右上角工具抽屉" width="260"> |

### Windows 11 桌面端

| Quickplay 速播全景与封面直达墙 | Collection 馆藏与古典属性检查器 |
| :---: | :---: |
| <img src="docs/assets/screenshots/desktop-01-library-workbench.png" alt="Windows Quickplay 速播全景与封面直达墙" width="460"> | <img src="docs/assets/screenshots/desktop-02-classical-works.png" alt="Windows Collection 馆藏与古典属性检查器" width="460"> |
| **Now Playing 专辑拼贴画廊与可收起队列** | **Studio 工坊与局域网 / USB 自动同步** |
| <img src="docs/assets/screenshots/desktop-03-scenes-autodj.png" alt="Windows Now Playing 专辑拼贴画廊与可收起队列" width="460"> | <img src="docs/assets/screenshots/desktop-04-lan-sync.png" alt="Windows Studio 工坊与局域网 / USB 自动同步" width="460"> |

---

## Android 权限说明

Tonewise 不包含商业分析、崩溃上传或云端账号，所有权限仅用于本地音频与近场同步：

| 权限组 | 具体权限 | 用途说明 |
| :--- | :--- | :--- |
| 本地存储 | `READ_MEDIA_AUDIO`、`READ_EXTERNAL_STORAGE`（`maxSdk 32`） | 读取本地音乐文件、嵌入式封面与 `booklet.pdf` 数码画册 |
| 后台与保活 | `FOREGROUND_SERVICE`、`FOREGROUND_SERVICE_MEDIA_PLAYBACK`、`FOREGROUND_SERVICE_DATA_SYNC`、`WAKE_LOCK` | 保障息屏播放与局域网 / USB 同步传输稳定 |
| 通知栏 | `POST_NOTIFICATIONS` | 展示媒体播控通知与曲库扫描进度 |
| 本地网络 | `INTERNET`、`ACCESS_NETWORK_STATE`、`CHANGE_WIFI_MULTICAST_STATE` | 仅用于 `_airplay._tcp` 局域网无损音箱发现与推流、`_tonewise._tcp` 近场同步发现及可选元数据查询 |
| USB 外设（可选） | `android.hardware.usb.host`（`required="false"`） | 仅在开启 Tier-1 用户态 UAC2 USB DAC 直通时枚举并请求外接解码器权限 |

---

## 从源码构建与测试（Windows 11）

构建环境要求：Windows 11、PowerShell 7、JDK 21、CMake 3.22.1+、Ninja、Android NDK `28.2.13676358`、Rust stable 工具链，以及 .NET 11 SDK。

### 1. 克隆仓库、打入 Media3 补丁并编译 `tonewise-core`

```powershell
git -c core.autocrlf=false -c core.symlinks=true -c core.longpaths=true clone --recurse-submodules https://github.com/shawnshi/Tonewise.git
cd Tonewise
.\scripts\apply-media-patch.ps1
.\scripts\build-core-desktop.ps1
.\scripts\build-core-android.ps1
```

### 2. 编译 Android FFmpeg 静态库（MSYS2 UCRT64，首次构建执行一次）

`:musikr` 自动通过 CMake 编译四架构 TagLib；Media3 FFmpeg 解码静态库需在 MSYS2 UCRT64 终端执行一次编译：

```bash
pacman -Syu
pacman -S --needed base-devel diffutils nasm perl mingw-w64-ucrt-x86_64-gcc

module="$(cygpath -u "$PWD/android/media/libraries/decoder_ffmpeg/src/main")"
sdk="$(cygpath -u "${ANDROID_HOME:-$LOCALAPPDATA/Android/Sdk}")"
ndk="$sdk/ndk/28.2.13676358"
bash "$module/jni/build_ffmpeg.sh" "$module" "$ndk" windows-x86_64 21 flac alac
```

### 3. 测试与打包 Rust 内核及 Windows 桌面端

```powershell
cargo test --manifest-path core\Cargo.toml --workspace
cargo build --manifest-path core\Cargo.toml --release -p tonewise-ffi -p tonewise-cli
dotnet build desktop\Tonewise.sln -c Release -p:Platform=x64
dotnet test desktop\Tonewise.sln -p:Platform=x64
dotnet publish desktop\src\Tonewise.Desktop\Tonewise.Desktop.csproj -c Release -r win-x64 -p:Platform=x64 --self-contained false -o <publish-dir>
```

### 4. 测试、构建与真机部署 Android 端

```powershell
Set-Location android
.\gradlew.bat :musikr:testDebugUnitTest :app:testDebugUnitTest :app:assembleDebug

# 独立发布签名（需配置 TONEWISE_RELEASE_* 环境变量）
.\gradlew.bat :app:assembleRelease -PrequireReleaseSigning

# 本地开发/覆盖升级签名（使用调试密钥）
.\gradlew.bat :app:assembleRelease -PuseDebugSigning
adb install -r -d app\build\outputs\apk\release\app-release.apk
```

---

## 致谢与开源协议

Tonewise 得益于 [Media3 ExoPlayer](https://developer.android.com/guide/topics/media/exoplayer)、Jetpack Compose、WinUI 3、SkiaSharp、TagLib、`lofty` 与 `symphonia` 等开源基础设施。

[![GNU GPLv3 Image](https://www.gnu.org/graphics/gplv3-127x51.png)](https://www.gnu.org/licenses/gpl-3.0.en.html)

本项目基于 [GNU General Public License v3.0 or later](https://www.gnu.org/licenses/gpl-3.0.en.html) 开源发布，你可以自由地使用、研究、分享与改进本软件。
