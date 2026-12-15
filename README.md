# Hibiki

**把 Windows 11 正在播放的声音，通过局域网实时投送到 Android 设备的扬声器。**

*Windows 11 system audio → Android speaker over LAN.*

[![Build PC Sender](https://github.com/Serina765P/Hibiki/actions/workflows/build-pc.yml/badge.svg?branch=main)](https://github.com/Serina765P/Hibiki/actions/workflows/build-pc.yml)
[![Build Android Receiver](https://github.com/Serina765P/Hibiki/actions/workflows/build-android.yml/badge.svg?branch=main)](https://github.com/Serina765P/Hibiki/actions/workflows/build-android.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)

![Hibiki 主界面](docs/images/pc-main.png)

Hibiki 是一个开源的小工具，由 Windows 11 发送端（C# / .NET 8 / WPF）与 Android 接收端（Kotlin / Material 3）组成，通过仓库内冻结的 **Hibiki Protocol v1**（[docs/protocol.md](docs/protocol.md)）通信。电脑上正在播放的声音——浏览器、音乐播放器、视频、游戏等共享模式的系统混音——会从 Android 设备的扬声器播放出来，无需在手机上安装同样的应用。

> **安全边界**：协议面向**受信任的局域网**，没有认证、加密或完整性保护。不要在公共 Wi-Fi、访客网络或不可信网络中使用。详见[安全与已知限制](docs/security.md)。

## 特性

- **三种模式**：低延迟（5 ms 分包，约 20 ms 缓冲）、均衡（10 ms 分包，约 60 ms 缓冲，推荐默认）、音乐（20 ms 分包、Float32、约 320 ms 缓冲、支持 NACK 丢包重传）；任意一端可在会话中热切换。
- **Windows 发送端**：WASAPI Loopback 捕获所选播放设备的系统混音，重采样为 48 kHz 立体声后经 UDP 发送；独立调试面板（F12）展示实时指标与运行日志；托盘常驻；win-x64 自包含单文件，无需安装 .NET。
- **Android 接收端**：自动应答局域网发现、TCP 控制连接与 UDP 音频接收、三模式 Jitter Buffer、`AudioTrack` 播放；前台服务保活，锁屏时自动切换到大缓冲的音乐模式；无需 root，不依赖 Google Play 服务。
- **直接下载**：通过 GitHub Releases 获取 Windows 单文件 exe 与已签名的 Android APK；后续版本可直接覆盖升级（第一次从旧 debug 版本迁移除外）。
- **协议先行**：冻结的协议规范 + 跨语言黄金向量（[docs/test-vectors.json](docs/test-vectors.json)）同时验证 C# 与 Kotlin 两端。

## 快速开始

1. 打开 [Releases](https://github.com/Serina765P/Hibiki/releases)，下载最新的：
   - Windows：`Hibiki-<版本>-win-x64.exe`
   - Android：`Hibiki-<版本>-android.apk`
2. **Windows**：把 exe 放到固定目录运行；首次使用前以管理员身份运行仓库中的[防火墙放行脚本](scripts/allow-firewall.ps1)（或手动在 Windows 防火墙中放行 `Hibiki.exe` 与 TCP 47821、UDP 47820 / 47822）。exe 未做 Authenticode 签名，SmartScreen 可能提示“未知发布者”，可选“更多信息 → 仍要运行”；可用 Release 中的 `SHA256SUMS.txt` 校验文件。
3. **Android**：安装 APK（需允许“安装未知应用”），打开应用并允许通知权限，打开「开启监听」开关，记下界面显示的局域网 IP。
4. 让 PC 与 Android 连接同一个 Wi-Fi / 子网：PC 端等待「接收设备」列表出现设备（或手动输入 Android 的 IP），选择播放模式后点击「连接设备」。

> **从旧版本迁移**：旧的 `app-debug.apk`（以及更名前的 `LAN-Speaker` debug 版）与首个签名 Release 版的签名或包名不同，需要先卸载旧版一次。之后的 Release 版本共享同一发布密钥且 `versionCode` 递增，可直接覆盖升级。

## 模式一览

| 模式 | 分包时长 | 负载 | 缓冲目标（初始 / 范围） | NACK 重传 | 适用 |
|---|---:|---|---|---|---|
| 低延迟 `low` | 5 ms | PCM16BE | 20 ms / 15–25 ms | 否 | 游戏、视频、实时监听 |
| 均衡 `balanced` | 10 ms | PCM16BE | 60 ms / 50–80 ms | 否 | 日常听歌、看剧（默认） |
| 音乐 `music` | 20 ms | Float32BE | 320 ms / 300–400 ms | 是（600 ms 窗口） | 音乐欣赏、Wi-Fi 偶发丢包 |

三种模式均为 48000 Hz、2 声道；端到端延迟还包含捕获、传输与设备输出延迟，详见[使用指南](docs/usage.md)。

## 文档

- [文档索引](docs/index.md) · [GitHub Wiki 镜像](https://github.com/Serina765P/Hibiki/wiki)
- [使用指南](docs/usage.md)：模式对比、连接步骤、端口与网络、系统要求、诊断指标
- [Windows 发送端使用说明](docs/usage-windows.md) · [Android 接收端使用说明](docs/usage-android.md)
- [故障排查](docs/troubleshooting.md) · [安全与已知限制](docs/security.md)
- [协议规范 v1](docs/protocol.md)（已冻结）
- [开发与发布](docs/development.md)：项目结构、本地构建/测试、CI 与发布流程、签名说明

## 开发

需要 .NET 8 SDK（Windows 端）或 JDK 17 + Android SDK + Gradle 8.9（Android 端）；日常构建与发布由 GitHub Actions 完成。

```powershell
# Windows 发送端：运行全部 xUnit 测试
dotnet test pc-sender/Hibiki.sln -c Release

# Android 接收端：运行 JVM 单元测试（需 JDK 17 / Gradle 8.9 / Android SDK）
cd android-receiver
gradle testDebugUnitTest --no-daemon --stacktrace
```

贡献前请阅读 [AGENTS.md](AGENTS.md)（提交规范、构建测试与发布约定）与[开发文档](docs/development.md)。

## 许可证

[MIT](LICENSE) © 2026 Serina

第三方依赖：WPF-UI（MIT）、NAudio（MIT）、AndroidX / Material Components（Apache-2.0）。
