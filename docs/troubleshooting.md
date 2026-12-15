# 故障排查

> 排查顺序建议：先确认**同一网络**与**防火墙**（最常见），再确认 **Android 服务是否在运行/未被系统杀掉**，然后看两端**诊断指标**与**事件日志**。

## 找不到设备 / 无法连接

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

## 能连上但没声音 / 声音异常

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

## Android 权限与后台

| 现象 | 可能原因 | 处理 |
|---|---|---|
| 无法安装 APK | 未允许“安装未知应用”；Play Protect 拦截 | 设置 → 应用 → 特殊应用权限 → 安装未知应用，为文件管理器/浏览器授权；Play Protect 选“仍要安装” |
| 收不到通知/通知栏没有操作按钮 | Android 13+ 未授予通知权限（应用仍会正常监听与播放） | 在应用提示条点 `打开通知设置`，或系统设置 → 应用 → Hibiki 接收端 → 通知 → 允许；重新打开应用按提示授权 |
| 息屏/切后台一会儿就断 | 电池优化/厂商后台限制杀掉前台服务；Wi-Fi 休眠 | 设置 → 电池 → 电池优化 → Hibiki → 不优化/无限制；关闭“休眠时保持 WLAN 连接”相关省电策略；部分厂商还需允许自启动/后台活动；保持充电 |
| Android 14 上服务启动失败/立即停止（界面显示 `无法启动前台服务：…` 或 `启动监听失败：…`） | 从后台启动受限；系统拒绝前台服务；通知权限/前台服务类型异常；端口被占用 | 从应用界面（前台）点击 `开启监听`；确认应用已声明 `mediaPlayback` 前台服务类型并已授予通知权限；查看界面错误文本；更新到仓库最新构建 |
| 服务被系统/任务清理杀掉 | 厂商省电策略或系统回收；用户强制停止应用 | 加入电池优化白名单；关闭“如果应用未使用则暂停应用活动”；不要强制停止；服务为 `START_STICKY`，被系统回收后若条件允许会尝试恢复监听，但无法保证；重新打开应用启动服务 |
| 多个发送端争用 | Android 同时只接受一个活动发送端，第二个会收到 `busy` | 只保留一个 PC 发送端连接；停止其他会话 |
| 端口被占用导致服务无法启动（界面显示 `启动监听失败：无法绑定端口 47821：…`） | 其他应用占用了 UDP 47820 / TCP 47821 / UDP 47822 | 关闭占用端口的应用（或重启设备）；查看界面错误文本；一般极少见 |

## 防火墙脚本相关问题

| 现象 | 处理 |
|---|---|
| 脚本提示“未获得管理员权限” | 在 UAC 提示中选“是”；或右键 PowerShell“以管理员身份运行”后直接执行 `.\scripts\allow-firewall.ps1` |
| 脚本提示未找到 `Hibiki.exe`，只创建了端口规则 | 先下载/构建 exe，再运行脚本；或加 `-ExePath "完整路径"` 重新运行 |
| 规则创建了但仍连不上 | 检查 Windows 网络配置文件是否为“专用/域”（`Get-NetConnectionProfile`）；若为“公用”，把网络改为专用或运行 `-Profile Private,Public`；确认脚本未因组策略/第三方防火墙失效；查看 `Get-NetFirewallRule -Group 'Hibiki'` 是否 Enabled |
| 想撤销脚本的改动 | `powershell -ExecutionPolicy Bypass -File .\scripts\allow-firewall.ps1 -Remove`（删除本脚本创建的 8 条规则，不影响其他规则） |
| 移动了 exe 后规则看似还在但不生效 | 程序规则按路径匹配；重新运行脚本（自动重新定位）或用 `-ExePath` 指定新路径 |
| 组策略/公司电脑不允许创建本地防火墙规则 | 联系管理员按相同端口/程序放行；或使用不受管策略的私有设备 |
| 移动热点场景（PC 开热点给 Android） | PC 网络配置文件可能为“公用”；将热点网络设为专用，或显式 `-Profile Private,Public`；确认 Android 获得的网关/子网可达 PC |

## 构建与产物

| 现象 | 处理 |
|---|---|
| Actions 没有自动运行 | 确认工作流文件已推送；仓库 Settings → Actions → General 允许 Actions；在 Actions 页手动 Run workflow（`workflow_dispatch`） |
| 下载的 artifact 打不开/不是 exe/apk | Artifact 是 zip，请先解压；在解压目录中查找 `Hibiki.exe` 或 `app-debug.apk` |
| Artifact 链接失效 | Artifact 产物保留 14 天（测试报告 7 天）；重新 push 或手动 Run workflow 重新生成，或直接从 Releases 下载正式发布的文件 |
| Android 工作流失败 | 查看 Actions 日志；常见为 Gradle/AGP/Kotlin/JDK 版本或依赖解析、单元测试失败、Android SDK 平台缺失；仓库无 wrapper 属正常，工作流用 Gradle 8.9 |
| PC 工作流失败 | 查看 Actions 日志；常见为测试失败、NuGet 恢复失败、发布路径/项目名不匹配；确保使用仓库中的 `pc-sender/Hibiki.sln` 与上述路径 |
| Release 工作流失败（Android） | 检查是否已配置 4 个 `ANDROID_KEYSTORE_*` Secrets、keystore 是否可解码、tag 是否为合法 SemVer；签名校验步骤失败说明 Secret 与该 keystore 不匹配 |
| `dotnet` / `gradle` 找不到 | 本地开发需自行安装 .NET 8 SDK / JDK 17 / Android SDK / Gradle 8.9；不想配置环境就直接用 Actions 产物 |
| 从旧版升级时安装新 APK 报 `INSTALL_FAILED_UPDATE_INCOMPATIBLE` / 应用未安装 | 旧安装是 debug 构建或更名前的 `LAN-Speaker` 包，签名或包名不同。卸载旧版一次后安装 Releases 中的签名 APK；之后所有 Release 版本都可直接覆盖安装 |
| Debug APK 与 Release APK 互相覆盖安装失败 | 两者使用不同签名，不能相互覆盖；先卸载当前版本再安装另一种构建。给普通用户分发时只使用 Releases 中的 Release APK |
| 本地 Android 构建报 `SDK location not found` | 设置 `ANDROID_HOME` 或创建 `android-receiver/local.properties` 写入 `sdk.dir=...`；安装 Platform 34 与 Build-Tools |
| 本地 Android 构建报 JDK 版本错误 | 使用 JDK 17，并确保 `JAVA_HOME` 指向 JDK 17（CI 使用 Temurin 17）；不要混用 JDK 8/11 等旧版本 |
| exe 被 SmartScreen/杀毒拦截 | exe 未做 Authenticode 签名，SmartScreen 可能提示“未知发布者”：更多信息 → 仍要运行；右键属性“解除锁定”；将 exe 放到固定目录并加入安全软件白名单；从源码自行构建或核对 `SHA256SUMS.txt` 以确认来源 |
| 端口测试 | `Test-NetConnection <AndroidIP> -Port 47821` 应成功；`ping <AndroidIP>` 验证连通性；`Get-NetConnectionProfile` 查看 Windows 网络配置文件 |
