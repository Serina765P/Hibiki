# 开发与发布

本页面向开发者：项目结构、构建工作流、本地开发测试与发布流程。贡献前请先读仓库根目录的 [AGENTS.md](../AGENTS.md)。

## 项目结构

```text
Hibiki/
├── .github/workflows/
│   ├── build-android.yml        # push/手动：JDK 17 + Gradle 8.9 → JVM 单测 + Debug APK artifact
│   ├── build-pc.yml             # push/手动：.NET 8 → xUnit 测试 + 单文件 exe artifact
│   └── release.yml              # 推送 v* tag：两端测试 + 签名 Release APK + GitHub Release
├── docs/
│   ├── index.md                 # 文档索引
│   ├── usage.md                 # 模式、连接步骤、网络与系统要求、诊断指标
│   ├── usage-windows.md         # Windows 端使用说明
│   ├── usage-android.md         # Android 端使用说明
│   ├── troubleshooting.md       # 故障排查
│   ├── security.md              # 安全模型与已知限制
│   ├── development.md           # 本文件：结构、构建工作流、测试与发布
│   ├── protocol.md              # Hibiki Protocol v1 规范（已冻结）
│   ├── test-vectors.json        # 跨语言黄金测试向量（两端测试直接读取）
│   └── images/                  # 文档与 README 截图
├── tools/
│   └── generate_test_vectors.py # 生成 docs/test-vectors.json 的脚本
├── scripts/
│   └── allow-firewall.ps1       # Windows 防火墙一键放行/移除（管理员自提升、幂等）
├── pc-sender/
│   ├── Hibiki.sln          # 解决方案：应用 + 测试
│   ├── Hibiki/             # WPF 发送端（net8.0-windows，WinExe，AssemblyName=Hibiki）
│   │   ├── Hibiki.csproj    # net8.0-windows WPF；引用 NAudio 与 WPF-UI 4.3.0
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
│   └── Hibiki.Tests/        # xUnit 测试；通过 csproj 链接读取 docs/test-vectors.json
│       ├── Hibiki.Tests.csproj
│       ├── TestVectors.cs
│       └── *Tests.cs
├── android-receiver/            # Gradle 根工程（故意不含 Wrapper；CI 提供 Gradle 8.9）
│   ├── build.gradle.kts         # com.android.application 8.7.2 + kotlin.android 2.1.0
│   ├── settings.gradle.kts      # rootProject.name = "HibikiReceiver"; include(":app")
│   ├── gradle.properties
│   ├── .gitignore
│   └── app/
│       ├── build.gradle.kts     # applicationId=io.github.serina765p.hibiki；compileSdk/targetSdk 34、minSdk 26；ViewBinding；release 签名读取 ANDROID_KEYSTORE_* 环境变量
│       ├── proguard-rules.pro
│       └── src/
│           ├── main/
│           │   ├── AndroidManifest.xml
│           │   ├── java/io/github/serina765p/hibiki/
│           │   │   ├── protocol/ # 常量、音频/NACK 编解码、控制/发现 codec、NDJSON 行读取
│           │   │   ├── audio/    # JitterBuffer（三模式 + NACK）、AudioTrack 输出、AudioPipeline、字节序/指标
│           │   │   ├── service/  # 前台服务、ReceiverRuntime、发现应答、TCP 控制、UDP 音频、锁、通知
│           │   │   ├── ui/       # MainActivity（单屏控制面板）
│           │   │   └── util/     # 设备名/设备 ID、本机 IP、SharedPreferences
│           │   └── res/          # activity_main.xml、strings/colors/themes、图标与 drawable
│           └── test/java/io/github/serina765p/hibiki/  # 纯 JVM 单元测试（读取 docs/test-vectors.json）
├── .gitignore
├── AGENTS.md                    # 贡献者/Agent 约定（提交规范、构建测试、发布）
├── LICENSE                      # MIT
└── README.md
```

**被 `.gitignore` 忽略、不会提交的内容**：`pc-sender/publish/`、`**/bin/`、`**/obj/`、`android-receiver/.gradle/`、`android-receiver/**/build/`、`android-receiver/local.properties`、`*.apk`、`.dotnet/`、`docs` 之外的工具缓存等。因此构建产物只应通过 GitHub Actions 的 Artifacts 或 GitHub Releases 分发，不要尝试把 exe/apk 提交进仓库。

## 构建工作流

仓库在 `.github/workflows/` 下有三个工作流：

| 工作流 | 触发 | 需要 Secrets | 作用 |
|---|---|---|---|
| `build-pc.yml` | 任意分支 `push`、`workflow_dispatch` | 否 | 运行 xUnit 测试，发布 win-x64 单文件 exe 并上传 Artifact |
| `build-android.yml` | 任意分支 `push`、`workflow_dispatch` | 否 | 运行 JVM 单元测试，构建 Debug APK 并上传 Artifact |
| `release.yml` | 推送 `v*` tag | 是（Android 签名） | 两端测试与构建，创建 Windows exe + 已签名 Release APK + `SHA256SUMS.txt` 的 GitHub Release |

`build-pc.yml` 与 `build-android.yml` 的权限仅 `contents: read`，同一工作流同一分支的新运行会取消尚未完成的旧运行（`concurrency`），超时 30 分钟。

### Build Android Receiver（`.github/workflows/build-android.yml`）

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
  | 上传 APK | `actions/upload-artifact@v4`：`name: Hibiki-android-debug`，`path: android-receiver/app/build/outputs/apk/debug/app-debug.apk`，`if-no-files-found: error`，保留 14 天 |
  | 失败时上传测试报告 | `if: failure()`，`actions/upload-artifact@v4`：`name: Hibiki-android-test-reports`，上传 `app/build/reports/tests/` 与 `app/build/test-results/`，保留 7 天 |

- 构建版本：**AGP 8.7.2、Kotlin 2.1.0、Gradle 8.9、JDK 17**；`compileSdk = 34`、`targetSdk = 34`、`minSdk = 26`（具体以 `android-receiver/` 下 Gradle 文件为准）。
- 测试失败会阻止 APK 上传；此时 `Hibiki-android-test-reports` 可用于查看失败用例（HTML 报告 + JUnit XML）。
- Debug APK 使用运行器上临时生成的 debug 签名，仅用于开发调试；它不能与 Release 版互相覆盖安装。

### Build PC Sender（`.github/workflows/build-pc.yml`）

- 运行环境：`windows-latest`。
- 工具链：`actions/setup-dotnet@v4` 安装 **.NET SDK 8.0.x**。
- 步骤与精确命令（所有 `run` 步骤使用 PowerShell）：

  | 步骤 | 动作 / 命令 |
  |---|---|
  | 检出 | `actions/checkout@v4` |
  | 安装 .NET | `actions/setup-dotnet@v4`（`dotnet-version: '8.0.x'`） |
  | 查看 SDK | `dotnet --list-sdks` |
  | 运行测试 | `dotnet test pc-sender/Hibiki.sln -c Release` |
  | 发布单文件 exe | `dotnet publish pc-sender/Hibiki/Hibiki.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o pc-sender/publish/win-x64` |
  | 校验产物 | 检查 `pc-sender/publish/win-x64/Hibiki.exe` 存在且非空 |
  | 上传 exe | `actions/upload-artifact@v4`：`name: Hibiki-win-x64`，`path: pc-sender/publish/win-x64/Hibiki.exe`，`if-no-files-found: error`，保留 14 天 |

- 产物为 **win-x64 自包含单文件**（`--self-contained true` + `PublishSingleFile` + `IncludeNativeLibrariesForSelfExtract`），目标机器无需预装 .NET 8 运行时。
- 测试失败会阻止 exe 上传。

### Release（`.github/workflows/release.yml`）

- 触发条件：推送 `v*` tag（tag 由两个构建任务用 SemVer 正则校验，如 `v0.1.0-beta.1`、`v0.2.0`）。
- 三个任务：
  1. **Test and build Windows x64**：`dotnet test pc-sender/Hibiki.sln -c Release`，然后 `dotnet publish ... -p:Version=<去掉 v 的 tag>`，产出 `Hibiki-<version>-win-x64.exe`。
  2. **Test and build signed Android APK**：校验 4 个签名 Secret 存在，解码 `ANDROID_KEYSTORE_BASE64` 到 `$RUNNER_TEMP/hibiki-release.p12`，运行 `gradle testDebugUnitTest`，再运行 `gradle -PversionName=<version> -PversionCode=${{ github.run_number }} assembleRelease`，用 `apksigner verify --print-certs` 校验签名后产出 `Hibiki-<version>-android.apk`。
  3. **Publish GitHub pre-release**：下载两个 Artifact，生成 `SHA256SUMS.txt`，用 `gh release create` 创建 Release；版本号含 `-` 时加 `--prerelease`，否则为正式版。重复运行会改为 `gh release upload --clobber` 更新资产。
- 发布任务的权限为 `contents: write`；其余任务只有 `contents: read`。Release 只由受信任的 tag push 触发，不接收 fork PR 的 Secrets。

### Action 版本固定

只使用以下固定主版本的官方 Action（未使用任何第三方 Action）：

- `actions/checkout@v4`
- `actions/setup-java@v4`
- `gradle/actions/setup-gradle@v4`
- `actions/setup-dotnet@v4`
- `actions/upload-artifact@v4`
- `actions/download-artifact@v4`

> CI 是标准构建环境：本地工具链版本不一致时，以 CI 结果为准。Android 的 Gradle 8.9 由工作流显式安装，因此仓库不需要也不应添加 `gradlew` / `gradle-wrapper.jar`。

## 发布流程

1. 确认 `main` 上两个构建工作流均为绿色。
2. 按 [Semantic Versioning](https://semver.org/) 打并推送 tag。第一个 beta 版本为 `v0.1.0-beta.1`；后续 beta 递增 `beta.N`，正式版去掉后缀：

   ```powershell
   git tag -a v0.1.0-beta.1 -m "Hibiki v0.1.0-beta.1"
   git push origin v0.1.0-beta.1
   ```

3. `release.yml` 自动执行并创建 Release。Release 资产：
   - `Hibiki-<version>-win-x64.exe`（自包含单文件）
   - `Hibiki-<version>-android.apk`（Release 密钥签名、`versionCode` 为本次工作流运行序号）
   - `SHA256SUMS.txt`
4. 含 `-` 的版本号会自动标记为 pre-release。beta 阶段所有版本建议使用 `-beta.N` 后缀。
5. 版本号规则：tag 去掉前缀 `v` 即 `versionName`（`-p:Version` / `-PversionName`）；Android `versionCode` 取 Release 工作流的 `run_number`，单调递增，因此新 APK 可以直接覆盖旧版本安装。
6. 首次从旧版 debug 构建（或更名前的 `LAN-Speaker` debug 版）切换到签名 Release 版时，需要卸载旧版一次；之后都可以直接覆盖升级。

### 签名配置

- Gradle 从环境变量读取签名信息：`ANDROID_KEYSTORE_PATH`、`ANDROID_KEYSTORE_PASSWORD`、`ANDROID_KEY_ALIAS`、`ANDROID_KEY_PASSWORD`。缺少任一变量时，本地 `assembleRelease` 会产出未签名 APK（仅用于调试，不要分发）。
- GitHub 仓库 Secrets（Settings → Secrets and variables → Actions）：

  | Secret | 内容 |
  |---|---|
  | `ANDROID_KEYSTORE_BASE64` | 发布 keystore（PKCS12）的 Base64 |
  | `ANDROID_KEYSTORE_PASSWORD` | keystore 密码 |
  | `ANDROID_KEY_ALIAS` | 密钥别名（`release`） |
  | `ANDROID_KEY_PASSWORD` | 密钥密码 |

- **keystore 与凭据绝不提交到仓库**，只保存在离线备份位置；丢失后无法再生成同一签名的 APK，已安装用户将不得不卸载后才能安装用新密钥签名的版本。
- 当前发布证书：RSA 4096 / SHA256withRSA，有效期 30 年，`CN=Serina, O=Serina, L=Benxi, ST=Liaoning, C=CN`，alias 为 `release`。
- Windows exe 没有 Authenticode 代码签名；SmartScreen 可能提示“未知发布者”。用户可以核对 `SHA256SUMS.txt` 确认文件完整。



## 本地开发与测试

> 提示：只想拿到可安装的 exe/apk，请直接从 [Releases](https://github.com/Serina765P/Hibiki/releases) 下载；本地构建仅用于开发调试。CI 是标准构建与验收环境。

### Windows 发送端（.NET 8）

**环境**：Windows 10/11、[.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)。

```powershell
# 运行全部 xUnit 测试（与 CI 相同的解决方案级测试）
dotnet test pc-sender/Hibiki.sln

# Release 配置测试（与 CI 一致）
dotnet test pc-sender/Hibiki.sln -c Release

# 直接运行 WPF 应用
dotnet run --project pc-sender/Hibiki/Hibiki.csproj

# 本地发布单文件 exe（与 CI 相同参数），输出到 pc-sender/publish/win-x64/
dotnet publish pc-sender/Hibiki/Hibiki.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o pc-sender/publish/win-x64
```

- 测试使用 xUnit，并直接加载仓库中的 [docs/test-vectors.json](test-vectors.json)（项目文件已配置复制到测试输出目录）；无需手工复制向量。
- 本地发布输出目录 `pc-sender/publish/` 已在 `.gitignore` 中忽略。
- 解决方案包含应用项目 `pc-sender/Hibiki/Hibiki.csproj`（`AssemblyName` 为 `Hibiki`，`net8.0-windows`，WPF）与测试项目 `pc-sender/Hibiki.Tests/Hibiki.Tests.csproj`。

### Android 接收端（Kotlin，无 Gradle Wrapper）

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
- 本地构建已签名 Release APK（PowerShell 示例，keystore 路径与密码自行替换）：

  ```powershell
  $env:ANDROID_KEYSTORE_PATH = 'D:\keys\hibiki-release.p12'
  $env:ANDROID_KEYSTORE_PASSWORD = '<keystore password>'
  $env:ANDROID_KEY_ALIAS = 'release'
  $env:ANDROID_KEY_PASSWORD = '<key password>'
  gradle -PversionName=0.1.0-beta.1 -PversionCode=1 assembleRelease --no-daemon --stacktrace
  ```

  `ANDROID_KEYSTORE_PATH` 指向仓库外的 keystore 文件；不要把 keystore 或密码写进仓库、Gradle 文件或日志。

### 测试向量与协议演进

```powershell
# 在仓库根目录重新生成 docs/test-vectors.json（Python 3）
python tools/generate_test_vectors.py
```

- 生成脚本与 `protocol.md` 的常量表一一对应；**不要手工编辑** `docs/test-vectors.json`。
- 当前协议版本为 **v1（已冻结）**：不兼容变更必须提升协议版本，并同步更新 `protocol.md`、生成脚本、测试向量与两端拒绝规则。
- 两端测试都必须直接读取仓库中的向量文件，不得复制/缓存过期副本。

## 测试覆盖

### 黄金向量（两端共同）

两端测试都直接读取仓库 `docs/test-vectors.json`，并与 `protocol.md` 的常量逐项比对：

| 向量区块 | 内容 | PC 测试 | Android 测试 |
|---|---|---|---|
| `constants` | 端口、采样率、声道、魔法、头长度、flags、三模式参数、发现/控制/NACK 时序 | `ProtocolConstantsTests`（逐字段比对 + 派生值校验） | `ProtocolConstantsTest` |
| `audioPackets`（5 个） | 5 个音频包逐字节解析/重建；拒绝错误 magic/version/mode/format/长度/保留 flags | `AudioPacketTests` | `AudioPacketTest` |
| `nackPackets`（2 个） | 单/多序列 NACK 逐字节解析/重建；拒绝错误 count/长度/版本/mode/reserved | `NackPacketTests` | `NackPacketTest` |
| `discoveryMessages`（3 条） | `discover` / `announce`（listening、streaming）字段与紧凑单行 JSON | `DiscoveryMessageTests` | `DiscoveryCodecTest` |
| `controlMessages`（9 条） | 9 类控制消息解析、字段校验、重建与严格错误处理 | `ControlMessageTests` | `ControlCodecTest` |

### Windows 发送端（xUnit：14 个测试类，272 个 `[Fact]`/`[Theory]` 声明，展开后共 448 个测试用例）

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
- `TestVectors.cs` 提供向量加载与强类型数据模型；`Hibiki.Tests.csproj` 通过 `CopyToOutputDirectory` 链接仓库 `docs/test-vectors.json`。

### Android 接收端（纯 JVM JUnit 4：12 个测试类，79 个 `@Test` 用例）

- **协议与常量**（`ProtocolConstantsTest`、`AudioPacketTest`、`NackPacketTest`、`ControlCodecTest`、`DiscoveryCodecTest`）：与向量逐字节/逐字段校验（用 `org.json` 交叉验证）、非法输入拒绝、构建器参数校验等。
- **Jitter Buffer 三模式**（`JitterBufferModesTest`，13）：三模式预缓冲目标、乱序重排、缺失隐藏、迟到原包恢复、播放头越过后丢弃/重复包忽略、欠载重缓冲与基线重建、各模式溢出裁剪与播放头推进、32 位序列号回绕、错误模式包忽略、注入时钟驱动、平滑抖动估计，以及跨模式一致性用例（三模式下的重排/恢复、隐藏/欠载行为一致）。
- **均衡模式自适应水位**（`JitterBufferBalancedTest`，2）：欠载后上调目标、平稳后回落（限制在 50–80 ms）；持续抖动时上调到上界。
- **音乐模式 NACK**（`JitterBufferNackTest`，8）：发现空洞立即 NACK、最多 3 次与重试退避、仅窗口内请求、恢复后取消后续重试、未恢复空洞按序隐藏、发送失败不计入已发 NACK、low/balanced 不发 NACK、600 ms 窗口过期与播放头越过后停止请求。
- **字节序/指标/序列号**（`PcmEndianTest`，6；`PlaybackMetricsTest`，3；`SequenceMathTest`，4）：向量负载大端→本机字节序、静音负载、FLOAT32 到 AudioTrack `float[]` 的逐位转换、播放状态/延迟/舍入、序列号回绕比较。
- **熄屏自动音乐模式**（`ScreenModeCoordinatorTest`，10）：锁屏切音乐、亮屏恢复、已音乐/已禁用/切换中不重复请求、亮屏时切换仍在途的延迟重试、锁屏期间用户/PC 改模式不覆盖、失败回滚、会话结束时恢复用户所选模式。
- 测试资源通过 `app/build.gradle.kts` 中 `sourceSets.test.resources.srcDir("../../docs")` 直接指向仓库 `docs/`，不复制向量。
- **范围说明**：JVM 单测覆盖纯 Kotlin 的协议 codec、Jitter Buffer、字节序、序列号与指标；`ReceiverService`、`ReceiverRuntime`、Socket 绑定、`AudioTrack`、通知与权限流程依赖 Android 框架/设备，CI 不运行仪器测试或设备测试，需在真机上按 [Windows 发送端](usage-windows.md) 与 [使用指南](usage.md) 验证。

### 防火墙脚本（`scripts/allow-firewall.ps1`）

- **语法**：在 **Windows PowerShell 5.1** 与 **PowerShell 7** 下用 `[System.Management.Automation.Language.Parser]::ParseFile` 验证均为 0 错误；脚本采用 UTF-8（带 BOM）+ CRLF，确保 Windows PowerShell 5.1 正确读取中文。
- **帮助与参数**：`Get-Help` 可正常显示注释帮助；无效 `-Profile`、缺失/非 `.exe` 的 `-ExePath` 等在请求 UAC 之前即以中文报错并返回退出码 2（已实测，不触发提权或防火墙变更）。
- **辅助逻辑**：通过测试夹具验证了 `-Profile` 解析/去重/冲突校验、`Hibiki.exe` 多候选自动定位与“最近修改”选择、显式路径解析、参数引用（含空格路径）、以及 6 条端口规则 + 2 条程序规则名称的一致性。
- **规则绑定**：使用 `-WhatIf` 探针对 `New-NetFirewallRule` 的 `Direction`/`Action`/`Protocol`/`Profile`/`Enabled='True'`/`Program`/`Group`/`Description`/`Confirm=$false` 参数绑定做了只读校验（未写入任何真实规则）。
- **CI 不执行真实防火墙变更**：脚本需要管理员权限且会修改系统防火墙状态，实际创建/删除规则需在 Windows 本机以管理员身份运行验证（`-Remove` 可一键撤销本脚本创建的 8 条规则）。

### 覆盖边界

- 协议层与 Jitter Buffer 行为有充分的自动化覆盖；真实 Wi-Fi 丢包、Android 音频输出延迟、厂商省电策略、防火墙规则实际生效情况属于环境相关行为，无法由单元测试完全覆盖，需要真机/真实网络验证。
- 仓库没有 PC ↔ Android 真机的端到端自动化联调测试；CI 只运行两端单元测试、构建产物并上传 Artifact / 发布 Release，不启动设备、不执行防火墙脚本。
