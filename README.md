<p align="center"><img src="docs/assets/tonewise-icon.jpg" width="140" alt="Tonewise Icon"></p>
<h1 align="center"><b>Tonewise 知律</b></h1>
<h4 align="center">懂作品的章法，亦懂入景的直觉。Structured for works. Built for scenes. Bit-perfect to the ear.</h4>
<p align="center"><code>v1.0.13</code> · <code>GPL-3.0</code> · <code>Rust 2024</code> · <code>WinUI 3 (.NET 11)</code> · <code>Android Kotlin / Compose</code></p>

<p align="center"><img src="docs/assets/tonewise-banner.jpg" width="640" alt="Tonewise Banner"></p>

## 定位与核心理念

流媒体时代不缺音乐入口，缺的是尊重专辑叙事与录音本貌的本地听音器物。通用播放器通常按流行单曲逻辑设计：交响曲的乐章被随机打散，爵士三重奏里的伴奏名家无处检索，精心抓轨的数百张无损专辑最终困在目录层级里吃灰。

**Tonewise（知律）** 是一款面向古典、爵士与摇滚本地无损曲库打造的开源跨端音乐系统。项目以 **Rust 同源内核（`core/`）+ Windows 11 原生桌面端（`desktop/`）+ Android 移动端（`android/`，基于 [Auxio](https://github.com/OxygenCobalt/Auxio) 深度重构）+ `.tonewise/` 同步协议（`protocol/`）**，构成“PC 重算力策展与母带直通 + 手机随身零摩擦入景 + 局域网 / USB 无云同步”的本地听音体系。

---

## 核心能力

### 1. 64-bit 声学引擎与双层串联 Auto-EQ

* **双端同源浮点 DSP（`tonewise-dsp-core`）**：内置可热更新的 64-bit Biquad 参数均衡器（`15 ms` 系数平滑过渡，支持 L/R 分声道滤波掩码与级联多频段真实峰值防削波，动态增删/清空频段保留 IIR 状态并执行单位响应平滑过渡，Android 端压缩平直 0 dB / 禁用频段至紧凑活动数组）、循环单调双端队列均摊 O(1) 的 `3 ms` 前瞻滑动峰值与滑动均值平滑包络 `C¹` 软限幅（支持 3 ms 延迟线干湿交叉淡入淡出、`onQueueEndOfStream` 尾帧排空与 `NaN`/非有限值净化），以及 EqualizerAPO `Filter <n>:` 编号行跨端解析。
* **双层串联 Auto-EQ（`auto_eq.rs`）**：将“Layer A 设备校准”与“Layer B 流派 / 人声内容自适应”自动叠加并执行防削波合成（支持禁用短路与 64 槽 LRU 档位缓存）；古典纯器乐默认保持 Flat `0 dB` 并支持可选自动联动 Bauer Crossfeed。
* **Windows 11 母带直通（`Tonewise.Audio`）**：支持 Event-Driven WASAPI Exclusive（`24-in-32` / `24-bit` / `16-bit` / `32-bit float` 零分配 PCM 适配器）与 Shared 零分配浮点输出，配合 Windows `1 ms` 高精度定时器（`HighResolutionTimerGuard`）与渲染线程 MMCSS `Pro Audio` 调度（`MmcssThreadGuard`）；集成高精度 sinc 重采样（`HighPrecisionResamplerProvider` + 吉布斯过冲软削波保护）、`800–1500 ms` 异步预读解码环与 64 帧余弦欠载消隐（`DecodeReadAheadSampleProvider`）、基于真实硬件 DMA 缓冲时长的切曲/停止/Seek 排空与微淡入（`TonewiseAudioEngine`）及原子批量参数下发（`SetPreferencesBatch`）；同时支持 ASIO 输出、`.dsf` / `.dff` 原生 DSD→`352.8 kHz / 64-bit DXD`（127-tap FIR 抽取）、4× ITU-R BS.1770-4 True Peak 前瞻限幅与 16-bit 二阶心理声学噪声整形 / 24-bit TPDF 抖动（`TpdfDitherProcessor`）、IIR 非正规数归零保护、ISO 226 动态等响度平滑过渡、缓存级分区零延迟 FFT FIR / `.sofa` 双耳卷积、实时声学健康遥测（`AudioHealthTelemetry`）、Modern Standby 锁屏 / 息屏保活与设备热插拔自愈重连；默认启用双层音量安全护栏（`Bit-Perfect 0 dB` 锁定开关与按输出端点记忆音量 / `> -12 dB` 安全钳位及一键恢复条），并在桌面调音台提供 Skia 实时对数频率（`60 Hz–16 kHz`）与 dB 刻度 DSP 频响分析画布、Layer A 渐变填充及机架参数面板直达跳转。
* **Android 无损直通与实时调音**：通过 `media-float-dsp-processors.patch` 打通 Media3 32-bit 浮点处理链并集成 FFmpeg FLAC / ALAC 软解，内置零分配音频热路径、64-bit Biquad（支持中流增删频段无爆音渐变）+ 4× ITU-R BS.1770-4 True Peak 滑动均值前瞻软拐点（`0.97`）限幅与浮点输出软削波保护、16-bit 二阶噪声整形 / 24-bit TPDF 抖动、IIR 非正规数与 `NaN`/非有限采样净化、Crossfeed / 声道平衡 / MonoFold / ReplayGain（含归零平滑过渡）斜坡渐变、Flat/RG=0 模式下同样生效的 `10 ms` 起播/切曲/Seek/恢复微淡入、USB DAC `BIT_PERFECT` 硬件直通、Mixer 位深一致性校验与等响度 A/B 盲听对比；真实信号链路面板（`SignalPathDialog`）与三分页 DSP 控制台（`PEQ / Stage / Auto-EQ`）集成无锁实时 `dBTP / Limiter GR / Underruns` 声学遥测、True Peak 限幅天花板档位、噪声整形开关、实时频响曲线、48 dp TalkBack 无障碍兼容 10 段垂直推子（支持防误触垂直滑动锁、`0.0 dB` 归零触觉反馈）与 `BIT_PERFECT` 硬件直通硬锁提示。

### 2. 古典与专辑一等公民索引

* **多维度古典元数据建模与 Schema v3 加速**：`manifest.db` 升级至 Schema v3（内置 `tracks_fts` SQLite FTS5 全文检索触发器、`dj_scene_mask` / `mood_cluster_mask` 位掩码与复合索引），Rust FFI 提供批处理场景求值、轨道探测与零 JSON 二进制波形查表；Android `:musikr` 启用 `JNI_OnLoad` 全局缓存与 32 KB `pread()` 文件描述符直读扫描。深度解析 `WORK`、`MOVEMENTNAME`、`MOVEMENTNUMBER`、`MUSICBRAINZ_WORKID` 与作曲家 / 指挥字段，支持罗马数字乐章序号（`I–XCIX`）与复合西文 / 中文姓氏规整；双端统一采用 `normalizedComposer::rawWork` 作品聚合主键策略（避免乐章级 `MUSICBRAINZ_WORKID` 导致同作品在移动端拆裂），并在 Rust / C# / Kotlin 三栈实现一致的脏 `WORK` 乐章后缀剥离（`protocol/fixtures/classical_golden.json` 黄金用例校验）；支持“作曲家 → 作品 → 录音版本”三级联动检索，并在播放与洗牌时自动按作品整部展开、按指挥维度隔离合辑同作品录音。
* **版本对比与数码画册**：支持同一作品多个演绎版本之间一键比对与按比例进度切曲；内置基于原生 `PdfRenderer` 的专辑 `booklet.pdf` 阅读器（Android 支持 `1×–4×` 缩放平移、Warm Paper 底色与页面位图自动回收，桌面端解耦正在播放与编辑态 Booklet）。
* **安全原子标签策展**：桌面端审校台基于 Rust `lofty` 实现原地事务写回（保留纯音频 `audio_frame_blake3` 不变、规避 ID3v1 30 字节截断异常，并支持自动将 FLAC 非标准前置 `ID3v2` 标签回填至 `VorbisComments` 后原子剥离修复）与写前日志事务化目录整理（`organize_journal.json`），结合多源基础元数据检索、增强型 `.cue` 解析与发行版消歧（`BasicMetadataLookupService` / `ReleaseDisambiguatorService` / `CueSheetAndSiblingResolver`）、多模态五维声学特征推理（`Acoustic5DInferenceService`）与古典元数据巡检维护（`ClassicalMetadataLookupService` / `ClassicalAuditAndMaintenanceService`）；在 `protocol/` 与 `android/` 间同步共享多语种 `composer_metadata.json` 等作曲家 / 艺人 / 流派规整词典与 ICU 汉字拼音映射表，跨端统一支持多值标签解析、增量自愈重扫与重复音频指纹跳过缓存。

### 3. 双端 Zune / Metro 界面体系（`v1.0.13`）

* **Windows 11 桌面端**：基于 WinUI 3（`.NET 11`）无边框壳层与 `ZuneTokens` / `ZuneMotionHelper` 动效体系构建纯黑 `#000000` / 纯白 `#FFFFFF` 双场高对比工作台（支持启动首帧持久化主题预载、DWM 标题栏与 Win32 任务栏图标双重绑定、双场语义令牌与暗色高对比强调色 `#FF5C9E`、枢纽切换连续位移动效与黑胶唱盘弹簧物理转场），顶部设 **`quickplay · collection · now playing · studio`** 四大枢纽与 9 维馆藏子视图（`playlists · scenes · genres · albums · tracks · artists · classical · conductors · folder`，默认曲目列表按`艺人 → 作品/专辑 → 乐章/曲目序`聚合排序，支持专辑多维排序、零结果一键清空筛选、`Ctrl+M` 多选、`Ctrl+A` 全选、`Ctrl+Shift+P` 异步添加到歌单、`Delete / Shift+Delete` 回收站/永久删除与 `Ctrl+Shift+Backspace` 清空筛选等全键盘工作流），集成歌单/百科缓存索引与后台预物化 `quickplay` 切换、三行自适应古典 / 流行播放舞台、两段式 `Composer → Work → Recording → Movement` 树、`up next | booklet | recordings` 默认收起的可展开队列面板、黑胶唱盘 / 半抽出封套双态播放舞台（`SKCodec` 降采样、支持`经典纯黑 / 封面同色 / 透明彩胶`三质感切换与可交互唱针 / 唱片控制）、五维场景兜底推理矩阵、SMTC 古典元数据时间线与 Windows 11 壳层应用身份自注册（`AUMID` + 开始菜单快捷方式），以及 `F11` 纯黑 OLED 黑胶壁挂钟。
* **Android 移动端**：
  * **双端 L1/L2 归一、Zune 视觉令牌与冷启瞬显**：统一 Material 3 / Jetpack Compose 与 XML 视图体系的 `TonewiseComposeTheme`、`ZuneColorMath` 色彩对比引擎与规范化排版层级；顶部 **`quickplay · collection · autodj`** 三大枢纽集成严格视口裁切与 RTL 视差适配的 `ZunePanoramaHeaderView` 及触觉反馈（`quickplay` 启用 `sync_kv` 快照首帧直出与 O(N) 堆顶 Top-K 预热，展示主题色边缘线编辑风卡片与 90 天未播重温卡，并内置 5 槽位预设场景接力条 `Relay Slots`）；`autodj` 集成内联五维 Focus 漏斗与实时预览队列；`collection` 收敛为 **`albums · tracks · artists · genres · classical · conductors · playlists`** 七维常驻二级视图（`classical` 保留两段式结构、后台生成大队列作品洗牌并保存选中作曲家状态），搜索页采用预归一化 NFKD 索引、120 ms 输入防抖与空结果“清空搜索”引导，支持古典 `Composers` / `Conductors` 与 `workName` 检索维度。
  * **Option B 播放控制台与同步抽屉**：采用双瓣 `+28°` 大气光影背景与 `ZuneMosaicBackdropView` 离屏缓存、`VinylTurntableView` 角速度惯性启停黑胶唱盘（随进度跟踪摆动唱臂、单击播放/暂停与中心封面交叉淡入），搭配整洁的三行自适应固定高度信息区（主舞台歌曲信息下方直连波形进度条，完整编解码与链路遥测收敛于 `SignalPathDialog` 菜单入口）；自定义 `WavySlider` 支持 RTL 方向感知的 `0.25×` 精细拖拽与触觉光晕，迷你播放条 `PlaybackBarFragment` 支持跟手横向切歌与动态强调色渲染，且 `SignalPathDialog` / `DspControlDialog` 均针对三键系统导航栏完成全面边到边（Edge-to-Edge）避让与滚动防遮挡；默认收起播放队列抽屉，底部采用单排工具胶囊栏（`Booklet · DSP · Queue (N)` + `BIT_PERFECT` 硬件直通 / `SHUFFLE LOCK` / 多版本徽标）；精简 `Sync & Last.fm` 抽屉并支持大批量镜像清理应用内确认交互。

### 4. 无云双端同步（LAN Sync v2 & USB ADB）

* **双通道近场发现与直推**：通过 `_tonewise._tcp` mDNS + 6 位配对码建立安全连接，支持局域网 `Range` 断点传输（`/api/v2/report` 单趟状态快照、头尾 160B 页脚快检与按需 WAL checkpoint）与插线 USB ADB 自动直推隧道（单次 `stat` 批量封面查漏与多并发上传，内置有界重连超时收敛、`PARTIAL_WAKE_LOCK` 保活、90s 停滞看门狗与 45s 僵尸会话自动接管）。
* **职责明确的双向账本**：PC→手机执行单向防污染歌单与音频镜像，内置五道清理熔断保护与双端对齐护栏（SAF 目录与 URI LRU 缓存及 `(1)` 自动重命名副本拦截、跨平台 Unicode `NFC/NFD` 相对路径 O(N) 索引、并发 BLAKE3 指纹预检与本地已有封面免重复下载、大批量清理双端确认与 USB 本机直连信任路径、fail-safe `managed_only` 默认策略与 POSIX 安全引用 ADB 批量清理、仅含封面残留空目录回收、桌面端同步范围 / ADB 回退显式开关，以及失效歌单订阅自动清理与`清理失效订阅`快捷操作）；手机⇄PC 双向同步播放次数 / Last.fm 账本、基于设备维 `*_device` 可交换决胜与 FFI panic 隔离的 LWW 五维标签与评分、Auto-EQ 规则及 5 槽位场景接力，并内置跨语种拼音 / 繁简 / 日文新字体 / 别名歌单精准匹配引擎。

---

## 系统架构与仓库目录

| 目录 | 技术栈 | 核心职责 |
| :--- | :--- | :--- |
| [core/](core) | Rust 2024 | `tonewise-metadata`、`tonewise-rules`、`tonewise-dsp-core`、`tonewise-sync`、`tonewise-ffi`、`tonewise-cli` 六大共享 crate |
| [desktop/](desktop) | .NET 11 / C# / WinUI 3 | Windows 11 桌面工作台、WASAPI / ASIO 声学引擎、LAN / USB 同步宿主与桌面端单测 |
| [android/](android) | Kotlin / Jetpack Compose / Media3 | Android 客户端（`:app`、`:musikr` 标签引擎、定制 `media/` 与 `patches/`） |
| [protocol/](protocol) | SQL / JSON / Fixture | `manifest.db` DDL、五维场景 Schema、共享词典（拼音 / 艺人白名单 / 别名 / 流派）与黄金测试夹具 |
| [scripts/](scripts) | PowerShell 7 | Media3 补丁应用与 Rust 双端产物（`.dll` / `.so`）编译分发脚本 |
| [releases/](releases) | APK / ZIP | 已构建校验的 Android APK 与 Windows x64 发行归档 |
| [docs/assets/](docs/assets) | Assets | 品牌图标、横幅与双端界面视觉资产 |

---

## 发行包下载（`v1.0.13`）

仓库随附最新构建并校验的双端 Release 发行包：

| 平台 | 安装包 / 发行归档 | 版本与运行环境 | 文件大小 | SHA-256 |
| :--- | :--- | :--- | :--- | :--- |
| **Android** | [releases/tonewise-android-release.apk](releases/tonewise-android-release.apk) | `com.shawnshi.tonewise` · `v1.0.13`（`versionCode 113`） | `17,115,455` bytes（~16.32 MiB） | `e14459dd27016ee36ba6a21b5ef54cc99b6a27a3a0543e9651fcf913886b2bdd` |
| **Windows x64** | [releases/tonewise-windows-x64-release.zip](releases/tonewise-windows-x64-release.zip) | `v1.0.13` · WinUI 3（`net11.0-windows10.0.26100.0`） | `49,644,298` bytes（~47.34 MiB） | `4330478287a920756e857c678778526f515d0821b11809917fe83bd124df3180` |

* **Android 签名与升级说明**：已通过 R8 优化、`zipalign` 4 字节对齐与 `apksigner` 校验（覆盖 `arm64-v8a`、`armeabi-v7a`、`x86`、`x86_64`）；当前仓库发行包使用调试签名密钥封装以保持本地覆盖升级一致，正式构建可通过 `TONEWISE_RELEASE_*` 环境变量与 `-PrequireReleaseSigning` 启用独立发布签名。
* **Windows x64 运行说明**：解压 `tonewise-windows-x64-release.zip` 后运行 `Tonewise.Desktop.exe`（需安装 .NET 11 Desktop Runtime；Windows App SDK 1.7、Rust `tonewise_core.dll` 与 `tonewise-cli.exe` 已自包含打包；USB 自动同步支持自动探测 `adb.exe`）。

---

## 界面预览

> 以下预览图展示 Zune / Metro 视觉基线与桌面 / 移动核心布局；`v1.0.13` 已完成 Wave 1 & Wave 2 Zune / Metro 2.0 双端体验与交互细节打磨（`ZuneTokens` / `ZuneMotionHelper` / `TonewiseComposeTheme` / 实时频响与三分页 DSP 控制台 / `WavySlider` 与触觉微交互）、双端 L1/L2 信息架构归一、双端三质感彩胶唱盘与 `Now Playing` / OLED 黑胶时钟重排、古典作品双端归并一致、Windows 11 SMTC 身份修复，以及镜像清理双端护栏与 Last.fm 同步升级。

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

Tonewise 不包含任何商业分析、崩溃遥测或云端账号服务，所有权限仅用于本地音频与近场同步：

| 权限组 | 具体权限 | 用途说明 |
| :--- | :--- | :--- |
| 本地存储 | `READ_MEDIA_AUDIO`、`READ_EXTERNAL_STORAGE`（`maxSdk 32`） | 读取本地音乐目录、嵌入式封面与 `booklet.pdf` 数码画册 |
| 后台与保活 | `FOREGROUND_SERVICE`、`FOREGROUND_SERVICE_MEDIA_PLAYBACK`、`FOREGROUND_SERVICE_DATA_SYNC`、`WAKE_LOCK` | 保障息屏播放与局域网 / USB 同步传输不中断 |
| 通知栏 | `POST_NOTIFICATIONS` | 展示媒体播控通知与曲库索引进度 |
| 本地网络 | `INTERNET`、`ACCESS_NETWORK_STATE`、`CHANGE_WIFI_MULTICAST_STATE` | 仅用于 `_tonewise._tcp` 局域网同步发现、文件分发与可选联网元数据查询 |

---

## 从源码构建（Windows 11）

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

`:musikr` 会自动通过 CMake 编译四架构 TagLib；Media3 FFmpeg 解码器静态库需在 MSYS2 UCRT64 终端执行一次编译：

```bash
pacman -Syu
pacman -S --needed base-devel diffutils nasm perl mingw-w64-ucrt-x86_64-gcc

module="$(cygpath -u "$PWD/android/media/libraries/decoder_ffmpeg/src/main")"
sdk="$(cygpath -u "${ANDROID_HOME:-$LOCALAPPDATA/Android/Sdk}")"
ndk="$sdk/ndk/28.2.13676358"
bash "$module/jni/build_ffmpeg.sh" "$module" "$ndk" windows-x86_64 21 flac alac
```

### 3. 构建与测试 Android 端

```powershell
Set-Location android
.\gradlew.bat :musikr:testDebugUnitTest :app:testDebugUnitTest :app:assembleDebug

# 使用独立发布密钥签名（未配置环境变量时将在 -PrequireReleaseSigning 下快速失败）
.\gradlew.bat :app:assembleRelease -PrequireReleaseSigning

# 本地冒烟验证（使用调试密钥签名）
.\gradlew.bat :app:assembleRelease -PuseDebugSigning
```

### 4. 安装至 Android 真机

```powershell
adb devices
Set-Location android
.\gradlew.bat installDebug
# 或直接覆盖安装 Release APK：
adb install -r ..\releases\tonewise-android-release.apk
```

### 5. 构建与测试 Rust 内核及 Windows 桌面端

```powershell
cargo test --manifest-path core\Cargo.toml --workspace
cargo build --manifest-path core\Cargo.toml --release -p tonewise-ffi -p tonewise-cli
dotnet build desktop\Tonewise.sln -c Release -p:Platform=x64
dotnet test desktop\Tonewise.sln -p:Platform=x64
```

---

## 致谢与开源协议

Tonewise Android 端基于优秀的开源本地播放器 [Auxio](https://github.com/OxygenCobalt/Auxio) 深度演进，并得益于 [Media3 ExoPlayer](https://developer.android.com/guide/topics/media/exoplayer)、TagLib、`lofty` 与 `symphonia` 等开源基础设施。

[![GNU GPLv3 Image](https://www.gnu.org/graphics/gplv3-127x51.png)](https://www.gnu.org/licenses/gpl-3.0.en.html)

本项目基于 [GNU General Public License v3.0 or later](https://www.gnu.org/licenses/gpl-3.0.en.html) 开源发布，你可以自由地使用、研究、分享与改进本软件。
