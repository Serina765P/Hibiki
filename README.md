# LAN-Speaker

**把 Windows 11 电脑的声音，通过局域网实时投送到 Android 设备的扬声器。**

LAN-Speaker 由一个 Windows 11 发送端（`pc-sender`，.NET 8 + WPF）和一个 Android 接收端（`android-receiver`，Kotlin + Material 3）组成，二者通过仓库内冻结的 **LAN-Speaker Protocol v1**（[docs/protocol.md](docs/protocol.md)）通信。电脑上正在播放的声音（浏览器、音乐播放器、视频、游戏……的共享模式系统混音）会从 Android 设备的扬声器播放出来，无需在 Android 上安装同样的应用。

- **发送端（PC）**：用 WASAPI Loopback 捕获 Windows 播放设备的声音，重采样为 48 kHz 立体声，按所选模式切成 UDP 音频包发往 Android。
- **接收端（Android）**：自动应答发现请求、接受控制连接、把 UDP 音频包送入 Jitter Buffer，再用 `AudioTrack` 播放；音乐模式支持 NACK 丢包重传。
- **三种模式**：低延迟（5 ms 分包）、均衡（10 ms 分包）、音乐（20 ms 分包、Float32、带重传），可在通话/播放过程中从任意一端热切换。
- **零本地构建门槛**：推送到 GitHub 后由 GitHub Actions 自动产出 `LAN-Speaker.exe` 与 `app-debug.apk`，直接下载安装即可。

> **安全边界（请先阅读）**：协议面向**受信任的局域网**，没有认证、加密或完整性保护。不要在公共 Wi-Fi、访客网络或不可信网络中使用。详见[安全与已知限制](#18-安全与已知限制)。

---

## 目录

- [1 项目简介](#1-项目简介)
- [2 架构与数据流](#2-架构与数据流)
- [3 功能特性](#3-功能特性)
- [4 三种模式对比](#4-三种模式对比)
- [5 端口与网络](#5-端口与网络)
- [6 系统要求](#6-系统要求)
- [7 快速开始](#7-快速开始)
- [8 Windows 端使用](#8-windows-端使用)
- [9 Android 端使用](#9-android-端使用)
- [10 连接步骤与模式选择](#10-连接步骤与模式选择)
- [11 诊断与指标解读](#11-诊断与指标解读)
- [12 协议摘要](#12-协议摘要)
- [13 项目结构](#13-项目结构)
- [14 CI 构建说明](#14-ci-构建说明)
- [15 本地开发与测试](#15-本地开发与测试)
- [16 测试覆盖](#16-测试覆盖)
- [17 故障排查](#17-故障排查)
- [18 安全与已知限制](#18-安全与已知限制)
- [19 参考文档](#19-参考文档)

---

## 1 项目简介

LAN-Speaker 是一个“局域网无线扬声器”方案：让 Windows 电脑的声音从手边的 Android 手机或平板播放出来。

它解决的是这类日常问题：

- 电脑没有外接音箱/耳机，或电脑的扬声器音质/音量不理想，手边却有闲置的手机、平板；
- 想把电脑上的视频、音乐、游戏声音投到房间另一头的 Android 设备上；
- 不想在 Android 上重复登录/安装播放器，只想让电脑“正在播放的声音”从另一台设备出来。

仓库包含以下内容：

| 目录 / 文件 | 说明 |
|---|---|
| `pc-sender/` | Windows 11 发送端（C# / .NET 8 / WPF，含 xUnit 测试） |
| `android-receiver/` | Android 接收端（Kotlin / XML ViewBinding / Material 3，含纯 JVM 单元测试） |
| `docs/protocol.md` | **冻结的协议规范 v1**，两端实现的唯一权威来源 |
| `docs/test-vectors.json` | 跨语言黄金测试向量（C# 与 Kotlin 测试共同加载） |
| `tools/generate_test_vectors.py` | 生成 `docs/test-vectors.json` 的脚本 |
| `scripts/allow-firewall.ps1` | Windows 防火墙一键放行/移除脚本（管理员自提升、可重复运行） |
| `.github/workflows/build-pc.yml` | 构建并发布 Windows 单文件 exe 的 CI 工作流 |
| `.github/workflows/build-android.yml` | 运行单元测试并构建 Debug APK 的 CI 工作流 |

**设计原则**：协议先行、两端独立实现、黄金向量交叉验证；CI 是标准构建环境；发送端只做“捕获与发送”，接收端只做“接收、缓冲与播放”，职责边界清晰。

---

## 2 架构与数据流

```
┌──────────────────────────── Windows 11 PC（pc-sender）────────────────────────────┐
│  WPF 主窗口 / 托盘图标                                                             │
│    ├─ 连接横幅、接收设备列表（或手动输入 IP）、播放模式、音量/静音、独立调试面板   │
│    └─ 会话状态机：空闲 → 连接中 → 握手中 → 已连接 → 切换模式中 → 断开/错误         │
│                                                                                    │
│  系统正在播放的声音（WASAPI Loopback 捕获）                                        │
│    └─ 重采样/格式转换为 48 kHz / 2 声道                                            │
│         └─ Packetizer（low/balanced → PCM16BE；music → Float32BE）                 │
│              ├─ 按模式节奏连续发送 + 静音保活包（FLAG_SILENCE）                    │
│              ├─ 600 ms 重传环形缓冲（仅 music 模式）                               │
│              └─ UDP 47822 ───────────────────────► Android IP:47822                │
│                   ◄──────────── UDP 临时源端口 ◄──── LSNK NACK（仅 music 模式）     │
│  TCP 47821（NDJSON：hello / helloAck / heartbeat / setMode / modeChanged /          │
│              stats / bye / error）                                                  │
│  UDP 47820（每 2 s 广播 discover，接收单播 announce）                               │
└────────────────────────────────────────────────────────────────────────────────────┘
                                       │
                            同一局域网（Wi-Fi / 有线）
                                       │
┌──────────────────────────── Android 设备（android-receiver）──────────────────────┐
│  前台服务（mediaPlayback）+ 通知栏操作 + WakeLock / WifiLock / MulticastLock       │
│    ├─ UDP 47820：监听 discover，向请求源单播 announce（listening / streaming）      │
│    ├─ TCP 47821：接受 hello → 回 helloAck；心跳、模式切换、统计；一次只服务一个 PC  │
│    ├─ UDP 47822：校验来源 IP / sessionId / 模式参数 → Jitter Buffer               │
│    │      └─ 预缓冲 → 按序消费 → 缺失隐藏 / 溢出裁剪 / 重缓冲 → AudioTrack        │
│    │      └─ music 模式：发现序列空洞 → 发送 NACK(LSNK) 到 PC 音频源端口            │
│    └─ 界面：服务开关、设备名/IP/端口、当前模式、实时诊断统计                       │
└────────────────────────────────────────────────────────────────────────────────────┘
```

**一次完整会话的流程：**

1. 在 Android 上启动接收服务：监听 UDP 47820、TCP 47821、UDP 47822，状态为 `listening`，并在通知栏显示前台服务通知。
2. PC 发送端每 2 s 向 `255.255.255.255:47820` 及各活动网卡的定向广播地址发送 `discover`；Android 立即向请求来源 IP:端口单播一次 `announce`。PC 以 `deviceId` 去重、7 s 未更新视为离线。发现失败时仍可手动输入 Android 的 IP 直连。
3. PC 点击连接：建立 TCP 47821 连接（超时 3 s），发送 `hello`（携带新的 `sessionId` 与期望模式）；Android 校验后回 `helloAck`（模式、格式、音频端口），状态变为 `streaming`；若已有会话则回 `error`（`code:"busy"`）并关闭。
4. PC 从 `sequence = 0` 开始，按当前模式的分包时长持续向 `AndroidIP:47822` 发送音频包；即使系统没有声音，也按节奏发送全零的静音保活包。音乐模式下 PC 额外保留最近 600 ms 的已发主包用于重传。
5. 控制通道双向每 1 s 发送 `heartbeat`；Android 每 500 ms 上报 `stats`；任一方 5 s 内没有收到合法控制消息即判定断线并清理会话。
6. 模式切换：任意一端发送 `setMode`，对端应用新状态后回 `modeChanged`；成功后两端 `sequence` 归零、统计计数清零、接收缓冲清空；2 s 内未收到匹配应答则发送 `bye` 并断开。
7. 结束会话：用户断开/停止服务 → 尽力发送 `bye` → 释放套接字与播放器 → Android 回到 `listening`，PC 回到空闲状态。

更精确的字段、偏移、状态机与超时规则以 [docs/protocol.md](docs/protocol.md) 为准。

---

## 3 功能特性

### Windows 发送端（pc-sender）

- **面向日常使用的简体中文界面**：WPF 主窗口采用 Windows 11 风格浅色界面（[WPF-UI](https://github.com/lepoco/wpfui) 4.3.0，MIT；原 LakeUI 仅面向 WinForms，无法直接用于本 WPF 工程），默认简体中文；主界面只保留连接横幅、接收设备、播放模式与声音控制，实时指标与底层日志收进独立的「调试面板」（标题栏按钮或 F12）。
- **捕获系统声音**：通过 NAudio 的 WASAPI Loopback 捕获所选播放设备（默认选中 Windows 默认播放设备）的共享模式混音；支持常见混音格式（IEEE float 32/64 位、PCM 8/16/24/32 位），自动转换为 48 kHz 立体声（非 48 kHz 时用 WDL 重采样；单声道复制为双声道，多声道取前两声道）。
- **三种发送模式**：界面显示为「低延迟」/「均衡」/「音乐」。未连接时选择的是“下次连接的首选模式”；已连接时点击会向 Android 发起 `setMode` 热切换（等待对端确认，期间界面提示“正在切换到…”并暂时禁用模式按钮）。
- **设备发现与手动连接**：启动后每 2 s 广播 `discover`，在「接收设备」列表展示设备名、IP 与「可用」/「占用中」状态；也可手动输入 IPv4 地址或主机名（DNS 解析）后点击「连接设备」或按 Enter；双击列表中的设备可直接连接。
- **可靠会话控制**：TCP NDJSON 握手、1 s 心跳、3 s 连接/握手超时、5 s 空闲超时、2 s 模式切换超时与 `bye` 优雅断开；主窗口底部状态栏显示中文状态或错误概述，详细原因与底层日志在调试面板中。
- **音乐模式重传**：保留最近 600 ms 主音频包环形缓冲，响应 Android 的 NACK 并重传；调试面板的「发送端本地」区域单独显示收到的 NACK 报文数与实际重传包数。
- **静音保活**：没有音频输出、系统静音、「静音」打开或增益为 0 时，仍按节奏发送全零静音包（`SILENCE` 标志），避免接收端欠载与恢复播放时爆音。
- **独立调试面板**：显示发送码率、当前模式、接收端上报的缓冲/延迟/抖动/丢包/恢复/NACK/欠载，以及发送端本地包数、负载、NACK、重传、静音包计数和最近 400 条运行日志（可清空）。
- **桌面集成**：中文托盘菜单「显示 LAN-Speaker」/「退出」（双击恢复窗口）；关闭窗口隐藏到托盘并继续发送；「退出」会先优雅断开连接再退出。
- **单文件分发**：CI 发布 win-x64 自包含（self-contained）单文件 `LAN-Speaker.exe`，目标机器无需安装 .NET 运行时。

### Android 接收端（android-receiver）

- **前台服务与保活**：`ReceiverService` 以 `mediaPlayback` 类型前台服务运行（Android 14 声明 `FOREGROUND_SERVICE_MEDIA_PLAYBACK` 并调用带类型的 `startForeground`）；`START_STICKY` 且 `stopWithTask="false"`；监听期间持有 MulticastLock，会话期间持有 PARTIAL_WAKE_LOCK 与 WifiLock（API 29+ 使用 `WIFI_MODE_FULL_LOW_LATENCY`）。
- **熄屏自动大缓冲**：Android 只在“前台 + 亮屏”时生效 `WIFI_MODE_FULL_LOW_LATENCY`（AOSP `WifiLockManager` 限制；Android 14+ 的 `WIFI_MODE_FULL_HIGH_PERF` 也只是被映射成同一个低延迟锁）。锁屏后 Wi-Fi 省电会带来约 100–250 ms 的周期性停顿，均衡模式的 80 ms 缓冲无法完全吸收。应用默认在接收 `ACTION_SCREEN_OFF` 后自动向 PC 请求热切到 320 ms 大缓冲的音乐模式，亮屏后再切回原模式（界面「熄屏自动切换音乐模式」可关闭）；实测 ColorOS 17 锁屏 60 s：均衡模式 8 次欠载 → 自动切到音乐模式后 0 次欠载、0 丢包。
- **自动发现应答**：UDP 47820 监听 `discover`，向请求来源单播 `announce`（`listening` / `streaming`）。
- **控制通道**：TCP 47821 单会话服务端，校验 `hello`、处理心跳、每 500 ms 上报 `stats`、支持双端模式切换与 `bye`；已有会话时新连接收到 `busy`。
- **音频接收与校验**：UDP 47822 只接受来源 IP 等于控制对端、且 `sessionId`/模式/格式/帧数/负载长度/数据报长度全部匹配的包；首个合法音频包记录 PC 音频源端点用于 NACK。
- **三模式 Jitter Buffer**：预缓冲、按序消费、乱序重排、缺失隐藏、溢出裁剪、重缓冲；音乐模式带 NACK 重传恢复。
- **AudioTrack 播放**：48 kHz 立体声；`low`/`balanced` 使用 `ENCODING_PCM_16BIT`，`music` 使用 `ENCODING_PCM_FLOAT`；`low` 请求 `PERFORMANCE_MODE_LOW_LATENCY`；内部缓冲约 4 个包；大端负载在写入前转换为本机字节序；支持 0–100% 本机音量。
- **双端模式切换**：界面模式按钮在“监听中”修改下次会话模式，在“已连接”时向 PC 发起 `setMode` 热切换；同时响应 PC 发起的切换。
- **诊断界面**：显示本机局域网 IP、固定端口、状态徽标、播放状态、已连接电脑、估算延迟、缓冲水位、到达抖动、已接收包、丢包数、重传恢复、NACK 请求、欠载次数；服务错误以中文显示在界面上。
- **通知栏**：显示连接状态、当前模式、播放/缓冲提示与错误摘要；提供“断开连接”（结束会话、保持监听）与“停止监听”（停止服务）两个操作；Android 13+ 未授予通知权限时服务仍可工作，但通知栏不显示。
- **纯 JVM 单元测试**：协议向量与 Jitter Buffer 行为测试不依赖设备或模拟器，可直接在 CI 运行。

---

## 4 三种模式对比

所有模式固定 **48000 Hz、2 声道（立体声）**；PCM 采样与所有多字节整数在 UDP 音频/NACK 中一律使用 **大端（Big-Endian）**。

| 模式 | JSON / 头 ID | 负载格式 | 分包时长 | 每包帧数 / 负载字节 | 包率 / 负载码率 | 初始缓冲 | 目标范围 | 最大缓冲（溢出阈值） | NACK 重传 | 典型用途 |
|---|---|---:|---:|---:|---:|---:|---:|---:|---|---|
| 低延迟 | `low` / 0 | PCM16BE（`pcm16`，格式 1） | 5 ms | 240 帧 / 960 B | 200 包/秒 / 1.536 Mbps | 20 ms | 15–25 ms | 40 ms | 否 | 游戏、视频、实时监听 |
| 均衡 | `balanced` / 1 | PCM16BE（`pcm16`，格式 1） | 10 ms | 480 帧 / 1920 B | 100 包/秒 / 1.536 Mbps | 60 ms | 50–80 ms | 120 ms | 否 | 日常听歌、看视频（推荐默认） |
| 音乐 | `music` / 2 | Float32BE（`float32`，格式 2） | 20 ms | 960 帧 / 7680 B | 50 包/秒 / 3.072 Mbps | 320 ms | 300–400 ms | 600 ms | 是 | 音乐欣赏、Wi-Fi 存在丢包时更稳 |

- 完整 UDP 音频包长度 = `28 + 负载字节`：低延迟 **988 B**、均衡 **1948 B**、音乐 **7708 B**。音乐模式 20 ms 包较大，可能触发 IP 分片，这是无压缩 PCM over UDP 的预期行为。
- **延迟说明**：上表“初始缓冲”是接收端 Jitter Buffer 的预缓冲时长；端到端延迟还包括 PC 捕获/重采样、Wi-Fi 传输、`AudioTrack` 输出延迟与设备本身延迟。协议中的 `latencyMs` 是**接收端排队延迟估算**（`bufferMs` + `AudioTrack.getLatency()`），不是经时钟同步的网络单向延迟，详见 [§11 诊断与指标解读](#11-诊断与指标解读)。
- **模式切换是热切换**：任一端发起，对端确认后生效；切换期间短暂停发/清空缓冲，`sequence` 从 0 重新开始，统计计数清零，会话与 TCP 连接保持。切换失败或 2 s 超时会断开连接（`bye` 或超时处理），需要重新连接。
- 低延迟模式不发送 NACK，对 Wi-Fi 抖动更敏感（缓冲只有 20 ms 左右）；音乐模式缓冲最深、带 NACK 重传，抗丢包能力最好，但延迟最高。

**怎么选？**

- 看视频/打游戏/需要口型同步 → **低延迟**（`low`）。
- 日常听歌、看剧、不确定网络质量 → **均衡**（`balanced`），通常是最佳折中。
- 音乐欣赏、Wi-Fi 偶发丢包、可以接受约 300 ms 以上延迟 → **音乐**（`music`）。
- 切换后如果听到断续，先看[诊断指标](#11-诊断与指标解读)判断是缓冲欠载（`underruns`）、丢包（`packetsLost` / `packetsRecovered`）还是 Wi-Fi 抖动（`jitterMs`）。

---

## 5 端口与网络

| 用途 | 传输 / 端口 | 谁监听 | 流量方向 | 说明 |
|---|---|---|---|---|
| 设备发现 | UDP **47820** | Android | PC 广播 → Android；Android 单播 → PC 临时源端口 | JSON `discover` / `announce`；PC 每 2 s 广播一次；7 s 未刷新视为离线；单数据报 ≤ 1200 字节 |
| 控制通道 | TCP **47821** | Android | 双向（PC 主动连接） | UTF-8、紧凑单行 JSON、`\n` 分隔（NDJSON）；单行 ≤ 4096 字节；握手 3 s；心跳 1 s；空闲超时 5 s；`stats` 500 ms；模式切换 2 s |
| 音频通道 | UDP **47822** | Android | PC → Android（单向） | `LSPK` 二进制包，28 字节大端头；PC 从临时 UDP 端口发送 |
| NACK 重传 | UDP 47822 → PC 音频源端口 | PC（临时端口） | Android → PC | 仅音乐模式；`LSNK`，16 字节头 + 4 × 序列号；PC 用同一音频 UDP 套接字接收并回发重传包 |

**网络要求：**

- PC 与 Android 必须在**同一局域网/同一子网**（例如都连同一个路由器的 Wi-Fi，或 PC 有线 + Android Wi-Fi 同一路由器）。
- 路由器/AP 不得开启 **AP 隔离 / 客户端隔离**；访客网络（Guest Wi-Fi）通常默认隔离，请使用主网络。
- 建议 PC 使用有线或 5 GHz Wi-Fi；避免在 PC 或 Android 上开启 VPN（VPN 可能改变路由或阻止局域网广播/直连）。
- Windows 的网络配置文件应为 **专用（Private）** 或 **域（Domain）**；家庭网络若被 Windows 识别为“公用（Public）”，请改为“专用网络”，或运行防火墙脚本时显式指定 `-Profile`（见 [§8.2](#82-放行-windows-防火墙)）。
- Android 侧不需要（也没有）Windows 防火墙配置；只需要允许应用安装、通知与后台运行（见 [§9](#9-android-端使用)）。

**为什么既需要端口规则又需要程序规则？**

- 固定端口规则（TCP 47821、UDP 47820/47822）覆盖控制通道、发现与音频的固定端口流量；
- 但 PC 的音频 UDP 套接字和发现请求套接字在协议中绑定的是**临时端口**：Android 的 `announce` 与音乐模式的 NACK 都会回传到 PC 的临时端口。按**程序**（`LAN-Speaker.exe`）放行入站/出站，才能稳定覆盖这些回传流量。`scripts/allow-firewall.ps1` 会同时创建两类规则。

---

## 6 系统要求

| 项目 | 要求 |
|---|---|
| 发送端系统 | Windows 11 64 位（x64）；需要可用的音频播放设备（或已连接耳机/音箱/HDMI/虚拟声卡等） |
| 发送端运行时 | 直接运行发布产物时**无需安装 .NET**（自包含单文件 exe）；本地开发/测试需 .NET 8 SDK |
| 接收端系统 | Android 8.0（API 26）及以上；建议 Android 13/14 设备（注意通知与前台服务权限） |
| 接收端硬件 | 任意带扬声器/耳机孔的 Android 手机或平板；无需 root |
| 网络 | PC 与 Android 在同一可信局域网/子网；无 AP 隔离；建议 5 GHz Wi-Fi 或 PC 有线 |
| 防火墙 | Windows 需放行 LAN-Speaker（运行一次 `scripts/allow-firewall.ps1`，需要管理员权限） |
| 云构建 | 一个 GitHub 账号（用于触发 GitHub Actions 并下载构建产物）；无需配置任何 Secrets |
| 本地 Android 构建（可选） | JDK 17、Android SDK（Platform 34、Build-Tools）、Gradle 8.9（仓库**不包含** Gradle Wrapper） |
| 本地 PC 构建（可选） | .NET 8 SDK（Windows 10/11）；xUnit 测试无需额外组件 |

> 发送端程序本身**不需要**管理员权限（`asInvoker`）；只有配置防火墙脚本或查看/修改系统防火墙规则时才需要管理员权限。Android 端只需常规应用权限与“安装未知应用”授权。

---

## 7 快速开始

推荐流程只需三步：**推送到 GitHub → 下载 Actions 产物 → 安装到两端**。不需要在本地安装 .NET 或 Android SDK。

### 7.1 把仓库推送到 GitHub

1. 在 GitHub 上新建一个**空仓库**（不要勾选 “Add a README file / .gitignore / license”，避免首次推送冲突）。记下仓库地址，例如 `https://github.com/<你的账号>/<仓库名>.git`。
2. 在仓库根目录（本目录）打开终端（PowerShell / Git Bash 均可），执行：

   ```powershell
   git init
   git add .
   git commit -m "Initial commit: LAN-Speaker"
   git branch -M main
   git remote add origin https://github.com/<你的账号>/<仓库名>.git
   git push -u origin main
   ```

   - 若仓库已经初始化过（本目录已有 `.git`），`git init` 可安全重复执行。
   - 若之前已添加过 `origin`，把 `git remote add origin ...` 换成 `git remote set-url origin https://github.com/<你的账号>/<仓库名>.git`。
   - GitHub 已不支持用账号密码直接推送 HTTPS：请使用 Git Credential Manager 弹出的浏览器登录、Personal Access Token，或改用 SSH 地址 `git@github.com:<你的账号>/<仓库名>.git`。
   - 若提示未配置身份，先执行一次 `git config user.name "你的名字"` 与 `git config user.email "you@example.com"`。
3. 推送完成后，GitHub 会自动运行两个工作流（任意分支的 `push` 都会触发）：

   | 工作流文件 | Actions 中显示的名称 | 产物 |
   |---|---|---|
   | `.github/workflows/build-pc.yml` | **Build PC Sender** | `LAN-Speaker-win-x64`（含 `LAN-Speaker.exe`） |
   | `.github/workflows/build-android.yml` | **Build Android Receiver** | `LAN-Speaker-android-debug`（含 `app-debug.apk`） |

   也可以随时手动触发：打开仓库的 **Actions** 标签页 → 选择对应工作流 → **Run workflow** → 选择分支 → 运行（对应 `workflow_dispatch`）。

> **关于私有仓库**：私有仓库同样可以使用 GitHub Actions 与下载产物（受账号的 Actions 分钟数限制）。如果 Actions 没有自动运行，请检查仓库 **Settings → Actions → General** 是否允许 Actions，以及工作流文件是否已推送到默认分支。

### 7.2 下载构建产物

1. 打开仓库的 **Actions** 标签页，选择 **Build PC Sender** 或 **Build Android Receiver**，点开最近一次成功的运行（绿色对勾）。
2. 在运行详情页底部找到 **Artifacts** 区域，点击下载：
   - **Windows 发送端**：`LAN-Speaker-win-x64` → 解压得到 `LAN-Speaker.exe`
   - **Android 接收端**：`LAN-Speaker-android-debug` → 解压得到 `app-debug.apk`
   - 若 Android 单元测试失败，还会额外上传 `LAN-Speaker-android-test-reports`（测试报告，便于排查失败原因；正常成功时不会出现）
3. **重要：GitHub 下载的 Artifact 是 `.zip` 压缩包，不是直接的 exe/apk。** 请先解压；若压缩包里有一层子目录，进入该目录即可看到 `LAN-Speaker.exe` 或 `app-debug.apk`。
4. 产物保留期：exe 与 apk 为 **14 天**，测试报告为 **7 天**。过期后重新运行工作流（或重新 push）即可再次生成。

### 7.3 产物说明

- `LAN-Speaker.exe`：Windows x64 **自包含单文件**发布（`--self-contained true` + `PublishSingleFile`），直接双击运行，无需安装 .NET 运行时；不需要安装程序。
- `app-debug.apk`：Android **Debug** 签名 APK，可直接安装到设备（需允许“安装未知应用”）；不是应用商店发布包，不提供自动更新。
- 两个工作流都先跑单元测试：**测试失败时不会上传对应产物**，请先在 Actions 日志中修复失败测试。

---

## 8 Windows 端使用

### 8.1 下载与首次运行

1. 从 Actions 下载 `LAN-Speaker-win-x64` 的 zip 并解压，得到 `LAN-Speaker.exe`（建议放到固定目录，例如 `D:\Tools\LAN-Speaker\LAN-Speaker.exe`，不要留在“下载”临时目录）。
2. 若首次双击被 **SmartScreen** 拦截：点击“更多信息” → “仍要运行”。
3. 若文件是从浏览器/聊天工具下载的，可能带有“来自其他计算机”的锁定标记；可右键文件 → 属性 → 勾选“解除锁定” → 确定，或在 PowerShell 中执行：

   ```powershell
   Unblock-File -LiteralPath .\LAN-Speaker.exe
   ```

4. `LAN-Speaker.exe` 本身**不需要管理员权限**运行；如果系统提示“需要管理员权限”，通常是你点击了防火墙脚本或保留了旧快捷方式，请检查运行对象。

### 8.2 放行 Windows 防火墙

首次使用前，推荐先运行仓库中的一键脚本，避免 Windows Defender 防火墙拦截发现回包、TCP 控制连接或音乐模式的 NACK 重传。

**适用脚本**：[scripts/allow-firewall.ps1](scripts/allow-firewall.ps1)（位于仓库 `scripts/` 目录；如果你只下载了 exe 产物，需要另外获取仓库中的该脚本，或手动在“Windows 安全中心 → 防火墙和网络保护 → 允许应用通过防火墙”中放行 `LAN-Speaker.exe` 并允许专用网络）。

在仓库根目录打开 PowerShell，执行：

```powershell
powershell -ExecutionPolicy Bypass -File .\scripts\allow-firewall.ps1
```

- 脚本会检查管理员权限；若当前不是管理员，会弹出 UAC 提示并自动以管理员身份重新运行（在管理员窗口中显示结果，结束后按回车关闭窗口）。
- 也可以先以管理员身份打开 PowerShell，`cd` 到仓库目录后直接运行 `.\scripts\allow-firewall.ps1`。
- 若执行策略导致脚本被拦截，请保留上面的 `-ExecutionPolicy Bypass` 参数。

**脚本会做什么（幂等、可重复运行）：**

1. 删除并重新创建由本脚本管理的同名规则（分组 `LAN-Speaker`），因此可安全重复运行；不会改动其他任何防火墙规则，也不会关闭防火墙。
2. 创建 **6 条固定端口规则**（适用网络配置文件默认 `Private, Domain`）：
   - 入站：`LAN-Speaker - TCP 47821 Inbound`、`LAN-Speaker - UDP 47820 Inbound`、`LAN-Speaker - UDP 47822 Inbound`
   - 出站：`LAN-Speaker - TCP 47821 Outbound`、`LAN-Speaker - UDP 47820 Outbound`、`LAN-Speaker - UDP 47822 Outbound`（出站按远程端口匹配）
3. 自动查找 `LAN-Speaker.exe`（`-ExePath` 优先；否则在脚本目录、仓库根目录、`pc-sender/publish/win-x64`、`pc-sender` 常见构建输出目录、当前目录、用户“下载”目录（最多 3 层子目录）与桌面中查找最近修改的一个），找到后创建 **2 条程序规则**：
   - `LAN-Speaker - Program Inbound (LAN-Speaker.exe)`
   - `LAN-Speaker - Program Outbound (LAN-Speaker.exe)`
   - 这两条规则放行 `LAN-Speaker.exe` 的全部协议流量，用于覆盖发现应答、音乐模式 NACK 回传所使用的**临时 UDP 端口**。
4. 以中文汇总创建/删除结果。若未找到 `LAN-Speaker.exe`，只创建 6 条端口规则并提示如何用 `-ExePath` 重新运行。

**常用参数：**

| 参数 | 说明 | 示例 |
|---|---|---|
| `-Profile` | 规则适用的网络配置文件：`Private`、`Domain`、`Public`、`Any`（可逗号分隔多个，不区分大小写）；默认 `Private, Domain` | `-Profile Private,Public`、`-Profile Any` |
| `-ExePath` | 显式指定 `LAN-Speaker.exe` 的完整路径；省略时自动查找 | `-ExePath "D:\Tools\LAN-Speaker\LAN-Speaker.exe"` |
| `-Remove` | 删除本脚本创建的全部规则（端口 + 程序），不创建新规则 | `-Remove` |

示例：

```powershell
# 默认：Private + Domain 配置文件，自动查找 LAN-Speaker.exe
powershell -ExecutionPolicy Bypass -File .\scripts\allow-firewall.ps1

# 显式指定 exe 路径（例如 exe 放在 D:\Tools\LAN-Speaker\）
powershell -ExecutionPolicy Bypass -File .\scripts\allow-firewall.ps1 -ExePath "D:\Tools\LAN-Speaker\LAN-Speaker.exe"

# 你的 Windows 网络被识别为“公用”：显式放行 Private + Public（仅在可信网络使用！）
powershell -ExecutionPolicy Bypass -File .\scripts\allow-firewall.ps1 -Profile Private,Public

# 删除本脚本创建的全部规则
powershell -ExecutionPolicy Bypass -File .\scripts\allow-firewall.ps1 -Remove
```

**注意事项：**

- 脚本默认只对 **专用/域** 网络生效。Windows 11 新网络有时默认是“公用网络”：请到“设置 → 网络和 Internet → Wi-Fi/以太网 → 属性”把网络配置文件改为“专用网络”，或使用 `-Profile Private,Public`（会同时放宽公用网络下的规则，请确认当前网络可信）。
- 如果之后移动了 `LAN-Speaker.exe`，请重新运行脚本更新程序规则（或先 `-Remove` 再用新的 `-ExePath` 运行）。
- 检查已创建的规则：`Get-NetFirewallRule -Group 'LAN-Speaker' | Format-Table DisplayName,Enabled,Direction,Profile`；或打开 `wf.msc`（高级安全 Windows Defender 防火墙）查看分组 `LAN-Speaker`。
- 如果防火墙策略由公司/域组策略或第三方安全软件接管，本地规则可能不生效，需要联系管理员放行对应程序与端口。
- **首次运行时 Windows 也可能弹出“Windows 安全中心警报”**：如果你暂时没运行脚本，至少勾选“专用网络”并允许访问；但音乐模式 NACK 回传仍建议运行脚本创建程序规则。

### 8.3 界面与操作

主窗口为 Windows 11 风格浅色界面（WPF-UI 4.3.0），默认简体中文；标题栏左侧为应用图标与 **LAN-Speaker**，右侧是「调试面板」按钮和窗口控制按钮。内容区由顶部连接横幅、左侧「接收设备」、右侧「播放模式」与「声音」、底部状态栏组成；窗口较矮时右侧模式/声音区域可纵向滚动。实时遥测和事件日志已移到独立的调试面板，主窗口不再展示调试信息。

**顶部连接横幅**

- 左侧状态胶囊随会话阶段显示「未连接」「正在连接」「正在握手」「已连接」「正在切换」「连接异常」；大标题和副标题同步提示当前动作或已连接的接收端名称、IP 与模式。
- 右侧主按钮：未连接时为「连接设备」（需先选中接收设备或输入地址）；只要连接尝试已经开始（包括会话阶段尚未切换前的地址解析和捕获启动），均立即显示为「取消连接」；已连接或正在切换时为「断开连接」。取消/断开进行中按钮会禁用并显示「正在取消…」/「正在断开…」。
- 点击「连接设备」会解析目标、启动所选播放设备的回环捕获，再进行 TCP 连接与握手；点击「取消连接」或「断开连接」会优雅结束会话。

**接收设备**

- 列出已发现的 Android 接收端：设备名、IP 与「可用」（可连接）或「占用中」（已有发送端）徽标；标题右侧显示发现数量。
- **单击**设备行会将其 IP 填入下方输入框；**双击**设备行会立即发起连接。连接期间（连接中/握手中/已连接/切换中）设备列表与输入框被锁定。
- 没有发现设备时显示“正在搜索同一局域网内的接收端…”，并提示确认手机与电脑连接同一个 Wi-Fi、且已开启接收端；自动发现不可用时显示“自动发现不可用”，此时可在下方输入框手动填写 IP 地址或主机名（IPv4 或主机名均可，按 Enter 或点击「连接设备」发起连接）。
- 找不到设备时，卡片底部会提示检查同一 Wi-Fi 与接收端状态。

**播放模式**

- 三张模式卡片：低延迟（游戏、视频，约 20 ms 缓冲）、均衡（日常使用，约 60 ms 缓冲，带「推荐」标记）、音乐（音乐欣赏，约 320 ms 缓冲）。卡片只保留用途与缓冲提示，分包时长、PCM16/Float32 与码率等参数在调试面板中查看。
- 未连接时右上角提示“连接后将使用此模式”，选择作为下次连接的首选模式；已连接时提示“当前：<模式>模式 · 可随时切换”，点击会热切换当前会话；切换期间提示“正在切换到<模式>…”，模式按钮暂时禁用。连接中/握手中不可更改模式。

**声音**

- “播放设备”下拉框列出当前活动的 WASAPI 播放设备（默认选中 Windows 默认播放设备，并标注“（系统默认）”）；右侧刷新按钮重新枚举设备（活动会话期间不可用）；连接中切换设备会重启捕获。
- 捕获状态行：未连接时显示“未开始捕获，连接后自动启动”；连接后显示“正在捕获：<设备名>”；捕获失败/中断时显示“无法捕获电脑声音，请检查播放设备”（此时仍发送静音保活包）；音频设备枚举失败时显示“无法读取播放设备”。底层错误原文保存在调试面板与提示中。
- 「音量增益」滑块范围 0–200%（默认 100%）；「静音」开关打开时发送零 PCM 并带 `SILENCE` 标志。0% 与静音都会发送静音保活包，取消后立即恢复。

**底部状态栏**

- 左侧显示当前阶段的中文状态提示或错误概述；右侧提示“关闭窗口后会在后台继续发送”。出现连接/操作异常时，主界面只给出一句中文概述，完整原因保存在调试面板的运行日志与「当前状态」中。

**调试面板（可选）**

- 点击标题栏「调试面板」按钮或按 **F12** 打开；独立窗口、每 150 ms 刷新，关闭主窗口时会一并关闭。标题下方显示中文阶段概述（异常时悬停可查看底层原文），同时列出：
  - **顶部指标**：发送码率、当前模式、接收端缓冲、接收端延迟、播放状态（播放中/预缓冲/—）。
  - **接收端上报**：已接收数据包、丢失数据包、重传恢复、NACK 请求、欠载次数、到达抖动，以及数据新鲜度与模式是否匹配（无数据时显示“尚无数据”）。
  - **发送端本地**：已发送数据包、已发送负载、收到 NACK、实际重传、静音保活包，以及当前本地发送状态（未连接时显示“等待开始会话”）。
  - **运行日志**：带时间戳、级别着色的最近 400 条底层事件（英文原文），覆盖发现、设备选择、连接/握手、模式切换、捕获异常、NACK/断开等；点击「清空」清空当前收集的日志。

### 8.4 托盘与退出

- 点击窗口关闭按钮（X）**不会退出**：窗口（以及已打开的调试面板）隐藏/关闭并从任务栏移除，正在进行的发送/捕获继续在后台运行；首次隐藏时托盘气泡提示“LAN-Speaker 仍在运行”（“声音发送会在后台继续。双击托盘图标可重新打开窗口。”）。
- 托盘图标：双击或右键菜单「显示 LAN-Speaker」恢复窗口；右键「退出」才会真正退出。
- 选择「退出」时，若当前已连接，会先发送 `bye`（`reason: "shutdown"`）、停止捕获并释放会话，然后退出进程；Android 端随之回到监听状态。
- 普通“最小化”只是最小化到任务栏，不会隐藏到托盘。只想停止发送而不退出程序，请点击主按钮「断开连接」（连接中显示为「取消连接」）。

### 8.5 发送端行为与限制

- **捕获的是“共享模式回环”**：捕获所选播放设备的 WASAPI Loopback 混音；通过该设备播放的应用声音（浏览器、播放器、游戏等）都会被捕获。受 DRM 保护的内容、使用 WASAPI 独占模式输出的应用可能无法被捕获（表现为静音或无声）。
- **捕获在连接时启动**：未连接时「声音」卡片显示“未开始捕获，连接后自动启动”；点击「连接设备」后先解析目标、启动所选设备的回环捕获，再进行 TCP 连接与握手。捕获启动失败**不会**阻止连接：会记录警告并继续发送静音保活包（调试面板日志：`Audio capture is unavailable; the audio stream will carry silence keepalive packets until capture can start.`）；若捕获中途停止（设备被拔出/禁用等），也会继续发送静音保活包并在「声音」卡片显示“无法捕获电脑声音，请检查播放设备”。此时可重新选择播放设备（连接中切换设备会重启捕获）、点击刷新按钮，或断开重连。
- **增益与静音**：增益（0–200%）在编码前作用于采样；「静音」或增益为 0 时仍按节奏发送零采样静音包（`SILENCE`），Android 端不会因此欠载，取消静音后立即恢复。
- **模式选择时机**：未连接时选择的是下次连接的首选模式；连接中/握手中/切换中不可更改；已连接时点击会热切换（等 Android 确认；被拒绝时保留旧模式并继续旧序列）。
- **错误反馈**：连接失败、目标无效、握手超时、对端 `busy`、模式切换超时等会在主窗口底部状态栏显示中文概述（连接横幅状态胶囊显示“连接异常”），同时把底层原因写入调试面板的运行日志与「当前状态」；只有未预期的 UI 异常才会弹出警告对话框。
- **发现**：程序启动后持续在后台广播 `discover`（不依赖是否连接）；发现不可用时仍可手动输入 IPv4 或主机名连接。手动输入支持 IPv4 字面量或主机名（通过系统 DNS 解析为 IPv4）。
- **持久化**：PC 端只持久化稳定的设备 ID（`%LOCALAPPDATA%\LAN-Speaker\device-id`）与机器名；模式、增益、静音、目标地址不跨进程保存（每次启动默认为 Balanced、100%、未静音）。

---

## 9 Android 端使用

### 9.1 安装 APK

1. 从 Actions 下载 `LAN-Speaker-android-debug` 的 zip 并解压，得到 `app-debug.apk`；把 APK 传到 Android 设备（USB、网盘、局域网传输、聊天工具等均可；也可以在 Android 浏览器中直接下载并解压）。
2. 在 Android 上允许“安装未知应用”：打开 **设置 → 应用 → 特殊应用权限 → 安装未知应用**（不同厂商路径略有差异），为你用来打开 APK 的文件管理器/浏览器开启权限。
3. 点击 `app-debug.apk` → 安装；若 Play Protect 提示“未知开发者/未通过扫描”，选择“仍要安装/继续安装”。Debug 签名 APK 出现该提示属于正常现象。
4. 安装完成后打开应用。Android 8.0（API 26）及以上均受支持；应用不需要 root，也不依赖 Google Play 服务。
5. **安装新构建前先卸载旧版**：Actions 每次构建都在 GitHub 运行器上生成全新的 debug 签名证书，因此新 APK 无法覆盖安装旧版本（`adb install -r` 会报 `INSTALL_FAILED_UPDATE_INCOMPATIBLE`）。请到 **设置 → 应用 → LAN-Speaker 接收端 → 卸载**，或执行 `adb uninstall com.lanspeaker.receiver`，再安装新的 `app-debug.apk`；卸载只会清空本应用的音量/模式偏好。

### 9.2 权限与系统设置

- **通知权限（Android 13+，`POST_NOTIFICATIONS`）**：首次打开 `开启监听` 开关时，应用会弹出系统通知权限请求。**即使拒绝，监听与播放仍可继续**，只是通知栏不显示状态与操作按钮；此时界面会显示 `通知权限未授予：监听与播放仍可正常进行，但通知栏不会显示状态和快捷操作。` 提示与 `打开通知设置` 按钮。建议允许，以便查看状态并使用通知栏的“断开连接/停止监听”。
- **电池优化**：应用不会自动申请“忽略电池优化”；请手动到 **设置 → 电池 → 电池优化**（不同厂商名称略有差异）把 LAN-Speaker 设为“不优化/无限制”，并在厂商的“后台管理/自启动”设置中允许后台运行。应用界面底部也有相同的提示。
- **声明的权限**：`INTERNET`、`ACCESS_WIFI_STATE`、`CHANGE_WIFI_MULTICAST_STATE`（MulticastLock，用于接收发现/广播流量）、`WAKE_LOCK`（会话期间保持 CPU 唤醒）、`FOREGROUND_SERVICE` 与 `FOREGROUND_SERVICE_MEDIA_PLAYBACK`（Android 14+ 前台媒体播放服务）、`POST_NOTIFICATIONS`（Android 13+ 通知）。应用**不**申请麦克风、存储、位置或电话权限。
- **前台服务**：服务声明 `android:foregroundServiceType="mediaPlayback"`，启动时立即以 `FOREGROUND_SERVICE_TYPE_MEDIA_PLAYBACK` 调用 `startForeground`；请从应用界面（前台）点击 `开启监听` 启动服务，避免从后台/开机广播启动（Android 12+ 对后台启动前台服务有限制）。

### 9.3 启动接收服务

1. 打开应用，顶部显示 `LAN-Speaker` 与“局域网无线音箱接收端”；卡片显示 `本机局域网 IP`（Wi-Fi 未连接时显示 `未连接 Wi-Fi`）和固定端口 `发现 47820 · 控制 47821 · 音频 47822`，状态徽标为 `已停止`。
2. 首次点击 `开启监听` 时会请求通知权限（Android 13+）；允许或拒绝均可继续。
3. 在 `播放模式` 中选择模式（停止/监听状态下选择会保存为下次会话模式；默认 `均衡`），可用 `本机音量` 滑块设置 0–100%（默认 100%）。
   > 注意：协议规定握手时的初始模式由 PC 的 `hello.preferredMode` 决定。Android 会应用该模式并保存为当前选择，因此 **PC 端「播放模式」的选择会覆盖手机上的预选模式**；连接建立后可在任意一端再热切换。
4. 打开 `开启监听` 开关：状态依次变为 `启动中` → `监听中`（`正在监听，等待电脑连接`），通知栏出现常驻通知 `LAN-Speaker 接收端`。服务绑定 UDP 47820、TCP 47821、UDP 47822 并开始应答发现。
5. PC 连接后，状态变为 `已连接` 或 `播放中`（`已连接：<电脑名> · 模式：<模式>` / `正在播放：<电脑名> · 模式：<模式>`），`断开当前连接` 按钮出现，诊断区开始更新。
6. 停止方式：
   - **只结束当前电脑会话、继续等待下次连接**：点击界面 `断开当前连接` 或通知栏 `断开连接`（发送 `bye(reason:"userDisconnected")`，服务保持监听）。
   - **完全停止监听**：关闭 `开启监听` 开关，或点击通知栏 `停止监听`（发送 `bye(reason:"userStopped")` 并停止前台服务）。
7. 退出应用界面/切到后台不影响前台服务；从最近任务划掉应用也不一定停止服务（`stopWithTask="false"`，且服务为 `START_STICKY`，被系统回收后若条件允许会尝试恢复监听）。要确保停止，请使用“停止监听”。

### 9.4 界面、通知与诊断

- **顶部卡片**：`本机局域网 IP` 与端口（`发现 47820 · 控制 47821 · 音频 47822`）、状态徽标（`已停止` / `启动中` / `监听中` / `已连接` / `播放中` / `切换模式` / `停止中`）、状态详情行；出错时在详情下方显示中文错误文本（如 `启动监听失败：无法绑定端口 47821：…`、`无法启动前台服务：…`、`音频输出初始化失败，正在重试…`）。IP 约每 5 秒刷新一次。
- **控制卡片**：`开启监听` 开关与说明、`播放模式` 三按钮（`低延迟` / `均衡` / `音乐`）与模式说明、`本机音量` 滑块（0–100%，实时生效并持久化）、`断开当前连接`（仅已连接时显示）、`熄屏自动切换音乐模式` 开关（默认开启，持久化键 `auto_music_on_screen_off`）、通知权限提示与 `打开通知设置`（仅在 Android 13+ 首次请求通知权限后仍未授予时显示）。
- **实时诊断卡片**：`播放状态`（`播放中` / `预缓冲 / 重缓冲`）、`已连接电脑`（`名称（IP）`）、`估算延迟`、`缓冲水位`、`到达抖动`（单位 ms，保留 1 位小数）、`已接收包`、`丢包数`、`重传恢复`、`NACK 请求`、`欠载次数`；未连接时显示 `—` 或 `0`，界面每 200 ms 刷新一次。
- **通知栏**：标题 `LAN-Speaker 接收端`；内容随状态显示 `正在启动监听…`、`监听中 · 等待电脑连接`、`已连接：<电脑名>`，副标题显示 `模式：<模式>`、`<模式> · 正在播放`、`<模式> · 预缓冲 / 等待音频`、`正在切换模式…` 或错误摘要；通知为常驻（`ongoing`，不可滑动清除），操作按钮为 `断开连接` 与 `停止监听`，点击通知回到应用。Android 13+ 未授予通知权限时系统不显示该通知，但服务仍运行。
- **模式切换**：已连接时点选其他模式会向 PC 发起热切换；界面显示 `正在切换模式（目标：<模式>）…`、模式按钮暂时禁用、通知副标题为 `正在切换模式…`；成功后按新模式播放。若 PC 拒绝，则恢复原模式；若 2 s 超时，则发送 `bye(reason:"modeSwitchTimeout")` 断开并回到监听状态。PC 端发起切换时，Android 自动应用并刷新界面。
- **设备标识**：Android 在发现与握手中广播的设备名取自系统设备名（取不到时用设备型号 `Build.MODEL`），PC 端「接收设备」列表即显示该名称；Android 界面的 `已连接电脑` 则显示 PC 的 `deviceName`（Windows 机器名）。PC 的稳定 `deviceId` 持久化在 `%LOCALAPPDATA%\LAN-Speaker\device-id`，Android 的稳定 `deviceId` 持久化在 SharedPreferences（`android-` + 16 位十六进制）。

### 9.5 Android 端注意事项

- **息屏与后台**：服务是 `mediaPlayback` 前台服务，监听时持有 MulticastLock，连接期间持有 PARTIAL_WAKE_LOCK 与 WifiLock（API 29+ 为 `WIFI_MODE_FULL_LOW_LATENCY`），可支持息屏播放；但不同厂商的省电策略仍可能限制后台。请把 LAN-Speaker 加入电池优化白名单，并保持 Wi-Fi 连接。
- **息屏后的 Wi-Fi 停顿与自动音乐模式**：`WIFI_MODE_FULL_LOW_LATENCY` 在 Android 14+ 需要“应用处于前台且屏幕点亮”才生效（Android 14+ 把 `WIFI_MODE_FULL_HIGH_PERF` 也映射为低延迟锁），所以锁屏后 Wi-Fi 芯片会回到省电调度，出现约 100–250 ms 的周期性延迟尖峰。均衡模式目标 50–80 ms（最大 120 ms）会被打穿，表现为 `underruns` 缓慢增长和偶发轻微卡顿（`packetsLost` 通常仍为 0，因为包只是迟到而不是丢失）。默认开启的「熄屏自动切换音乐模式」会在锁屏时通过 `setMode` 热切到音乐模式（320 ms 缓冲 + NACK），亮屏后切回原模式；若关闭该开关，锁屏期间建议手动选音乐模式，或接受均衡模式的轻微卡顿。切换有约 0.3–0.4 s 的预缓冲停顿，锁屏/解锁瞬间听到短暂停顿属于正常现象。
- **媒体播放接口（MediaSession/AudioFocus）**：音频焦点与 MediaSession 只影响音频路由/媒体按键与系统“正在播放”识别，不会改变上述 Wi-Fi 锁的前台/亮屏条件；本应用未接入 MediaSession，息屏保活依靠前台服务 + WakeLock + WifiLock + 自动大缓冲切换。
- **通知权限被拒**：监听与播放不受影响，但通知栏不显示状态与快捷按钮；界面会一直显示权限提示，可点 `打开通知设置` 授权后恢复。没有通知时无法从通知栏停止服务，请回到应用关闭 `开启监听`。
- **Android 14 前台服务限制**：应用已声明 `mediaPlayback` 类型并持有 `FOREGROUND_SERVICE_MEDIA_PLAYBACK`；只要从应用界面启动（前台），即可正常进入前台服务。若系统拒绝启动，界面会显示 `无法启动前台服务：…` 或 `启动监听失败：…`。
- **单发送端**：同一时间只接受一个 PC 会话；第二个 PC 连接会收到 `error code:"busy"` 并断开，现有会话不受影响。需要切换电脑时，先断开当前连接或停止/重启监听。
- **端口被占用**：服务启动时会绑定 UDP 47820、TCP 47821、UDP 47822；若端口被其他程序占用，界面显示 `启动监听失败：无法绑定端口 <端口>：…`，服务自动停止。请关闭占用端口的程序或重启设备后重试。
- **音频输出异常**：`AudioTrack` 初始化/写入失败时，界面会显示 `音频输出初始化失败，正在重试…` 或 `音频输出异常，正在恢复…`；请检查媒体音量、蓝牙/耳机输出与系统音频服务，必要时重启接收服务。
- **本机音量与系统媒体音量**：`本机音量`（0–100%，持久化键 `volume`，内部为 0–1）通过 `AudioTrack.setVolume(0.0–1.0)` 实时应用，**不修改 PCM 样本**，并与系统媒体音量相乘生效；两者任一为 0 都会听不到声音。通知栏/媒体音量键调整的是系统媒体音量。
- **持久化**：应用通过 SharedPreferences 持久化 `selected_mode`（默认均衡）、`volume`（默认 100%）、稳定设备 ID（`android-` + 16 位十六进制）以及“通知权限是否已请求过”标记（用于在权限仍被拒时恢复提示）；不保存已连接电脑或其他配置。

---

## 10 连接步骤与模式选择

完整连接流程（首次使用建议按顺序操作）：

1. **同一网络**：确保 Windows PC 与 Android 连接同一个路由器/同一子网（PC 有线 + Android Wi-Fi 到同一路由器也可以）。
2. **放行防火墙**（首次）：在 PC 上运行 [scripts/allow-firewall.ps1](scripts/allow-firewall.ps1)（见 [§8.2](#82-放行-windows-防火墙)）。
3. **启动 Android 接收服务**：打开应用，授予通知权限，点击启动按钮；确认通知栏出现前台服务通知、界面状态为“正在监听/等待连接”，并记下界面显示的 **IP 地址**（应形如 `192.168.x.x`）。若状态显示错误，先看通知/界面提示（端口占用、权限不足等）。
4. **启动 PC 发送端**：运行 `LAN-Speaker.exe`，确认输出设备选择正确（默认是 Windows 当前默认播放设备），播放一段声音测试。
5. **发现或手动填写目标**：等待 2–3 秒，PC 的「接收设备」列表会出现设备（「可用」或「占用中」）；若列表为空或自动发现不可用，在下方输入框填写 Android 界面显示的 IP（单击设备行可填入 IP，双击可直接连接）。
6. **选择模式并连接**：在 PC 的「播放模式」区选择「低延迟」/「均衡」/「音乐」（未连接时作为 `hello.preferredMode` 发送），点击「连接设备」。PC 顶部状态胶囊应依次变为「正在连接」→「正在握手」→「已连接」；Android 状态徽标应变为 `已连接`/`播放中`，初始模式即 PC 选择的模式（Android 预选模式会被握手覆盖）。
7. **验证声音与指标**：在 PC 上播放音乐/视频，Android 扬声器应出声；查看两端诊断：`playing=true`、`bufferMs` 落在该模式目标范围内、`underruns=0`、`packetsLost`/`packetsRecovered` 较小。
8. **运行中调整**：可在 PC 或 Android 端切换模式（会短暂停顿、序列与统计重置，TCP 连接保持）；可在 PC 端调整「音量增益」（0–200%）与「静音」；Android 端可用 `本机音量` 滑块或系统媒体音量键调音量。
9. **结束**：在 PC 点击「断开连接」（发送 `bye(reason:"userStopped")`）；或在 Android 点击 `断开当前连接` / 通知栏 `断开连接`（保持监听）或关闭 `开启监听` / 通知栏 `停止监听`（停止服务）。双方应回到空闲/监听状态。若 Android 服务被强制停止或进程被杀，PC 会在 5 s 空闲超时后回到空闲；从最近任务划掉 Android 应用不一定停止服务（`stopWithTask="false"`）。

**模式选择建议**（详见 [§4](#4-三种模式对比)）：

- 视频/游戏/实时监听 → **低延迟**；
- 日常听歌/看剧 → **均衡**；
- 音乐欣赏、Wi-Fi 偶发丢包 → **音乐**（延迟更高但抗丢包）。

---

## 11 诊断与指标解读

### 11.1 状态与错误

PC 端顶部状态胶囊：`未连接` → `正在连接` → `正在握手` → `已连接` → `正在切换` → 断开/`未连接`；任一环节失败都会在底部状态栏显示中文概述，并在调试面板的「当前状态」与运行日志中保留底层原因，然后回到空闲，不留下半开套接字。Android 界面状态徽标对应关系：`已停止`（未监听）、`启动中`、`监听中`（`listening`）、`已连接`/`播放中`（`streaming`）、`切换模式`、`停止中`。

Android 服务状态：

| 状态 | 含义 |
|---|---|
| 未监听 | 前台服务未启动；不绑定端口、不应答发现 |
| `listening` | 服务运行，可被 PC 发现与连接；发现应答 `state:"listening"` |
| `streaming` | 已完成握手并发送 `helloAck`；发现应答 `state:"streaming"`；新的 TCP 连接会收到 `error code:"busy"` |
| 停止中 | 用户停止服务/通知栏停止：发送 `bye`、关闭套接字、释放 `AudioTrack` 与各类锁、停止前台通知 |

常见错误码（来自 `error` 消息或 `modeChanged` 失败应答）：

| 错误码 | 典型原因 | 处理 |
|---|---|---|
| `busy` | Android 已有另一个 PC 会话 | 断开另一台 PC，或停止/重启 Android 接收服务后重连 |
| `unsupportedVersion` | 协议版本不是 1 | 两端使用同一版本仓库构建的产物 |
| `badJson` / `badMessage` | 控制行不是合法 JSON / 缺字段或类型错误 | 通常为版本不匹配或实现缺陷；查看事件日志 |
| `invalidMode` | 模式名不在 `low`/`balanced`/`music` 中 | 重新选择模式 |
| `switchInProgress` | 双方同时发起模式切换 | 等当前切换结束后再试 |
| `timeout` | 连接后 3 s 内未收到 `hello`，或控制通道 5 s 空闲 | 检查网络与防火墙，重新连接 |
| `internalError` | 接收端内部错误 | 查看 Android 日志/重启接收服务 |

### 11.2 接收端 `stats` 指标（Android → PC，每 500 ms）

| 字段 | 含义 | 如何判断异常 |
|---|---|---|
| `mode` | 统计对应的当前模式 | 应与你选择的模式一致 |
| `playing` | `AudioTrack` 是否处于播放状态；预缓冲/重缓冲期间为 `false` | 长时间 `false` 且 `bufferMs` 不增长，说明没有收到音频或处于异常 |
| `bufferMs` | Jitter Buffer 中尚未交给播放器的音频时长（ms），不含 `AudioTrack` 内部缓冲与正在播放的包 | 应落在模式目标范围内（low 15–25、balanced 50–80、music 300–400）；接近或超过溢出阈值（40/120/600）说明积压，会被裁剪 |
| `latencyMs` | 接收端估算延迟 = `bufferMs` + `AudioTrack.getLatency()`（未播放时为 0）。是**接收端排队延迟估算**，不是网络单向延迟 | 仅供参考；低延迟模式下应尽量小 |
| `jitterMs` | 到达间隔抖动的平滑估算（ms） | 持续升高说明 Wi-Fi/调度抖动大；可尝试换 5 GHz、靠近路由器或改用更抗抖的模式 |
| `packetsReceived` | 已接受进入缓冲的唯一合法音频包累计数（含重传恢复包和静音保活包；重复/过旧包不计） | 应随播放持续增长；不增长说明没收到合法包（检查 IP/防火墙/模式/会话） |
| `packetsLost` | 通过序列号空洞新发现的缺失包累计数（不含首个有效包之前的序号与溢出丢弃） | 偶发少量正常；持续快速增长说明丢包严重 |
| `packetsRecovered` | 上述缺失包中在播放头越过之前被补入的数量（音乐模式主要来自 NACK 重传，也包含及时到达的迟到原包） | 音乐模式下接近 `packetsLost` 说明重传有效；远小于 `packetsLost` 说明网络拥塞超过 600 ms 重传窗口或重试耗尽，会产生隐藏/爆音 |
| `nackRequests` | 已发送的 NACK 数据报累计数（仅音乐模式增长） | 音乐模式下随丢包增长；其他模式应保持 0 |
| `underruns` | 缓冲耗尽导致重新预缓冲的次数 | 应尽量为 0；增长说明数据到达不及时或缓冲目标过低/网络抖动过大 |

> 所有计数自当前模式生效（握手完成或最近一次成功模式切换）以来累计；**每次成功模式切换后归零**。PC 侧另外统计本地收到的 NACK 请求数与实际发出的重传包数，与 Android 的 `stats` 分开显示。

**PC 本地重传统计（音乐模式）：**

- **NACK 请求数**：收到的合法 NACK 数据报数量；
- **重传包数**：实际发出的重传音频包数量（可能小于/大于请求序列号数，取决于是否仍在 600 ms 缓冲窗口内）。

**几个典型判断：**

- 有声音但偶尔“卡一下/爆音”：优先看 `underruns`（缓冲欠载）与 `packetsLost`/`packetsRecovered`（丢包/恢复）；再看 `jitterMs`。
- 音乐模式 `packetsLost` 增加但 `packetsRecovered` 基本跟上、`underruns` 不增：NACK 重传正常工作。
- 低延迟模式 `underruns` 频繁：Wi-Fi 抖动超出约 20 ms 缓冲能力，换均衡或改善 Wi-Fi。
- `bufferMs` 长时间贴近溢出阈值：网络突发积压，接收端会丢最旧未播放包（不会计入 `packetsLost`），听感上可能表现为跳帧。
- `playing=false` 且 `bufferMs=0` 持续数秒：检查 Android 是否真的在接收 UDP 音频（IP、模式、防火墙、AP 隔离）。

---

## 12 协议摘要

> 协议规范 **v1 已冻结**，唯一权威来源是 [docs/protocol.md](docs/protocol.md)；跨语言黄金向量是 [docs/test-vectors.json](docs/test-vectors.json)（由 [tools/generate_test_vectors.py](tools/generate_test_vectors.py) 生成）。本节只是快速索引，字段/状态机/超时的精确定义以规范为准。

### 12.1 固定常量

| 常量 | 值 |
|---|---|
| 协议版本 | `1` |
| 采样率 / 声道 | `48000` Hz / `2`（立体声） |
| 发现 UDP / 控制 TCP / 音频 UDP | `47820` / `47821` / `47822` |
| 发现魔法串 / 音频魔法 / NACK 魔法 | `LAN-SPEAKER` / `LSPK`（`4C 53 50 4B`）/ `LSNK`（`4C 53 4E 4B`） |
| 音频头 / NACK 头长度 | `28` / `16` 字节（均**大端**） |
| 音频 flags | bit0 `0x01` = SILENCE；bit1 `0x02` = RETRANSMIT；其余位保留 |
| 发现周期 / 设备过期 | `2000 ms` / `7000 ms` |
| 握手 / 心跳 / 空闲超时 / 统计 / 模式切换超时 | `3000` / `1000` / `5000` / `500` / `2000` ms |
| 重传窗口 | `600 ms`（音乐模式 30 个包） |
| NACK 上限 | 每次最多 `64` 个序列号，每个缺失包最多请求 `3` 次，重试间隔 ≥ `25 ms` |
| 模式 | `0=low`、`1=balanced`、`2=music`；格式 `1=pcm16`、`2=float32` |

### 12.2 发现（UDP 47820，JSON）

- PC → 广播：`{"magic":"LAN-SPEAKER","type":"discover","protocolVersion":1,"deviceId":"pc-…","deviceName":"…","requestId":"<uuid>"}`（单行紧凑 JSON）。
- Android → 请求源单播：`{"magic":"LAN-SPEAKER","type":"announce","protocolVersion":1,"deviceId":"android-…","deviceName":"…","controlPort":47821,"audioPort":47822,"state":"listening|streaming","modes":["low","balanced","music"],"requestId":"<回显>"}`。
- 不广播应答、不回应应答；设备忙时仍应答并置 `state:"streaming"`；PC 以来源 IP 为设备 IP、以 `deviceId` 去重。

### 12.3 控制通道（TCP 47821，NDJSON）

每条消息为一行 UTF-8 紧凑 JSON + `\n`（读取端兼容 `\r\n`），单行 ≤ 4096 字节；接收端忽略未知字段，但缺少必填字段或类型错误按 `badMessage` 处理。

| `type` | 方向 | 用途 |
|---|---|---|
| `hello` | PC → Android | 握手：`protocolVersion`、`deviceId`、`deviceName`、`sessionId`、`preferredMode` |
| `helloAck` | Android → PC | 确认会话：回显 `sessionId`，给出 `mode`、`format`、`udpAudioPort`、`sampleRate`、`channels` |
| `setMode` / `modeChanged` | 双向 | 热切换模式；`modeChanged` 携带 `requestId`、`mode`、`ok`，失败时带 `error`（`invalidMode`/`switchInProgress`/`internalError`） |
| `heartbeat` | 双向 | 保活：`seq`（≥1，每连接从 1 递增）、`clientTimeMs` |
| `stats` | Android → PC | 每 500 ms 上报接收诊断（字段见 [§11.2](#112-接收端-stats-指标android--pc每-500-ms)） |
| `bye` | 双向 | 优雅断开，可选 `reason` |
| `error` | 通常 Android → PC | `code` + `message`，可选 `requestId` |

握手：PC 建连（3 s 超时）后立即发 `hello`；Android 在 accept 后 3 s 内等 `hello`；已有会话回 `error code:"busy"` 并关闭。握手完成后双方均发心跳；5 s 内无任何合法消息即断开。模式切换成功后两端 `sequence` 归零、缓冲清空、统计清零；2 s 无匹配 `modeChanged` 则发 `bye` 并断开。

### 12.4 音频包（UDP 47822，`LSPK`，28 字节大端头）

| 偏移 | 长度 | 字段 | 说明 |
|---:|---:|---|---|
| 0 | 4 | `magic` | `LSPK` |
| 4 | 1 | `version` | `1` |
| 5 | 1 | `mode` | 0/1/2 |
| 6 | 1 | `format` | 1=PCM16BE，2=FLOAT32BE；必须与 `mode` 匹配 |
| 7 | 1 | `flags` | bit0=SILENCE、bit1=RETRANSMIT |
| 8 | 4 | `sessionId` | uint32 BE |
| 12 | 4 | `sequence` | uint32 BE；握手/模式切换后从 0 开始，`0xFFFFFFFF` 后回绕 |
| 16 | 8 | `timestampUs` | uint64 BE；发送端单调时钟微秒；重传保持原值；仅诊断参考 |
| 24 | 2 | `frameCount` | 240 / 480 / 960 |
| 26 | 2 | `payloadLength` | 960 / 1920 / 7680 |
| 28 | `payloadLength` | `payload` | 交错 `[L0, R0, L1, R1, …]`，大端 PCM16 或 Float32 |

- 数据报必须**恰好**为 `28 + payloadLength` 字节；无音频时发送全零负载的静音保活包（`flags` 置 SILENCE），保持 `sequence` 连续，不跳号、不停发。
- 接收端只接受来源 IP 等于控制对端、`magic`/`version`/`sessionId`/`mode`/`format`/`frameCount`/`payloadLength`/长度全部匹配的数据报，否则静默丢弃。
- 重传包保留原包头字段与负载，仅 `flags |= 0x02 (RETRANSMIT)`；不进入主发送节奏与重传环形缓冲。

### 12.5 NACK 重传（仅音乐模式，`LSNK`，16 字节大端头）

| 偏移 | 长度 | 字段 | 说明 |
|---:|---:|---|---|
| 0 | 4 | `magic` | `LSNK` |
| 4 | 1 | `version` | `1` |
| 5 | 1 | `mode` | 固定 `2`（music） |
| 6 | 2 | `count` | 1–64 个序列号 |
| 8 | 4 | `sessionId` | 当前会话 ID |
| 12 | 2 | `requestId` | 每个 NACK 数据报 +1，仅诊断/去重参考 |
| 14 | 2 | `reserved` | 必须为 0 |
| 16 | 4 × `count` | `sequences` | 请求重传的序列号（升序为佳，接收方不得依赖顺序） |

- Android 在音乐模式下发现序列空洞即发 NACK（每个缺失序列号最多 3 次、重试间隔 ≥ 25 ms、单报最多 64 个），仅在 600 ms 重传窗口内且尚未被播放头越过时请求；收到重传/迟到包后按序补入。
- PC 维护最近 600 ms（30 个包）主发送包环形缓冲；收到合法 NACK 后，对仍在缓冲内的序列号按原样重发（`flags |= RETRANSMIT`）；已淘汰/从未发送的序列号静默忽略；重传不阻塞主发送节奏。
- 非音乐模式不发送 NACK；收到 NACK 应忽略。`nackRequests` 统计发送的 NACK 数据报数（不是序列号个数）。

### 12.6 接收端 Jitter Buffer 契约（摘要）

| 模式 | 预缓冲目标 | 目标范围 | 溢出阈值 | 溢出处理 | 重缓冲目标 |
|---|---:|---:|---:|---|---:|
| low | 20 ms | 15–25 ms | > 40 ms | 丢最旧未播放包直到 ≤ 40 ms | 20 ms |
| balanced | 60 ms | 50–80 ms | > 120 ms | 丢最旧未播放包直到 ≤ 120 ms | 当前目标（50–80 ms） |
| music | 320 ms | 300–400 ms | > 600 ms | 丢最旧未播放包直到 ≤ 600 ms | 当前目标（300–400 ms） |

- 收到当前模式首个合法包后开始预缓冲，达到目标时长后 `AudioTrack.play()` 并按序消费；预缓冲期间 `playing=false`。
- 播放头 `nextSequence` 从首个有效包开始，每消费/隐藏一个包 +1；缺失包若缓冲中有更新包，则按一拍隐藏（静音/淡出）并推进，不无限等待；缓冲完全无数据时进入重缓冲并计一次 `underrun`。
- 溢出裁剪丢最旧未播放音频（不是新包），不计入 `packetsLost`/`packetsRecovered`；重复包、已被播放头越过的包丢弃。
- 均衡模式需在 50–80 ms 内平滑调整目标水位；low 使用 `PERFORMANCE_MODE_LOW_LATENCY`；music 使用 Float32 `AudioTrack`。
- 计数器线程安全、按模式会话重置；`packetsRecovered ≤ packetsLost`。

### 12.7 测试向量

[docs/test-vectors.json](docs/test-vectors.json) 包含：

- `constants`：端口、采样率、声道、魔法、头部长度、flags、模式参数表、发现/控制/NACK 时序常量；
- `audioPackets`（5 个）：`low_silence_heartbeat`、`low_pcm16_stereo`、`balanced_pcm16_stereo`（含 `sessionId > 2^31`）、`music_float32_stereo`、`music_float32_retransmit`，每个给出 `headerHex`、`payloadHex`、`packetHex` 与解析字段；
- `nackPackets`（2 个）：`nack_music_single`、`nack_music_multiple`；
- `discoveryMessages`（3 个）：`discover_request`、`announce_response`、`announce_streaming`；
- `controlMessages`（9 个）：`hello_balanced`、`hello_ack_balanced`、`set_mode_to_music`、`mode_changed_ok`、`mode_changed_rejected`、`heartbeat`、`stats_music`、`bye`、`error_busy`。

两端测试都**直接读取仓库中的** `docs/test-vectors.json`（不复制一份可能过期的内容）：PC 测试通过项目文件 `CopyToOutputDirectory` 链接到输出目录；Android JVM 单元测试通过 Gradle 测试资源指向仓库 `docs/`。协议变更时必须同时更新规范、生成脚本与向量并提升版本（当前 v1 已冻结，不允许不兼容修改）。

---

## 13 项目结构

```text
LAN-Speaker/
├── .github/workflows/
│   ├── build-android.yml        # Android：JDK 17 + Gradle 8.9 → JVM 单测 + Debug APK
│   └── build-pc.yml             # Windows：.NET 8 → xUnit 测试 + 单文件 exe
├── docs/
│   ├── protocol.md              # LAN-Speaker Protocol v1 规范（已冻结）
│   └── test-vectors.json        # 跨语言黄金测试向量（两端测试直接读取）
├── tools/
│   └── generate_test_vectors.py # 生成 docs/test-vectors.json 的脚本
├── scripts/
│   └── allow-firewall.ps1       # Windows 防火墙一键放行/移除（管理员自提升、幂等）
├── pc-sender/
│   ├── LAN-Speaker.sln          # 解决方案：应用 + 测试
│   ├── LAN-Speaker/             # WPF 发送端（net8.0-windows，WinExe，AssemblyName=LAN-Speaker）
│   │   ├── LAN-Speaker.csproj    # net8.0-windows WPF；引用 NAudio 与 WPF-UI 4.3.0
│   │   ├── App.xaml / App.xaml.cs
│   │   ├── MainWindow.xaml / MainWindow.xaml.cs           # 简体中文主界面（连接、模式、声音）
│   │   ├── DiagnosticsWindow.xaml / DiagnosticsWindow.xaml.cs # 调试面板（实时指标与运行日志）
│   │   ├── SessionController.cs # 连接/模式/增益/设备/捕获与会话编排
│   │   ├── app.manifest         # asInvoker、PerMonitorV2 DPI、Win10/11 兼容声明
│   │   ├── Assets/              # app.ico（窗口/托盘图标）与 app-icon.png（标题栏/横幅图标）
│   │   ├── Protocol/            # 常量、模式表、音频/NACK 编解码、控制/发现 JSON、Packetizer、发送序号
│   │   ├── Audio/               # WASAPI loopback 捕获、格式转换、WDL 重采样、采样队列
│   │   ├── Core/                # 发送游标、发包节奏、码率统计、设备标识、日志与模型
│   │   ├── Net/                 # 发现广播/应答、设备注册表、TCP 控制状态机、UDP 音频发送、重传环、NDJSON
│   │   └── UI/                  # 托盘图标管理、中文文案/单位格式（UiText）、设备/日志行模型
│   └── LanSpeaker.Tests/        # xUnit 测试；通过 csproj 链接读取 docs/test-vectors.json
│       ├── LanSpeaker.Tests.csproj
│       ├── TestVectors.cs
│       └── *Tests.cs
├── android-receiver/            # Gradle 根工程（故意不含 Wrapper；CI 提供 Gradle 8.9）
│   ├── build.gradle.kts         # com.android.application 8.7.2 + kotlin.android 2.1.0
│   ├── settings.gradle.kts      # rootProject.name = "LanSpeakerReceiver"; include(":app")
│   ├── gradle.properties
│   ├── .gitignore
│   └── app/
│       ├── build.gradle.kts     # namespace/applicationId=com.lanspeaker.receiver；compileSdk/targetSdk 34、minSdk 26；ViewBinding；测试资源指向 ../../docs
│       ├── proguard-rules.pro
│       └── src/
│           ├── main/
│           │   ├── AndroidManifest.xml
│           │   ├── java/com/lanspeaker/receiver/
│           │   │   ├── protocol/ # 常量、音频/NACK 编解码、控制/发现 codec、NDJSON 行读取
│           │   │   ├── audio/    # JitterBuffer（三模式 + NACK）、AudioTrack 输出、AudioPipeline、字节序/指标
│           │   │   ├── service/  # 前台服务、ReceiverRuntime、发现应答、TCP 控制、UDP 音频、锁、通知
│           │   │   ├── ui/       # MainActivity（单屏控制面板）
│           │   │   └── util/     # 设备名/设备 ID、本机 IP、SharedPreferences
│           │   └── res/          # activity_main.xml、strings/colors/themes、图标与 drawable
│           └── test/java/com/lanspeaker/receiver/  # 纯 JVM 单元测试（读取 docs/test-vectors.json）
├── .gitignore
└── README.md
```

**被 `.gitignore` 忽略、不会提交的内容**：`pc-sender/publish/`、`**/bin/`、`**/obj/`、`android-receiver/.gradle/`、`android-receiver/**/build/`、`android-receiver/local.properties`、`*.apk`、`.dotnet/`、`docs` 之外的工具缓存等。因此构建产物只应通过 GitHub Actions 的 Artifacts 分发，不要尝试把 exe/apk 提交进仓库。

---

## 14 CI 构建说明

两个工作流都在 `.github/workflows/` 下，触发条件均为：**任意分支的 `push`** 与 **手动 `workflow_dispatch`**；权限仅 `contents: read`；无任何 Secrets 依赖；同一工作流同一分支的新运行会取消尚未完成的旧运行（`concurrency`），超时 30 分钟。

### 14.1 Android：Build Android Receiver（`.github/workflows/build-android.yml`）

- 运行环境：`ubuntu-latest`（GitHub 托管 runner 预装 Android SDK）。
- 工具链：**Temurin JDK 17**、**Gradle 8.9**（由 `gradle/actions/setup-gradle@v4` 显式安装）；仓库**不包含** Gradle Wrapper（`gradlew` / `gradle-wrapper.jar`），工作流直接调用 `gradle`。
- 工作目录：`android-receiver/`。
- 步骤与精确命令：

  | 步骤 | 动作 / 命令 |
  |---|---|
  | 检出 | `actions/checkout@v4` |
  | 安装 JDK | `actions/setup-java@v4`（`distribution: temurin`，`java-version: '17'`） |
  | 安装 Gradle | `gradle/actions/setup-gradle@v4`（`gradle-version: '8.9'`） |
  | 运行 JVM 单元测试 | `gradle testDebugUnitTest --no-daemon --stacktrace` |
  | 构建 Debug APK | `gradle assembleDebug --no-daemon --stacktrace` |
  | 上传 APK | `actions/upload-artifact@v4`：`name: LAN-Speaker-android-debug`，`path: android-receiver/app/build/outputs/apk/debug/app-debug.apk`，`if-no-files-found: error`，保留 14 天 |
  | 失败时上传测试报告 | `if: failure()`，`actions/upload-artifact@v4`：`name: LAN-Speaker-android-test-reports`，上传 `app/build/reports/tests/` 与 `app/build/test-results/`，保留 7 天 |

- 构建版本：**AGP 8.7.2、Kotlin 2.1.0、Gradle 8.9、JDK 17**；`compileSdk = 34`、`targetSdk = 34`、`minSdk = 26`（具体以 `android-receiver/` 下 Gradle 文件为准）。
- 测试失败会阻止 APK 上传；此时 `LAN-Speaker-android-test-reports` 可用于查看失败用例（HTML 报告 + JUnit XML）。

### 14.2 Windows：Build PC Sender（`.github/workflows/build-pc.yml`）

- 运行环境：`windows-latest`。
- 工具链：`actions/setup-dotnet@v4` 安装 **.NET SDK 8.0.x**。
- 步骤与精确命令（所有 `run` 步骤使用 PowerShell）：

  | 步骤 | 动作 / 命令 |
  |---|---|
  | 检出 | `actions/checkout@v4` |
  | 安装 .NET | `actions/setup-dotnet@v4`（`dotnet-version: '8.0.x'`） |
  | 查看 SDK | `dotnet --list-sdks` |
  | 运行测试 | `dotnet test pc-sender/LAN-Speaker.sln -c Release` |
  | 发布单文件 exe | `dotnet publish pc-sender/LAN-Speaker/LAN-Speaker.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o pc-sender/publish/win-x64` |
  | 校验产物 | 检查 `pc-sender/publish/win-x64/LAN-Speaker.exe` 存在且非空 |
  | 上传 exe | `actions/upload-artifact@v4`：`name: LAN-Speaker-win-x64`，`path: pc-sender/publish/win-x64/LAN-Speaker.exe`，`if-no-files-found: error`，保留 14 天 |

- 产物为 **win-x64 自包含单文件**（`--self-contained true` + `PublishSingleFile` + `IncludeNativeLibrariesForSelfExtract`），目标机器无需预装 .NET 8 运行时。
- 测试失败会阻止 exe 上传。

### 14.3 Action 版本固定

按需求只使用以下已固定主版本（未使用任何其他未固定的 Action 主版本，也未使用第三方 Secrets）：

- `actions/checkout@v4`
- `actions/setup-java@v4`
- `gradle/actions/setup-gradle@v4`
- `actions/setup-dotnet@v4`
- `actions/upload-artifact@v4`

> CI 是标准构建环境：本地工具链版本不一致时，以 CI 结果为准。Android 的 Gradle 8.9 由工作流显式安装，因此仓库不需要也不应添加 `gradlew` / `gradle-wrapper.jar`。

---

## 15 本地开发与测试

> 提示：日常只想拿到可安装的 exe/apk，直接走 [§7 快速开始](#7-快速开始) 的 GitHub Actions 即可；本地构建仅用于开发调试。CI 是标准构建与验收环境。

### 15.1 Windows 发送端（.NET 8）

**环境**：Windows 10/11、[.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)。

```powershell
# 运行全部 xUnit 测试（与 CI 相同的解决方案级测试）
dotnet test pc-sender/LAN-Speaker.sln

# Release 配置测试（与 CI 一致）
dotnet test pc-sender/LAN-Speaker.sln -c Release

# 直接运行 WPF 应用
dotnet run --project pc-sender/LAN-Speaker/LAN-Speaker.csproj

# 本地发布单文件 exe（与 CI 相同参数），输出到 pc-sender/publish/win-x64/
dotnet publish pc-sender/LAN-Speaker/LAN-Speaker.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o pc-sender/publish/win-x64
```

- 测试使用 xUnit，并直接加载仓库根目录的 `docs/test-vectors.json`（项目文件已配置复制到测试输出目录）；无需手工复制向量。
- 本地发布输出目录 `pc-sender/publish/` 已在 `.gitignore` 中忽略。
- 解决方案包含应用项目 `pc-sender/LAN-Speaker/LAN-Speaker.csproj`（`AssemblyName` 为 `LAN-Speaker`，`net8.0-windows`，WPF）与测试项目 `pc-sender/LanSpeaker.Tests/LanSpeaker.Tests.csproj`。

### 15.2 Android 接收端（Kotlin，无 Gradle Wrapper）

**环境**：

- **JDK 17**（`JAVA_HOME` 指向 JDK 17；CI 使用 Temurin 17）；
- **Android SDK**：安装 Platform 34、Build-Tools，并设置 `ANDROID_HOME` / `ANDROID_SDK_ROOT`，或在 `android-receiver/local.properties` 中写入 `sdk.dir=...`（该文件被 `.gitignore` 忽略）；
- **Gradle 8.9**：仓库**故意不包含** `gradlew` 与 `gradle-wrapper.jar`，请从 [gradle.org/releases](https://gradle.org/releases/) 安装 Gradle 8.9 并确保 `gradle` 命令在 `PATH` 中。

在 `android-receiver/` 目录下执行（与 CI 相同的命令）：

```powershell
cd android-receiver

# 运行纯 JVM 单元测试
gradle testDebugUnitTest --no-daemon --stacktrace

# 构建 Debug APK
gradle assembleDebug --no-daemon --stacktrace
```

- APK 输出位置：`android-receiver/app/build/outputs/apk/debug/app-debug.apk`（即 `android-receiver/` 目录下的 `app/build/outputs/apk/debug/app-debug.apk`，与 CI 上传路径一致）。
- 有 `adb` 时可在 `android-receiver/` 目录下直接安装：`adb install -r app/build/outputs/apk/debug/app-debug.apk`。
- **请勿执行 `./gradlew` 或 `.\gradlew.bat`**，仓库中不存在 Wrapper；所有文档与 CI 都使用显式安装的 Gradle 8.9。
- Android 工具链版本：AGP 8.7.2、Kotlin 2.1.0、Gradle 8.9、JDK 17；compileSdk/targetSdk 34、minSdk 26。
- 若本地没有 Android SDK/JDK 17，不必强行本地构建：直接使用 GitHub Actions 的产物即可。

### 15.3 测试向量与协议演进

```powershell
# 重新生成 docs/test-vectors.json（Python 3）
python tools/generate_test_vectors.py
```

- 生成脚本与 `docs/protocol.md` 的常量表一一对应；**不要手工编辑** `docs/test-vectors.json`。
- 当前协议版本为 **v1（已冻结）**：不兼容变更必须提升协议版本，并同步更新 `docs/protocol.md`、生成脚本、测试向量与两端拒绝规则。
- 两端测试都必须直接读取仓库中的向量文件，不得复制/缓存过期副本。

---

## 16 测试覆盖

### 16.1 黄金向量（两端共同）

两端测试都直接读取仓库 `docs/test-vectors.json`，并与 `docs/protocol.md` 的常量逐项比对：

| 向量区块 | 内容 | PC 测试 | Android 测试 |
|---|---|---|---|
| `constants` | 端口、采样率、声道、魔法、头长度、flags、三模式参数、发现/控制/NACK 时序 | `ProtocolConstantsTests`（逐字段比对 + 派生值校验） | `ProtocolConstantsTest` |
| `audioPackets`（5 个） | 5 个音频包逐字节解析/重建；拒绝错误 magic/version/mode/format/长度/保留 flags | `AudioPacketTests` | `AudioPacketTest` |
| `nackPackets`（2 个） | 单/多序列 NACK 逐字节解析/重建；拒绝错误 count/长度/版本/mode/reserved | `NackPacketTests` | `NackPacketTest` |
| `discoveryMessages`（3 条） | `discover` / `announce`（listening、streaming）字段与紧凑单行 JSON | `DiscoveryMessageTests` | `DiscoveryCodecTest` |
| `controlMessages`（9 条） | 9 类控制消息解析、字段校验、重建与严格错误处理 | `ControlMessageTests` | `ControlCodecTest` |

### 16.2 Windows 发送端（xUnit：14 个测试类，272 个 `[Fact]`/`[Theory]` 声明，展开后共 448 个测试用例）

- **协议与编码**（`ProtocolConstantsTests`、`AudioPacketTests`、`NackPacketTests`、`ControlMessageTests`、`DiscoveryMessageTests`）：向量逐字节校验、错误拒绝、未知字段忽略、4096 字节行长上限、非法 JSON/UTF-8/BOM、必填字段与类型校验等。
- **音频与发送节奏**（`AudioEncodingTests`，22）：PCM16/Float32 大端编码与饱和/负零处理、增益 0–200% 与静音、静音标志判定、Packetizer 三模式组包、发送序号回绕、`SendCursor` 启动/暂停/恢复/切换失败保持序列等。
- **音乐模式重传**（`RetransmitRingTests`，17）：600 ms / 30 包窗口与淘汰、重传包保留原字段并置 `RETRANSMIT`、重传包不入环、重复 NACK 可重发、错误 session/mode 忽略、最多 64 个序列号、静音包可重传等。
- **控制状态机**（`SenderControlStateTests`，48）：握手（sessionId 校验、版本不符、`busy`、超时）、1 s 心跳、5 s 空闲超时、PC/Android 双向 `setMode`/`modeChanged`、同时切换竞争、2 s 超时 `bye("modeSwitchTimeout")`、`bye`/`error`/协议错误处理、旧模式 `stats` 忽略等。
- **设备发现与注册表**（`DeviceRegistryTests`，11）：以来源 IP 为设备 IP、按 `deviceId` 去重刷新、7 s 过期、排序、并发安全、非法 `announce` 拒绝。
- **NDJSON 分帧**（`NdjsonLineReaderTests`，15）：`\n`/`\r\n`/混合结尾、4096 字节边界、超长行、任意分块、取消、EOF 残行。
- **音频采集**（`AudioCaptureTests`，26）：WASAPI 格式识别（float/PCM、Extensible）、8/16/24/32 位与单声道/多声道转换、44.1 kHz → 48 kHz 重采样、有界队列丢弃计数、管线健壮性等。
- **网络与辅助**（`NetworkingHelperTests`，27）：设备 ID 持久化/回退、定向广播计算、IPv4 校验与目标解析、码率计算、三模式发包节奏与无漂移、精确等待器/高精度计时器。
- **界面文案与单位格式**（`UiTextTests`，15）：模式名称与设备状态的中文文案、发送码率/毫秒/字节/计数格式、数据新鲜度与过期提示。
- **连接主按钮/阶段状态**（`UiConnectionStateTests`，15）：Idle 阶段的预连接尝试（`CanDisconnect=true`）显示「取消连接」并走断开路径；连接/握手中取消、已连接/切换中断开、取消/断开进行中的文案与禁用状态；`EffectivePhase` 将预连接尝试视为「正在连接」。
- `TestVectors.cs` 提供向量加载与强类型数据模型；`LanSpeaker.Tests.csproj` 通过 `CopyToOutputDirectory` 链接仓库 `docs/test-vectors.json`。

### 16.3 Android 接收端（纯 JVM JUnit 4：12 个测试类，79 个 `@Test` 用例）

- **协议与常量**（`ProtocolConstantsTest`、`AudioPacketTest`、`NackPacketTest`、`ControlCodecTest`、`DiscoveryCodecTest`）：与向量逐字节/逐字段校验（用 `org.json` 交叉验证）、非法输入拒绝、构建器参数校验等。
- **Jitter Buffer 三模式**（`JitterBufferModesTest`，13）：三模式预缓冲目标、乱序重排、缺失隐藏、迟到原包恢复、播放头越过后丢弃/重复包忽略、欠载重缓冲与基线重建、各模式溢出裁剪与播放头推进、32 位序列号回绕、错误模式包忽略、注入时钟驱动、平滑抖动估计，以及跨模式一致性用例（三模式下的重排/恢复、隐藏/欠载行为一致）。
- **均衡模式自适应水位**（`JitterBufferBalancedTest`，2）：欠载后上调目标、平稳后回落（限制在 50–80 ms）；持续抖动时上调到上界。
- **音乐模式 NACK**（`JitterBufferNackTest`，8）：发现空洞立即 NACK、最多 3 次与重试退避、仅窗口内请求、恢复后取消后续重试、未恢复空洞按序隐藏、发送失败不计入已发 NACK、low/balanced 不发 NACK、600 ms 窗口过期与播放头越过后停止请求。
- **字节序/指标/序列号**（`PcmEndianTest`，6；`PlaybackMetricsTest`，3；`SequenceMathTest`，4）：向量负载大端→本机字节序、静音负载、FLOAT32 到 AudioTrack `float[]` 的逐位转换、播放状态/延迟/舍入、序列号回绕比较。
- **熄屏自动音乐模式**（`ScreenModeCoordinatorTest`，10）：锁屏切音乐、亮屏恢复、已音乐/已禁用/切换中不重复请求、亮屏时切换仍在途的延迟重试、锁屏期间用户/PC 改模式不覆盖、失败回滚、会话结束时恢复用户所选模式。
- 测试资源通过 `app/build.gradle.kts` 中 `sourceSets.test.resources.srcDir("../../docs")` 直接指向仓库 `docs/`，不复制向量。
- **范围说明**：JVM 单测覆盖纯 Kotlin 的协议 codec、Jitter Buffer、字节序、序列号与指标；`ReceiverService`、`ReceiverRuntime`、Socket 绑定、`AudioTrack`、通知与权限流程依赖 Android 框架/设备，CI 不运行仪器测试或设备测试，需在真机上按 [§8](#8-windows-端使用)–[§10](#10-连接步骤与模式选择) 验证。

### 16.4 防火墙脚本（`scripts/allow-firewall.ps1`）

- **语法**：在 **Windows PowerShell 5.1** 与 **PowerShell 7** 下用 `[System.Management.Automation.Language.Parser]::ParseFile` 验证均为 0 错误；脚本采用 UTF-8（带 BOM）+ CRLF，确保 Windows PowerShell 5.1 正确读取中文。
- **帮助与参数**：`Get-Help` 可正常显示注释帮助；无效 `-Profile`、缺失/非 `.exe` 的 `-ExePath` 等在请求 UAC 之前即以中文报错并返回退出码 2（已实测，不触发提权或防火墙变更）。
- **辅助逻辑**：通过测试夹具验证了 `-Profile` 解析/去重/冲突校验、`LAN-Speaker.exe` 多候选自动定位与“最近修改”选择、显式路径解析、参数引用（含空格路径）、以及 6 条端口规则 + 2 条程序规则名称的一致性。
- **规则绑定**：使用 `-WhatIf` 探针对 `New-NetFirewallRule` 的 `Direction`/`Action`/`Protocol`/`Profile`/`Enabled='True'`/`Program`/`Group`/`Description`/`Confirm=$false` 参数绑定做了只读校验（未写入任何真实规则）。
- **CI 不执行真实防火墙变更**：脚本需要管理员权限且会修改系统防火墙状态，实际创建/删除规则需在 Windows 本机以管理员身份运行验证（`-Remove` 可一键撤销本脚本创建的 8 条规则）。

### 16.5 覆盖边界

- 协议层与 Jitter Buffer 行为有充分的自动化覆盖；真实 Wi-Fi 丢包、Android 音频输出延迟、厂商省电策略、防火墙规则实际生效情况属于环境相关行为，无法由单元测试完全覆盖，需要真机/真实网络验证。
- 仓库没有 PC ↔ Android 真机的端到端自动化联调测试；CI 只运行两端单元测试、构建产物并上传 Artifact，不启动设备、不执行防火墙脚本。

---

## 17 故障排查

> 排查顺序建议：先确认**同一网络**与**防火墙**（最常见），再确认 **Android 服务是否在运行/未被系统杀掉**，然后看两端**诊断指标**与**事件日志**。

### 17.1 找不到设备 / 无法连接

| 现象 | 可能原因 | 处理 |
|---|---|---|
| PC 的「接收设备」列表一直是空的 | Windows 网络配置文件是“公用”，防火墙阻止了发现回包；或路由器开启 AP 隔离；或 Android 服务没启动 | 运行防火墙脚本（默认仅 Private/Domain）；把网络改为“专用”；关闭路由器 AP 隔离/访客网络；确认 Android 通知栏显示服务运行；直接用 Android 界面显示的 IP 手动连接。若列表区显示“自动发现不可用”，说明 PC 侧发现套接字未能启动（多为 UDP 绑定失败），此时手动输入 IP 仍可连接 |
| 列表里能看到设备但状态显示「占用中」 | 该 Android 已连接另一台 PC（`streaming`） | 断开另一台 PC，或在 Android 停止后重启接收服务；每个 Android 同时只服务一个发送端 |
| 手动 IP 连接超时（「正在连接」→ 连接异常） | IP 填错/设备 IP 变了；防火墙未放行 TCP 47821；不在同一子网；Android 服务未监听 | 在 Android 界面重新确认 IP；`ping <AndroidIP>`；`Test-NetConnection <AndroidIP> -Port 47821`；检查 `Get-NetConnectionProfile` 与防火墙规则；确认服务状态为监听 |
| 连接被拒绝 / 立即断开并提示 `busy` | 已有其他发送端会话 | 停止旧的发送端或重启 Android 接收服务 |
| 握手超时（PC 主界面提示连接异常；调试面板日志显示 `Handshake timed out: no valid helloAck within 3000 ms. Disconnected.`） | TCP 连上了但 3 s 内没有合法 `helloAck`；网络极不稳定或端口被中间设备劫持 | 重试；确认两端使用同一版协议 v1 产物；检查 PC 端调试面板的运行日志与 Android 通知/界面错误 |
| 连接成功但几秒后自动断开（PC 主界面提示连接异常；调试面板日志显示 `Control connection timed out: no valid message from the receiver for 5000 ms. Disconnected.`） | 控制通道 5 s 空闲超时；Wi-Fi 休眠/AP 隔离/VPN 导致包丢失；Android 服务被系统杀掉 | 关闭 Android 电池优化、保持 Wi-Fi；检查 VPN；查看 Android 是否仍在前台服务运行 |
| 两台设备在不同子网（如 192.168.1.x 与 192.168.2.x） | 路由器/中继隔离或访客网络 | 连接到同一主网络/同一网段；跨子网时广播不可达，手动 IP 也需路由与防火墙放行 |
| PC 或 Android 开着 VPN | VPN 接管路由，局域网直连/广播失败 | 关闭 VPN 或设置局域网分流后再试 |

### 17.2 能连上但没声音 / 声音异常

| 现象 | 可能原因 | 处理 |
|---|---|---|
| 连上了，但 Android 没声音 | Android 媒体音量或 `本机音量` 为 0/静音；音频输出到了蓝牙耳机；PC 没有声音在播放；PC 输出设备/增益/静音设置不对；WASAPI Loopback 未捕获到音频 | 调高 Android 媒体音量与 `本机音量` 并检查蓝牙连接；在 PC 播放一段有声音的内容；检查 PC 端「声音」卡片的播放设备、「音量增益」不为 0、「静音」未打开；在调试面板查看 `playing`、`bufferMs` 与捕获状态 |
| PC 的「声音」卡片显示“无法捕获电脑声音，请检查播放设备”（或下拉框显示“未找到播放设备”） | 未选择输出设备；所选设备被拔出/禁用；WASAPI 打开失败；捕获在连接时未启动 | 查看「声音」卡片状态（悬停可看底层错误）与调试面板运行日志（如 `Could not open ...`、`Audio capture stopped ...`）；连接中在下拉框重新选择设备会重启捕获；点击刷新按钮重新枚举设备；若确实无设备，连接仍会保持并发送静音保活包，接上设备后选择它即可 |
| Android 显示 `音频输出初始化失败，正在重试…` 或 `音频输出异常，正在恢复…` | `AudioTrack` 初始化/写入失败（输出设备被占用、系统音频服务异常、声道/格式不受支持等） | 检查系统媒体音量与蓝牙/耳机连接；停止后重新开启监听；仍失败可重启设备；确认 APK 与系统版本匹配（Android 8.0+） |
| PC 播放了但两边指标像“在发送”，听不到 | Android 播放器未启动/被系统限制；`underruns` 持续增长；模式/格式不匹配 | 看 `playing` 是否 `Playing`、`underruns` 是否增长；重启接收服务；检查两端版本一致 |
| 声音断断续续、爆音 | Wi-Fi 抖动/丢包；缓冲目标太低；Android 省电限制；PC 负载高 | 看 `jitterMs`、`underruns`、`packetsLost`/`packetsRecovered`；改用均衡/音乐模式；切 5 GHz 或靠近路由器；关闭 Android 电池优化；关闭 PC 上占用网络的程序 |
| 低延迟模式经常卡顿 | 20 ms 左右缓冲对 Wi-Fi 抖动容忍度低 | 改用均衡模式；或改善 Wi-Fi 环境 |
| 音乐模式偶发爆音 | 丢包超出 600 ms 重传窗口或重试 3 次仍失败 | 看 `packetsLost` 与 `packetsRecovered` 差值及本地 NACK/重传计数；改善 Wi-Fi；仍不行时降低网络拥塞 |
| `packetsLost` 增长但 `packetsRecovered` 不增长/`nackRequests` 为 0 | 非音乐模式本就不发 NACK；或当前模式不是音乐；或 Android 未收到 NACK 回传（防火墙程序规则缺失） | 音乐模式才会重传；确认 PC 已运行防火墙脚本并在 Private/Domain 网络；查 PC 本地 NACK 计数是否增长 |
| 电脑切了默认播放设备后没声音 | 发送端捕获的是「声音」卡片中选中的播放设备（启动时默认选中当时的系统默认设备），不会自动跟随之后的系统默认设备切换 | 在 PC 的「声音」卡片播放设备下拉框中选择新的播放设备（连接中切换会自动重启捕获）；或点击刷新按钮后重新选择；确认新设备正在播放 |
| 某些应用（如受 DRM 保护的内容/独占模式音频）没有声音 | WASAPI Loopback 无法捕获受保护内容或独占模式输出 | 改用共享模式播放；这是系统音频回环的限制，不是网络问题 |
| PC 没有可用播放设备 | 没有任何活动的音频输出端点；「声音」卡片的下拉框显示“未找到播放设备” | 插入/启用一个播放设备（扬声器/耳机/HDMI/虚拟声卡）；在 PC 上点击刷新按钮或重启发送端后选择设备。没有捕获设备时仍可连接，但只会发送静音保活包 |

### 17.3 Android 权限与后台

| 现象 | 可能原因 | 处理 |
|---|---|---|
| 无法安装 APK | 未允许“安装未知应用”；Play Protect 拦截 | 设置 → 应用 → 特殊应用权限 → 安装未知应用，为文件管理器/浏览器授权；Play Protect 选“仍要安装” |
| 收不到通知/通知栏没有操作按钮 | Android 13+ 未授予通知权限（应用仍会正常监听与播放） | 在应用提示条点 `打开通知设置`，或系统设置 → 应用 → LAN-Speaker 接收端 → 通知 → 允许；重新打开应用按提示授权 |
| 息屏/切后台一会儿就断 | 电池优化/厂商后台限制杀掉前台服务；Wi-Fi 休眠 | 设置 → 电池 → 电池优化 → LAN-Speaker → 不优化/无限制；关闭“休眠时保持 WLAN 连接”相关省电策略；部分厂商还需允许自启动/后台活动；保持充电 |
| Android 14 上服务启动失败/立即停止（界面显示 `无法启动前台服务：…` 或 `启动监听失败：…`） | 从后台启动受限；系统拒绝前台服务；通知权限/前台服务类型异常；端口被占用 | 从应用界面（前台）点击 `开启监听`；确认应用已声明 `mediaPlayback` 前台服务类型并已授予通知权限；查看界面错误文本；更新到仓库最新构建 |
| 服务被系统/任务清理杀掉 | 厂商省电策略或系统回收；用户强制停止应用 | 加入电池优化白名单；关闭“如果应用未使用则暂停应用活动”；不要强制停止；服务为 `START_STICKY`，被系统回收后若条件允许会尝试恢复监听，但无法保证；重新打开应用启动服务 |
| 多个发送端争用 | Android 同时只接受一个活动发送端，第二个会收到 `busy` | 只保留一个 PC 发送端连接；停止其他会话 |
| 端口被占用导致服务无法启动（界面显示 `启动监听失败：无法绑定端口 47821：…`） | 其他应用占用了 UDP 47820 / TCP 47821 / UDP 47822 | 关闭占用端口的应用（或重启设备）；查看界面错误文本；一般极少见 |

### 17.4 防火墙脚本相关问题

| 现象 | 处理 |
|---|---|
| 脚本提示“未获得管理员权限” | 在 UAC 提示中选“是”；或右键 PowerShell“以管理员身份运行”后直接执行 `.\scripts\allow-firewall.ps1` |
| 脚本提示未找到 `LAN-Speaker.exe`，只创建了端口规则 | 先下载/构建 exe，再运行脚本；或加 `-ExePath "完整路径"` 重新运行 |
| 规则创建了但仍连不上 | 检查 Windows 网络配置文件是否为“专用/域”（`Get-NetConnectionProfile`）；若为“公用”，把网络改为专用或运行 `-Profile Private,Public`；确认脚本未因组策略/第三方防火墙失效；查看 `Get-NetFirewallRule -Group 'LAN-Speaker'` 是否 Enabled |
| 想撤销脚本的改动 | `powershell -ExecutionPolicy Bypass -File .\scripts\allow-firewall.ps1 -Remove`（删除本脚本创建的 8 条规则，不影响其他规则） |
| 移动了 exe 后规则看似还在但不生效 | 程序规则按路径匹配；重新运行脚本（自动重新定位）或用 `-ExePath` 指定新路径 |
| 组策略/公司电脑不允许创建本地防火墙规则 | 联系管理员按相同端口/程序放行；或使用不受管策略的私有设备 |
| 移动热点场景（PC 开热点给 Android） | PC 网络配置文件可能为“公用”；将热点网络设为专用，或显式 `-Profile Private,Public`；确认 Android 获得的网关/子网可达 PC |

### 17.5 构建与产物

| 现象 | 处理 |
|---|---|
| Actions 没有自动运行 | 确认工作流文件已推送；仓库 Settings → Actions → General 允许 Actions；在 Actions 页手动 Run workflow（`workflow_dispatch`） |
| 下载的 artifact 打不开/不是 exe/apk | Artifact 是 zip，请先解压；在解压目录中查找 `LAN-Speaker.exe` 或 `app-debug.apk` |
| Artifact 链接失效 | 产物保留 14 天（测试报告 7 天）；重新 push 或手动 Run workflow 重新生成 |
| Android 工作流失败 | 查看 Actions 日志；常见为 Gradle/AGP/Kotlin/JDK 版本或依赖解析、单元测试失败、Android SDK 平台缺失；仓库无 wrapper 属正常，工作流用 Gradle 8.9 |
| PC 工作流失败 | 查看 Actions 日志；常见为测试失败、NuGet 恢复失败、发布路径/项目名不匹配；确保使用仓库中的 `pc-sender/LAN-Speaker.sln` 与上述路径 |
| `dotnet` / `gradle` 找不到 | 本地开发需自行安装 .NET 8 SDK / JDK 17 / Android SDK / Gradle 8.9；不想配置环境就直接用 Actions 产物 |
| 本地 Android 构建报 `SDK location not found` | 设置 `ANDROID_HOME` 或创建 `android-receiver/local.properties` 写入 `sdk.dir=...`；安装 Platform 34 与 Build-Tools |
| 本地 Android 构建报 JDK 版本错误 | 使用 JDK 17，并确保 `JAVA_HOME` 指向 JDK 17（CI 使用 Temurin 17）；不要混用 JDK 8/11 等旧版本 |
| exe 被 SmartScreen/杀毒拦截 | 更多信息 → 仍要运行；右键属性“解除锁定”；将 exe 放到固定目录并加入安全软件白名单；从源码自行构建以确认来源 |
| 端口测试 | `Test-NetConnection <AndroidIP> -Port 47821` 应成功；`ping <AndroidIP>` 验证连通性；`Get-NetConnectionProfile` 查看 Windows 网络配置文件 |

---

## 18 安全与已知限制

### 18.1 安全模型

- **仅限受信任的局域网**。协议 v1 **没有认证、加密或完整性保护**：发现、控制 JSON、PCM 音频与 NACK 全部明文传输；任何能访问该局域网的主机都可以：
  - 发送 `discover` 并触发 Android 的 `announce`（获取设备名/IP/状态）；
  - 尝试连接 TCP 47821（若已有会话会收到 `busy`；若空闲则可建立自己的会话）；
  - 观察到 UDP 音频流量（无压缩 PCM）。
- 因此不要在公司访客网络、公共 Wi-Fi、宿舍/合租等不可信网络中使用；也不要在连接期间传输敏感内容。
- 接收端会做基本的会话归属校验（音频只接受来自当前控制对端 IP 且 `sessionId`/模式/格式/长度匹配的包；NACK 只接受当前会话对端；PC 只接受当前控制对端的 NACK），但这**不能替代加密与认证**，不能防御局域网内的主动攻击者。
- 防火墙脚本默认仅放行 **Private / Domain** 配置文件；使用 `-Profile Public` 或 `-Profile Any` 会把规则扩展到公用网络，请自行确认网络环境可信。脚本不会关闭防火墙，也不会创建“允许所有程序/所有端口”的规则。
- 运行发送端不需要管理员权限；仅防火墙脚本需要 UAC 提权。脚本只删除/重建名称完全等于其固定规则名的规则，不会改动其他防火墙规则。

### 18.2 功能与协议限制

- **单向音频**：只支持 PC → Android；Android 端不采集麦克风，也不回传音频。
- **单发送端**：一个 Android 接收端同一时间只服务一个 PC 发送端；不支持多 PC 混音或一个 PC 同时连多个 Android（多房间/多设备需分别手动连接，且没有时钟同步）。
- **平台限制**：发送端仅 Windows 11 x64（发布产物为 win-x64）；接收端仅 Android 8.0+（API 26+）；不支持 iOS / macOS / Linux / 浏览器。
- **固定格式**：48 kHz、2 声道；不支持其他采样率/声道；PC 端负责重采样到 48 kHz，Android 端按 48 kHz 播放（系统/硬件可能再做一次重采样）。
- **无压缩**：音频不做压缩/编码；低延迟/均衡负载约 1.536 Mbps，音乐约 3.072 Mbps（不含 UDP/IP 头与重传），占用 Wi-Fi 带宽明显；音乐模式 7708 字节的包可能被 IP 分片，对劣质 Wi-Fi 更敏感。
- **延迟是估算**：`latencyMs` 只是接收端排队延迟估算（Jitter Buffer + `AudioTrack.getLatency()`），不含网络单向延迟、PC 捕获/重采样与设备输出延迟；没有跨设备时钟同步；不同设备/网络下实际听感延迟会不同。低延迟模式的设计目标是把接收端缓冲压到约 20 ms，但不构成硬实时保证。
- **重传窗口有限**：音乐模式只保留 600 ms 历史，最多请求 3 次、单次 NACK 最多 64 个序列号；更长时间的断网/拥塞会导致隐藏与听感缺失。
- **WASAPI Loopback 限制**：只能捕获所选/默认播放设备的共享模式混音；受 DRM 保护的内容、独占模式（WASAPI Exclusive）输出可能无法捕获（表现为静音）；PC 没有活动播放设备时无音频可捕获（但仍会发送静音保活包）。
- **Android 后台限制**：前台服务 + WakeLock/WifiLock/MulticastLock 只能尽量保活；不同厂商的省电策略、用户手动强制停止/划掉任务、Android 14 的前台服务与通知权限规则仍可能中断服务。
- **Debug APK**：`app-debug.apk` 为 Debug 签名/可调试构建，适合个人安装测试；不是发布签名，不提供应用商店分发、自动更新或安全更新承诺。
- **单协议版本**：当前只支持 v1；两端协议版本不一致会拒绝连接（`unsupportedVersion`）。
- **持久化范围有限**：PC 端只持久化设备 ID 与机器名（模式、增益、静音、目标地址每次启动重置为 Balanced、100%、未静音）；Android 端只持久化所选模式、本机音量与设备 ID，不保存已连接电脑或其他配置。
- **CI 构建依赖外部服务**：构建依赖 GitHub Actions、NuGet、Gradle 插件门户与 Android SDK 镜像；离线环境无法复现 CI。

---

## 19 参考文档

| 文档 | 内容 |
|---|---|
| [docs/protocol.md](docs/protocol.md) | **LAN-Speaker Protocol v1 规范（已冻结）**：常量、发现、控制、音频、NACK、Jitter Buffer 契约、错误处理、JSON Schema、变更策略 |
| [docs/test-vectors.json](docs/test-vectors.json) | 跨语言黄金测试向量（常量、5 个音频包、2 个 NACK、3 条发现消息、9 条控制消息） |
| [tools/generate_test_vectors.py](tools/generate_test_vectors.py) | 生成黄金向量的 Python 脚本 |
| [scripts/allow-firewall.ps1](scripts/allow-firewall.ps1) | Windows 防火墙一键放行/移除脚本（支持 `-Profile`、`-ExePath`、`-Remove`） |
| [.github/workflows/build-pc.yml](.github/workflows/build-pc.yml) | Windows 发送端 CI：测试 + 单文件 exe 发布 + Artifact 上传 |
| [.github/workflows/build-android.yml](.github/workflows/build-android.yml) | Android 接收端 CI：JVM 单元测试 + Debug APK 构建 + Artifact 上传 |
| [pc-sender/LAN-Speaker.sln](pc-sender/LAN-Speaker.sln) | Windows 发送端解决方案（应用 + xUnit 测试） |
| [pc-sender/LAN-Speaker/LAN-Speaker.csproj](pc-sender/LAN-Speaker/LAN-Speaker.csproj) | 发送端 WPF 应用项目（`net8.0-windows`，`AssemblyName=LAN-Speaker`） |
| [pc-sender/LanSpeaker.Tests/LanSpeaker.Tests.csproj](pc-sender/LanSpeaker.Tests/LanSpeaker.Tests.csproj) | 发送端 xUnit 测试项目 |
| [android-receiver/](android-receiver/) | Android 接收端工程（Kotlin + XML ViewBinding + Material 3；无 Gradle Wrapper） |

---

**协议版本**：LAN-Speaker Protocol **v1（Frozen）** · 文档与实现如与 [docs/protocol.md](docs/protocol.md) 有出入，以规范为准。
