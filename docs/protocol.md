# Hibiki 协议规范（Protocol v1）

> 状态：**已冻结（Frozen）**。`pc-sender/` 与 `android-receiver/` 的唯一权威协议来源。
> 修改本文件必须同步修改 `docs/test-vectors.json`（由 `tools/generate_test_vectors.py` 生成）并提升协议版本。
>
> 角色：**Sender / PC** 是 Windows 11 发送端；**Receiver / Android** 是 Android 接收端（平板/手机扬声器）。
> 所有实现必须遵守本文件中的常量、字节偏移、字节序、JSON 字段名和状态机。

---

## 1. 传输概览与固定常量

| 项目 | 值 | 说明 |
|---|---:|---|
| 协议版本 `protocolVersion` / `version` | `1` | 所有握手报文和二进制头均携带 |
| 发现 UDP 端口 | `47820` | Android 监听；PC 广播请求，Android 单播应答 |
| 控制 TCP 端口 | `47821` | Android 监听；PC 主动连接 |
| 音频 UDP 端口 | `47822` | Android 监听；PC 向该端口发送 PCM 音频 |
| 采样率 | `48000` Hz | 所有模式固定 |
| 声道数 | `2`（立体声） | 所有模式固定 |
| 发现魔法串 | `LAN-SPEAKER` | JSON ASCII 字符串 |
| 音频魔法 | `LSPK` | 4 个 ASCII 字节 `4C 53 50 4B` |
| NACK 魔法 | `LSNK` | 4 个 ASCII 字节 `4C 53 4E 4B` |
| 音频包头长度 | `28` 字节 | 固定，见 §5.1 |
| NACK 报文头长度 | `16` 字节 | 固定，见 §6.1 |
| 服务发现周期 / 设备过期 | `2000 ms` / `7000 ms` | PC 每隔 2 s 广播；7 s 未更新视为离线 |
| 控制心跳周期 / 空闲超时 | `1000 ms` / `5000 ms` | 双向；5 s 未收到任何有效控制行则断开 |
| 握手超时 | `3000 ms` | TCP 建立后等待 `hello` / `helloAck` |
| 统计上报周期 | `500 ms` | Android → PC，`stats` |
| 模式切换超时 | `2000 ms` | 等待匹配 `requestId` 的 `modeChanged` |

> **命名说明**：项目原名 LAN-Speaker，协议 v1 已冻结；所有线上 magic 保持历史值 `LAN-SPEAKER`、`LSPK`、`LSNK`，不随项目更名改变。

**字节序（强制）**：所有 UDP 音频包和 NACK 包中的多字节整数、PCM 采样值一律使用 **Big-Endian（网络字节序）**。音频负载中的 PCM16 是有符号 16 位二进制补码大端；Float32 是 IEEE-754 binary32 大端。Android 写入 `AudioTrack` 前必须转换为主机字节序（Android 为小端），Windows 发送前必须从 WASAPI 的小端格式转换为大端。

**JSON 编码**：发现与控制信令均为 UTF-8、无 BOM、紧凑单行 JSON。控制通道使用 **NDJSON（换行分隔）**：每条消息一行，以 `\n` 结尾；读取端兼容 `\r\n`。单行最大 `4096` 字节。数字必须为 JSON number，不得用字符串代替整数/布尔值。接收端必须忽略未知字段，但不得忽略缺失的必填字段。

**传输组合**：

```
                 ┌──────────────────── UDP 47820 广播/单播发现 ────────────────────┐
                 │                                                                  │
Windows PC ──────┼──── TCP 47821（NDJSON 控制：握手/心跳/模式/统计） ────► Android  │
(pc-sender)      │                                                                  │
                 └──── UDP 47822（LSPK 音频，单向）──────────────────────────────►  │
                        ◄─── UDP 回送到 PC 音频源端口（LSNK NACK，仅音乐模式）──────┘
```

一个控制 TCP 连接同时只对应一个发送会话和一个 `sessionId`。UDP 音频包以 `sessionId` 归属会话。

---

## 2. 模式枚举与参数（规范表）

JSON 中使用字符串 `low` / `balanced` / `music`；二进制音频头中使用整数 `0` / `1` / `2`。格式 ID：`1 = PCM16BE`，`2 = FLOAT32BE`。JSON 格式名：`pcm16` / `float32`。

| 模式 | 名称（JSON / 头） | mode ID | format ID / 名称 | 分包时长 | 每包帧数 | 每包负载字节 | 包/秒 | 负载码率 | 初始 Jitter Buffer | 目标范围 | 最大缓冲（溢出阈值） | NACK |
|---|---|---:|---|---:|---:|---:|---:|---:|---:|---:|---:|---|
| 低延迟 | `low` | 0 | 1 / `pcm16` | 5 ms | 240 | 960 | 200 | 1,536,000 bps | 20 ms | 15–25 ms | 40 ms | 否 |
| 均衡 | `balanced` | 1 | 1 / `pcm16` | 10 ms | 480 | 1920 | 100 | 1,536,000 bps | 60 ms | 50–80 ms | 120 ms | 否 |
| 音乐 | `music` | 2 | 2 / `float32` | 20 ms | 960 | 7680 | 50 | 3,072,000 bps | 320 ms | 300–400 ms | 600 ms | 是 |

推导公式：`帧数 = 48000 × 分包毫秒 / 1000`；`负载字节 = 帧数 × 2 声道 × 每采样字节数`（PCM16 为 2，Float32 为 4）。完整 UDP 音频包长度 = `28 + 负载字节`（分别为 988 / 1948 / 7708 字节）。

- `AudioTrack` 编码映射：`low`、`balanced` → `ENCODING_PCM_16BIT`；`music` → `ENCODING_PCM_FLOAT`。全部 48000 Hz、立体声。`low` 必须使用 `PERFORMANCE_MODE_LOW_LATENCY`。
- 码率仅计算 PCM 负载，不含头部和 UDP/IP 开销。
- Jitter Buffer 目标范围、溢出阈值与 NACK 行为是接收端必须满足的行为契约，见 §8。

---

## 3. UDP 自动发现（端口 47820）

Android 在“作为扬声器监听”服务运行期间，绑定 `0.0.0.0:47820` 接收发现请求。PC 从临时 UDP 端口广播发现请求，并等待 Android 的单播应答。发现消息**不是**控制通道的一部分，不建立会话。

### 3.1 发现请求（PC → 广播，每 2000 ms）

发送目标：`255.255.255.255:47820`，并应同时向每个活动 IPv4 接口的定向广播地址（如 `192.168.1.255:47820`）发送，以兼容多网卡主机。单数据报 ≤ 1200 字节。

| 字段 | 类型 | 必填 | 说明 |
|---|---|---|---|
| `magic` | string | 是 | 固定 `"LAN-SPEAKER"` |
| `type` | string | 是 | 固定 `"discover"` |
| `protocolVersion` | integer | 是 | 固定 `1` |
| `deviceId` | string | 是 | PC 稳定标识，1–64 字符；建议 `pc-` + 16 位十六进制 |
| `deviceName` | string | 是 | PC 显示名，1–80 字符（`Environment.MachineName`） |
| `requestId` | string | 是 | 每次请求新生成的 UUID 字符串，1–64 字符；应答原样回显 |

示例（实际发送为单行紧凑 JSON）：

```json
{"magic":"LAN-SPEAKER","type":"discover","protocolVersion":1,"deviceId":"pc-3f2a9c1b7d4e5f60","deviceName":"DESKTOP-7Q2K9M","requestId":"0b0e7a1e-6f1a-4d1e-9a8e-3a5f5c9d2b10"}
```

### 3.2 发现应答（Android → 请求源 IP:源端口，单播）

Android 仅在服务监听时处理；收到合法 `discover` 后立即向数据报来源地址/端口单播一次 `announce`。**不广播应答，不回应应答，不回应自己的报文。** 设备忙（已有发送端）时仍应答，并将 `state` 设为 `"streaming"`。

| 字段 | 类型 | 必填 | 说明 |
|---|---|---|---|
| `magic` | string | 是 | 固定 `"LAN-SPEAKER"` |
| `type` | string | 是 | 固定 `"announce"` |
| `protocolVersion` | integer | 是 | 固定 `1` |
| `deviceId` | string | 是 | Android 稳定标识，1–64 字符；建议 `android-` + 16 位十六进制 |
| `deviceName` | string | 是 | 设备显示名，1–80 字符（用户可见设备名或 `Build.MODEL`） |
| `controlPort` | integer | 是 | v1 固定 `47821` |
| `audioPort` | integer | 是 | v1 固定 `47822` |
| `state` | string | 是 | `"listening"`（无会话）或 `"streaming"`（已有会话） |
| `modes` | string[] | 是 | 固定 `["low","balanced","music"]` |
| `requestId` | string | 是 | 回显请求中的 `requestId` |

示例：

```json
{"magic":"LAN-SPEAKER","type":"announce","protocolVersion":1,"deviceId":"android-8f3c2a1b4d5e6f70","deviceName":"Pixel Tablet","controlPort":47821,"audioPort":47822,"state":"listening","modes":["low","balanced","music"],"requestId":"0b0e7a1e-6f1a-4d1e-9a8e-3a5f5c9d2b10"}
```

**PC 端处理规则**

- 应忽略 `magic`、`type`、`protocolVersion` 不符、缺少必填字段、端口不是 47821/47822、`modes` 不含三种模式之一（或为空）的报文。
- 以 UDP 来源 IP 作为设备 IP；以 `deviceId` 去重并刷新 `lastSeen`；7 s 未刷新从列表移除。
- 列表至少显示 `deviceName` 与 IP；`state == "streaming"` 应提示占用中或仍允许尝试（连接会收到 `busy`）。
- 发现失败不影响手动输入 IP 连接（手动连接直接使用 TCP 47821，音频发往该 IP:47822）。

---

## 4. TCP 控制通道（端口 47821）

Android 为 TCP 服务端，v1 同时只接受**一个**活动发送端。PC 连接后立即发送 `hello`。所有消息为单行 JSON + `\n`，字段名区分大小写。每条消息的 `type` 决定其模式。

### 4.1 握手与连接流程

1. PC 建立 TCP 连接（连接超时 3 s），生成新的非零 `sessionId`（`1..4294967295`，建议正数 31 位随机值），发送 `hello`，其中 `preferredMode` 为期望模式。
2. Android 在 TCP accept 后 3000 ms 内等待 `hello`。若已有活动会话，连接后发送 `error`（`code:"busy"`）并关闭；若版本不是 1，发送 `error`（`code:"unsupportedVersion"`）并关闭。
3. Android 校验 `hello`，以其 `preferredMode` 作为当前模式，发送 `helloAck`（`sessionId` 原样回显，`mode` 为已应用的初始模式，`format` 必须与该模式匹配）。从此刻起 Android 将该会话标记为 `streaming`，并接受对应 `sessionId` 的 UDP 音频。
4. PC 收到匹配 `sessionId` 且 `protocolVersion == 1` 的 `helloAck` 后握手完成。PC 必须使用 `helloAck.udpAudioPort`（v1 固定 47822）作为音频目标端口；创建/启用 UDP 音频套接字，从 `sequence = 0` 开始按当前模式发包。Android 必须在发送 `helloAck` 之前就绪 UDP 音频接收。
5. 任一方 TCP 断开、发送 `bye` 或触发 5 s 空闲超时，会话结束。Android 释放播放引擎并回到 `listening`，PC 回到未连接状态。

控制消息必须在 5000 ms 内有合法输入（任何类型 `hello` 之后的合法消息都刷新空闲计时）。心跳建议每 1000 ms 发送一次：

```json
{"type":"heartbeat","seq":17,"clientTimeMs":1767225600000}
```

`seq` 每个连接从 1 开始，每次心跳 +1；`clientTimeMs` 为发送时的 Unix 纪元毫秒。握手完成后，双方都发送心跳。Android 另外每 500 ms 发送一次 `stats`（见 §4.5）。

### 4.2 方向与消息类型汇总

| `type` | 方向 | 用途 |
|---|---|---|
| `hello` | PC → Android | 握手请求，携带会话 ID 与期望模式 |
| `helloAck` | Android → PC | 握手应答，确认会话、模式和音频端口 |
| `setMode` | 双向 | 请求切换模式（可在播放中热切换） |
| `modeChanged` | 双向 | 对 `setMode` 的应答（同一 `requestId`） |
| `heartbeat` | 双向 | 保活 |
| `stats` | Android → PC | 接收端缓冲/延迟/丢包/重传诊断上报 |
| `bye` | 双向 | 优雅断开 |
| `error` | Android → PC（及异常时任一方向） | 协议或会话级错误 |

除 `error` 外，收到方向不符或当前状态不允许的消息均按协议错误处理：发送 `error`（`code:"badMessage"`）并关闭连接。未知 `type` 同样按 `badMessage` 处理。

### 4.3 模式热切换（`setMode` / `modeChanged`）

```json
{"type":"setMode","requestId":"3c1b9e0e-9f8b-4a49-b7cc-1e2d3f4a5b6c","mode":"music"}
{"type":"modeChanged","requestId":"3c1b9e0e-9f8b-4a49-b7cc-1e2d3f4a5b6c","mode":"music","ok":true}
```

约束与状态机：

- `requestId` 由请求方生成，1–64 字符，在连接内唯一；应答方原样回显。`mode` 必须是三种模式之一。
- **每个端点同一时刻只允许一个待处理的模式切换**。请求方必须暂停/重建自己的音频状态，应答方应用新状态后回复 `modeChanged`。
- **PC 作为请求方**（用户在 PC 切模式）：PC 先暂停 UDP 发送并停止当前模式的发包节奏，发送 `setMode`，最多等待 2000 ms。收到 `ok:true` 后：将发包模式更新为 `mode`，`sequence` 重置为 `0`（timestamp 继续使用同一单调时钟），清空重传环形缓冲，立即以新格式恢复发送。收到 `ok:false` 时保持旧模式，继续旧模式（`sequence` 不重置）恢复发送。超时则发送 `bye` 并关闭连接，UI 报告错误。
- **Android 作为请求方**（用户在平板切模式）：Android 先清空 Jitter Buffer、停止并重建/准备新模式的 `AudioTrack`，把本地当前模式设为请求的模式，然后发送 `setMode`。在 PC 应答前，到达的旧模式 UDP 包因模式不匹配被丢弃。收到 `ok:true`：新音频流由 PC 以 `sequence = 0` 发送，Android 按新模式接收。收到 `ok:false`：Android 恢复旧模式并清空缓冲；旧模式音频由 PC 以旧序列继续发送。超时则发送 `bye` 并关闭连接。
- **Android 作为应答方**（收到 PC 的 `setMode`）：若 `mode` 合法，立即清空缓冲与旧 `AudioTrack`，应用新模式（等待 PC 新序列从 0 开始），回复 `modeChanged(ok:true, mode)`。若当前有未完成的 Android→PC 模式请求，回复 `modeChanged(ok:false, mode:<当前仍生效的模式>, error:"switchInProgress")`。非法模式回复 `modeChanged(ok:false, mode:<当前模式>, error:"invalidMode")`，不切换。
- **PC 作为应答方**（收到 Android 的 `setMode`）：校验并应用模式前先停止 UDP 发送。若合法且无未完成请求：应用新模式，`sequence=0`，清空重传缓冲，回复 `modeChanged(ok:true, mode)`，随后立即以新模式发送。若非法：回复 `ok:false, mode:<当前模式>, error:"invalidMode"`，并以当前模式继续（不重置序列）。若已有未完成的 PC 请求：回复 `ok:false, mode:<当前模式>, error:"switchInProgress"`，不切换。
- **失败应答**中的 `mode` 是应答方当前仍然生效的模式；`ok:true` 时 `mode` 是切换后的模式。`ok:true` 时 MUST 不携带 `error`。`error` 允许值为 `invalidMode`、`switchInProgress`、`internalError`。
- **并发竞争**：若双方同时发起 `setMode`，双方按上述规则以 `switchInProgress` 拒绝对方请求，并恢复/保持在请求前的模式，不得出现两端模式不一致。实现应将模式切换串行化。
- 每次成功切换都清空并重置两端音频统计计数（Android 的 `packetsReceived`、`packetsLost`、`packetsRecovered`、`nackRequests`、`underruns`；PC 的 NACK/重传统计）及接收端缓冲。会话 `sessionId` 与 TCP 连接保持不变。
- 若请求方已经“预应用”了新状态（Android 请求方），但收到 `ok:false`，必须在旧模式下恢复并重置接收缓冲，等待 PC 旧序列的后续包。

### 4.4 各控制消息字段

**`hello`**（PC → Android）

| 字段 | 类型 | 必填 | 说明 |
|---|---|---|---|
| `type` | string | 是 | `"hello"` |
| `protocolVersion` | integer | 是 | `1` |
| `deviceId` | string | 是 | 1–64 字符，与发现报文一致为佳 |
| `deviceName` | string | 是 | 1–80 字符 |
| `sessionId` | integer | 是 | `1..4294967295`；新 TCP 连接必须生成新值 |
| `preferredMode` | string | 是 | `low` / `balanced` / `music` |

**`helloAck`**（Android → PC）

| 字段 | 类型 | 必填 | 说明 |
|---|---|---|---|
| `type` | string | 是 | `"helloAck"` |
| `protocolVersion` | integer | 是 | `1` |
| `deviceId` | string | 是 | Android 设备标识 |
| `deviceName` | string | 是 | Android 设备名 |
| `sessionId` | integer | 是 | 回显 `hello.sessionId` |
| `mode` | string | 是 | 已应用的初始模式（= `preferredMode`） |
| `udpAudioPort` | integer | 是 | v1 固定 `47822` |
| `sampleRate` | integer | 是 | 固定 `48000` |
| `channels` | integer | 是 | 固定 `2` |
| `format` | string | 是 | `mode` 对应的 `pcm16` 或 `float32` |

**`setMode`**（双向）：`type`、`requestId`、`mode`。

**`modeChanged`**（双向）：`type`、`requestId`、`mode`、`ok`（boolean）；仅 `ok:false` 时必须携带 `error`（`invalidMode` / `switchInProgress` / `internalError`）。

**`heartbeat`**（双向）：`type`、`seq`（≥1 整数）、`clientTimeMs`（≥0 整数）。见 §4.1。

**`stats`**（Android → PC，每 500 ms）：字段与语义见 §4.5。

**`bye`**（双向）：`type`，可选 `reason`（1–64 字符，如 `"userStopped"`、`"shutdown"`、`"modeSwitchTimeout"`）。发送后关闭写方向并关闭连接。

**`error`**（通常 Android → PC）：`type`、`code`、`message`（人类可读，≤200 字符），可选 `requestId`。`code` 取值：`badJson`、`unsupportedVersion`、`badMessage`、`busy`、`invalidMode`、`switchInProgress`、`timeout`、`internalError`。除 `invalidMode` 外，`error` 表示连接将关闭；接收方应记录原因、结束会话并关闭连接。`invalidMode` 用于握手阶段非法 `preferredMode`（随后关闭）或对无法形成 `modeChanged` 的结构性异常；实现可在发送后关闭连接。

### 4.5 `stats` 字段定义（Android → PC）

```json
{"type":"stats","mode":"music","playing":true,"bufferMs":312.5,"latencyMs":348.0,"jitterMs":2.4,"packetsReceived":1600,"packetsLost":4,"packetsRecovered":3,"nackRequests":4,"underruns":0}
```

| 字段 | 类型 | 必填 | 语义 |
|---|---|---|---|
| `mode` | string | 是 | 统计对应的当前模式 |
| `playing` | boolean | 是 | `AudioTrack` 当前是否处于播放状态（预缓冲/重缓冲期间为 `false`） |
| `bufferMs` | number ≥ 0 | 是 | 当前 Jitter Buffer 中**尚未交给播放器**的音频时长（ms），不含 `AudioTrack` 内部缓冲与正在播放的包 |
| `latencyMs` | number ≥ 0 | 是 | 接收端估算延迟 = `bufferMs` + 当前 `AudioTrack` 输出延迟估算（未播放时为 0）。输出延迟按“已写入帧数 − 播放头位置”对应的时长计算并限制在 track 缓冲内（公开 SDK 桩不暴露 `AudioTrack.getLatency()`）。这是接收端排队延迟估算，不是经过时钟同步的网络单向延迟 |
| `jitterMs` | number ≥ 0 | 是 | 到达间隔抖动的平滑估算（ms） |
| `packetsReceived` | integer ≥ 0 | 是 | 已接受进入缓冲的唯一合法音频包累计数（含重传恢复包和静音保活包；重复包与过旧包不计） |
| `packetsLost` | integer ≥ 0 | 是 | 通过序列号空洞新发现的缺失包累计数（不包含首个有效包之前的序列、不包含溢出丢弃包） |
| `packetsRecovered` | integer ≥ 0 | 是 | 上述缺失包中在播放头越过之前被补入的累计数（音乐模式下主要由 NACK 重传补入，也包含迟到但及时到达的原包） |
| `nackRequests` | integer ≥ 0 | 是 | 已发送的 NACK 数据报累计数（仅音乐模式会增长） |
| `underruns` | integer ≥ 0 | 是 | 缓冲耗尽导致重新预缓冲的次数（自当前模式开始） |

- 所有计数为自当前模式生效（握手完成或最近一次成功模式切换）以来的累计值。模式切换后归零。
- 计数器和缓冲指标必须线程安全地产生一致快照；PC 应能容忍 500 ms 周期内的迟到/乱序控制消息，不应因丢一次 stats 断开。
- PC 另行在本地统计 NACK 请求数和实际重传发出的包数，与 `stats` 分开显示。

---

## 5. UDP 音频协议（端口 47822）

### 5.1 音频包二进制头（28 字节，Big-Endian）

| 偏移（字节） | 长度 | 字段 | 类型 | 取值 / 说明 |
|---:|---:|---|---|---|
| 0 | 4 | `magic` | ASCII[4] | `"LSPK"` = `4C 53 50 4B` |
| 4 | 1 | `version` | uint8 | 固定 `1` |
| 5 | 1 | `mode` | uint8 | `0`=low，`1`=balanced，`2`=music |
| 6 | 1 | `format` | uint8 | `1`=PCM16BE，`2`=FLOAT32BE；必须与 `mode` 匹配 |
| 7 | 1 | `flags` | uint8 | bit0 (`0x01`)=SILENCE；bit1 (`0x02`)=RETRANSMIT；bit2–7 必须为 0（接收端忽略未知位） |
| 8 | 4 | `sessionId` | uint32 BE | 与 `hello` 中一致 |
| 12 | 4 | `sequence` | uint32 BE | 每发一个音频包 +1；握手后/模式切换后从 0 重新开始；`0xFFFFFFFF` 后回绕到 0 |
| 16 | 8 | `timestampUs` | uint64 BE | 发送端单调时钟（微秒）；重传时保持原值；仅作诊断参考，播放调度只使用序列号 |
| 24 | 2 | `frameCount` | uint16 BE | 240 / 480 / 960，见 §2 |
| 26 | 2 | `payloadLength` | uint16 BE | 960 / 1920 / 7680，见 §2 |
| 28 | `payloadLength` | `payload` | bytes | 未压缩 PCM，大端，见 §5.2 |

UDP 数据报必须**恰好**为 `28 + payloadLength` 字节；不允许多余填充或分片内多个音频包。v1 音乐模式包为 7708 字节，可能触发 IP 分片，这是预期行为（无压缩 PCM over UDP 的既定格式）。

### 5.2 负载编码

- 所有模式：`payload = 按帧交织的 [L0, R0, L1, R1, …]`，每帧 2 个采样，共 `frameCount` 帧。
- `mode=low/balanced`（`format=1`）：每个采样 `int16` 二进制补码，**大端** 2 字节。总负载 = 帧数 × 2 × 2。
- `mode=music`（`format=2`）：每个采样 IEEE-754 binary32，**大端** 4 字节。总负载 = 帧数 × 2 × 4。
- 不做压缩、静音压缩或编码。静音以**全零采样的普通音频包**发送，并设置 `FLAG_SILENCE`；不发送空负载包。

### 5.3 发送节奏、静音保活与序号

- 握手完成后，PC 必须严格以 `分包时长` 为周期连续发送音频包，直到会话结束或进入模式切换的暂停阶段。**即使 WASAPI Loopback 没有产生任何 `DataAvailable` 回调，也必须继续按周期发送全零负载的静音包**（`flags |= 0x01`）。这是协议级保活要求：
  - 保持 `sequence` 连续，Android Jitter Buffer 永不为“系统静音”而欠载；
  - 恢复播放时不会因为缓冲空/时间跳变而爆音；
  - 使接收端状态统计与播放节奏可预测。
- PC 可以在捕获数据不足一个包时用零采样补齐该包（不改变序列节奏，并设置 `FLAG_SILENCE`）；不得为了等待音频数据而跳过序列号或停止发包。
- 用户静音/增益为 0 时，PC 仍按节奏发送零采样包。是否设置 `FLAG_SILENCE` 由实现决定（负载为零时建议设置）。
- 模式切换期间（见 §4.3），PC 暂停发送：PC 作为请求方在收到 `modeChanged(ok:true)` 后恢复；PC 作为应答方在发送 `modeChanged(ok:true)` 后立即恢复。恢复时 `sequence = 0`，模式/格式为新模式。握手后第一次发送也从 `sequence = 0` 开始。
- 静音保活包与其他包一样可被 NACK 重传（音乐模式），统计上属于普通接收包。

### 5.4 接收校验与归属

Android 只接受同时满足以下全部条件的数据报，否则静默丢弃（不崩溃、不影响会话，不计入 `packetsLost`）：

1. UDP 来源 IP 与当前控制连接的对端 IP 相同（防止其他主机注入）；
2. `magic == "LSPK"`、`version == 1`；
3. `sessionId` 等于当前会话；
4. `mode` 与当前模式一致；`format`、`frameCount`、`payloadLength` 与 §2 中该模式的参数一致；
5. 数据报长度 == `28 + payloadLength`。

Android 从首个合法音频包的 UDP 来源地址/端口记录发送端回传端点（用于 NACK）。该端点仅在当前会话内有效；新会话重新记录。

PC 使用一个 UDP 套接字（绑定 `0.0.0.0:0`，临时端口）向 `AndroidIP:47822` 发送，并从同一套接字接收 NACK。PC 必须忽略来源 IP 不是当前控制对端、或 `sessionId` 不匹配的 NACK。

---

## 6. NACK 丢包重传（仅音乐模式）

仅 `mode=music` 启用。NACK 由 Android 通过其音频 UDP 套接字（源端口 47822）单播到当前会话记录的 PC 音频源地址/端口；PC 用同一音频 UDP 套接字接收，并把重传音频包发回 `AndroidIP:47822`。

### 6.1 NACK 报文格式（Big-Endian）

| 偏移（字节） | 长度 | 字段 | 类型 | 说明 |
|---:|---:|---|---|---|
| 0 | 4 | `magic` | ASCII[4] | `"LSNK"` = `4C 53 4E 4B` |
| 4 | 1 | `version` | uint8 | `1` |
| 5 | 1 | `mode` | uint8 | 固定 `2`（music） |
| 6 | 2 | `count` | uint16 BE | 后续序列号个数，`1..64` |
| 8 | 4 | `sessionId` | uint32 BE | 当前会话 ID |
| 12 | 2 | `requestId` | uint16 BE | 每个 NACK 数据报 +1（从 0 或 1 开始均可，回绕到 0）；仅用于诊断/去重参考 |
| 14 | 2 | `reserved` | uint16 BE | 必须为 `0` |
| 16 | 4 × `count` | `sequences` | uint32 BE 数组 | 请求重传的音频序列号，按升序排列为佳；接收方不得依赖顺序 |

总长度必须为 `16 + 4 × count`，最大 272 字节。v1 只有音乐模式使用 NACK；非法 `magic`、`version`、`mode`、`sessionId`、`count` 或长度不符的报文必须忽略。

示例：请求重传 1598、1599、1601、1602。

```
4C 53 4E 4B 01 02 00 04 00 00 00 2A FF FF 00 00
00 00 06 3E 00 00 06 3F 00 00 06 41 00 00 06 42
```

### 6.2 Android 端行为

- 在音乐模式下对合法音频包按序列号维护缺失集合与已接收最高水位。首次发现空洞时立即发送 NACK；每个缺失序列号最多请求 **3 次**，重试间隔至少 **25 ms**；请求数据报内最多 64 个序列号。仅在缺失序列仍处于可重传窗口（最近 600 ms，即 30 个 20 ms 包）内、且尚未被播放头越过时请求。
- 收到重传包（或迟到原包）后，若其序列号仍在播放头之前且未被播放头越过，则按序列号插入缓冲；若该序列此前被记为缺失，`packetsRecovered` +1。重复包、已被播放头越过的包、错误模式/格式包丢弃。
- 若播放头到达某缺失序列时仍无数据，必须按当前模式做隐藏处理（见 §8），不得无限等待 NACK，也不得重排到未来包之后造成顺序错乱。
- `nackRequests` 统计发送的 NACK 数据报数量（不是请求的序列号数量）。`stats` 每 500 ms 上报一次。
- 非音乐模式不得发送 NACK；收到 NACK 应忽略。

### 6.3 PC 端重传与 600 ms 环形缓冲

- PC 维护**最近 600 ms 的已发送主音频包**的环形缓冲。音乐模式为 `600 / 20 = 30` 个包；每个条目保存原始完整包头字段和负载（至少 `mode`、`format`、`flags`、`sessionId`、`sequence`、`timestampUs`、`frameCount`、`payloadLength`、`payload`）。只保存主发送包，重传包不进入环形缓冲，避免挤掉原始包。
- 每成功发送一个主音频包（包括静音保活包）写入/覆盖最旧条目。模式切换、会话结束、断开时清空环形缓冲。
- 收到合法音乐模式 NACK 后，对 `sequences` 中每个仍在缓冲内的序列号，构造并发送一份重传包到 `AndroidIP:47822`：
  - 头部的 `magic/version/mode/format/sessionId/sequence/timestampUs/frameCount/payloadLength` 与原始主包完全相同；
  - `flags` 为原始 `flags | 0x02 (RETRANSMIT)`；
  - `payload` 与原始完全一致；
  - 不得修改环形缓冲中的原条目，也不得改变主发送序列节奏。
- 已被 600 ms 窗口淘汰或从未发送的序列号静默忽略（不报错、不重置）。对同一序列号的重复 NACK 可以再次重传；Android 负责去重。
- PC 本地统计：收到的合法 NACK 数据报数、实际发出的重传包数，用于 UI 展示；这些计数在每次成功模式切换时归零。
- 重传包仍使用 PC 的同一 UDP 音频套接字发出。PC 的 UDP 接收循环与主发送节奏必须解耦，NACK 处理不得阻塞发包线程超过一个分包周期。

### 6.4 重传时序保证

音乐模式接收端初始预缓冲 320 ms（目标 300–400 ms），NACK 往返通常在数毫秒到数十毫秒量级；缺失包在播放头到达其播放时隙之前被重传插入，从而消除 Wi-Fi 瞬时丢包造成的爆音。若网络拥塞超过 600 ms 或连续丢包导致重传仍未到达，则播放头按 §8 隐藏该包并继续。

---

## 7. 会话状态、超时与错误处理

### 7.1 Android 服务状态

| 状态 | 说明 |
|---|---|
| 未监听 | 前台服务未启动；不绑定端口、不应答发现 |
| `listening` | 前台服务运行；发现应答 `state:"listening"`；TCP accept 等待 `hello`；UDP 47822 接收但丢弃所有音频（无活动会话） |
| `streaming` | 完成握手并发送 `helloAck`；发现应答 `state:"streaming"`；新 TCP 连接收到 `error code:"busy"`；音频/控制通道活动 |
| 停止中 | 用户停止服务/通知栏停止：发送 `bye`（若已连接）、关闭套接字、释放 `AudioTrack`/WakeLock/WifiLock/MulticastLock、停止前台通知 |

- **停止服务时**不得阻塞主线程；异步关闭资源，保证通知栏操作和 UI 开关立即响应。
- 从 `streaming` 回到 `listening` 只在连接结束/断开后发生。播放器与 Jitter Buffer 必须为下一次会话重置（允许新 `sessionId`）。
- TCP accept 循环必须始终运行；一次只允许一个活动控制连接。

### 7.2 PC 状态

PC 状态：`空闲` → `发现/输入目标` → `连接中` → `握手中` → `已连接（播放/发送中）` → `切换模式中` → `断开/错误`。任一环节失败必须在 UI 上显示可读原因并回到空闲，不得留下半开的套接字或继续发送旧会话 UDP 包。

### 7.3 超时与错误汇总

| 场景 | 处理 |
|---|---|
| TCP 连接超时（3 s） | 连接失败，UI 报错 |
| 连接后 3 s 未收到 `hello`（Android） | 发送 `error code:"timeout"` 后关闭 |
| PC 3 s 内未收到合法 `helloAck` | 关闭 TCP，UI 报握手超时 |
| 控制通道 5 s 无任何合法消息 | 视为断线：结束会话、清理资源；PC 回到空闲，Android 回到 `listening` |
| `setMode` 2 s 内无匹配 `modeChanged` | 模式切换超时：发送 `bye(reason:"modeSwitchTimeout")` 并关闭连接；清理模式切换状态 |
| 非法 JSON 行 | 发送 `error code:"badJson"` 并关闭连接 |
| 缺少必填字段 / 类型错误 | 发送 `error code:"badMessage"` 并关闭连接 |
| 会话忙 | 新 TCP 连接收到 `error code:"busy"` 并关闭；不影响现有会话 |
| 非法的 `hello.preferredMode` | 发送 `error code:"invalidMode"` 并关闭 |
| 版本不是 1 | 发送 `error code:"unsupportedVersion"` 并关闭 |
| 音频包校验失败 | 静默丢弃（可本地计数，不影响会话） |
| 用户停止监听 / 发送端用户断开 | 尽量发送 `bye`，然后关闭；不等待对端确认 |

`error` 是可选的实现诊断，不得依赖其到达来避免挂起；所有状态都必须有超时保护。

---

## 8. 接收端 Jitter Buffer 与三模式播放契约

Android 必须使用原生 `AudioTrack`（不得使用 NDK/C++），所有模式 48000 Hz 立体声。`AudioTrack` 编码按 §2 映射。Jitter Buffer 至少支持：按 32 位无符号序列号重排、空洞检测、溢出裁剪、重缓冲和 NACK（仅音乐）。

### 8.1 预缓冲（Prebuffer）

收到当前模式的第一个合法音频包后进入预缓冲，从该时刻开始计目标时长 `initialTargetMs`（low 20 / balanced 60 / music 320 ms）：

- 到达目标时长后开始调用 `AudioTrack.play()` 并按序取包播放；此时缓冲内应已有至少目标时长数据（除非网络异常）。
- 预缓冲期间 `playing=false`，`bufferMs` 反映已排队音频时长。 
- 若在目标时长前当前模式因模式切换/断开被清理，则丢弃预缓冲直接重置。
- 若播放过程中缓冲耗尽（当前待播序列号之后没有任何已缓冲包且没有可立即消耗的包），进入**重缓冲**：计一次 `underrun`，暂停/重置音频输出，等待新数据到达后以当前目标时长重新预缓冲，并从新数据的首个有效序列号继续。不得无休止地写入静音追赶序列号，也不得让旧序列号阻塞新流。

### 8.2 按序消费、缺失隐藏与重排

- 播放头 `nextSequence` 从首个有效包（或重缓冲后的首个有效包）的序列号开始，每消费一个包（无论实际播放还是隐藏）+1（32 位回绕）。
- 若 `nextSequence` 的包已缓冲：播放它，推进播放头。
- 若 `nextSequence` 的包缺失，但缓冲中存在更新的包（有数据可继续）：立即/按播放节拍对 `nextSequence` 产生一个包时长的隐藏输出（淡出/静音填充；low 可立即静音），推进播放头，不等待 NACK 无限阻塞。已经到达的更晚序号包按序重排到它应在的位置，不重排播放顺序。
- 若缓冲中完全没有可用数据（连更新包也没有）：进入重缓冲（见 §8.1），并计 `underrun`。 
- 如果缺失包随后在播放头越过之前到达（乱序或 NACK 重传），插入其正确序列位置，后续按序播放。播放头已越过的迟到包必须丢弃。
- 低延迟模式不得开启 NACK；均衡模式不发送 NACK；音乐模式按 §6 发送 NACK。所有模式都依靠“跳缺失 + 隐藏”防止延迟累积。

### 8.3 溢出裁剪与水位控制

缓冲中未播放音频的总时长 = 包数 × `packetMs`（当前模式固定包长）。当加入新包后超过 `最大缓冲（溢出阈值）`：

| 模式 | 起始目标 | 目标范围 | 溢出阈值 | 溢出处理 | 重缓冲目标 |
|---|---:|---:|---:|---|---:|
| low | 20 ms | 15–25 ms | > 40 ms | 丢最旧未播放包直到 ≤ 40 ms | 20 ms |
| balanced | 60 ms | 50–80 ms | > 120 ms | 丢最旧未播放包直到 ≤ 120 ms | 当前目标（50–80 ms） |
| music | 320 ms | 300–400 ms | > 600 ms | 丢最旧未播放包直到 ≤ 600 ms | 当前目标（300–400 ms） |

- 溢出丢弃的是最旧未播放音频（不是新包），并同步推进播放头/清掉被丢弃包，避免之后把它们当作缺失包隐藏或计入 `packetsLost`。被丢弃的包不计入 `packetsLost`/`packetsRecovered`。
- 目标水位是动态的，但必须始终位于目标范围内；启动使用起始目标。均衡模式必须实现平滑水位控制：根据抖动/欠载情况在 50–80 ms 范围内调整预缓冲/重缓冲目标，并可通过溢出裁剪保持队列不超过 120 ms。低延迟/音乐模式可使用固定目标（分别为 20 ms / 320 ms），只要位于范围内即可。
- 低延迟模式在缓冲积压 > 40 ms 时必须主动丢最旧包（不得累积延迟）。`AudioTrack` 使用 `PERFORMANCE_MODE_LOW_LATENCY`，其内部缓冲应尽量小（推荐不超过约 2–4 个 5 ms 分包或平台最小缓冲的合理值），避免额外延迟。
- 均衡/音乐的 `AudioTrack` 缓冲应足够吸收线程调度抖动，但外部 Jitter Buffer 的目标延迟仍是主要延迟来源。

### 8.4 统计实现要求

- `bufferMs` 以毫秒浮点上报当前尚未消费的已缓冲音频包时长；在溢出裁剪/隐藏/播放后会下降。`latencyMs` 加上 `AudioTrack` 输出延迟估算。
- `packetsLost` 在首次发现序列空洞时按缺失个数累加；不把首个有效包之前的序号、溢出丢弃或隐藏后补发的空缺重复计入。`packetsRecovered` 在缺失序列被迟到包或重传包补入时累加（每个序列号最多一次）。
- 所有计数器按模式会话重置（§4.5），并保证 `packetsRecovered ≤ packetsLost`。若收到重复包，不计入 `packetsReceived`。
- 音乐模式的 NACK 统计与重传恢复统计必须真实反映网络行为，不得硬编码为 0。

---

## 9. 安全与部署边界

- 协议面向受信任的局域网，**没有认证、加密或完整性保护**。不要在不可信网络中使用。多播锁、通知权限、防火墙规则和明文局域网传输是预期设计。
- 一个 Android 实例同时只服务一个 PC 发送端；发现应答可能被局域网内任意主机请求。
- 防火墙：Android 侧无需入站配置（Android 无 Windows 防火墙）；Windows 侧需要允许 `Hibiki.exe` 入站/出站以及 TCP 47821、UDP 47820/47822 的局域网通信，并提供 `scripts/allow-firewall.ps1`。PC 的 NACK 回传使用临时 UDP 源端口，因此**按程序放行**是推荐方式；端口规则用于固定端口流量。
- 无线环境建议：PC 与 Android 同一子网，关闭 AP 隔离 / 客户端隔离，Android 关闭对 Hibiki 的电池优化（前台服务 + WakeLock/WifiLock 已尽量保活）。

---

## 10. 跨语言一致性测试向量

`docs/test-vectors.json`（由 `tools/generate_test_vectors.py` 生成）是 C# 与 Kotlin 单元测试共同加载的黄金文件，内容包含：

- `constants`：端口、采样率、声道、魔法、头部长度、flag、模式参数表、发现/控制/NACK 时序常量。
- `audioPackets[]`：5 个完整音频包（含 `low_silence_heartbeat`、`low_pcm16_stereo`、`balanced_pcm16_stereo`（sessionId > 2^31）、`music_float32_stereo`、`music_float32_retransmit`），每个样本给出 `headerHex`、`payloadHex`、`packetHex` 及解析后的字段值。
- `nackPackets[]`：单序列与多序列两个 NACK 样本，含 `headerHex`、`packetHex`、`sequences` 等。
- `discoveryMessages[]`：discover / announce 控制行文本。
- `controlMessages[]`：hello、helloAck、setMode、modeChanged（成功/拒绝）、heartbeat、stats、bye、error 的完整单行 JSON 文本。

**测试要求（两端均须实现）**

1. 常量与 `constants` 中对应字段逐一相等（包括端口、采样率、头部长度、模式分支参数、JSON 格式名、flag 等）。
2. 对 `audioPackets[]` 的每一行：用 `headerHex + payloadHex` 能解析出全部字段（含大小端、无符号 sessionId/sequence、timestampUs、flags），重新序列化必须逐字节等于 `packetHex`；`packetHex` 解析得到的字段必须与样本字段元数据一致；拒绝错误魔数、错误长度、非法 format/mode 组合、版本不符。
3. 对 `nackPackets[]`：解析与重建逐字节等于 `packetHex`；非法 count/长度/版本被拒绝。
4. 对 `controlMessages[]` 与 `discoveryMessages[]`：JS/JSON 解析必须成功并能读取规定字段（特别是 `sessionId` 大整数、`mode`/`format` 枚举和布尔字段）。
5. 两端测试还必须覆盖三模式 Jitter Buffer 行为（预缓冲、按序消费、乱序重排、缺失隐藏、溢出裁剪、重缓冲、音乐 NACK 检测/恢复等）。这些行为测试可以用独立构造的字节，不要求与向量文件一一对应；但模式参数必须来自与向量一致的常量表。

测试资源加载方式由各项目自定，但不得复制一份可能过期的向量内容；必须直接读取仓库 `docs/test-vectors.json`（PC 测试可通过 `CopyToOutputDirectory` 链接；Android JVM 单元测试可通过 Gradle test resources 指向仓库 `docs/`）。

---

## 11. 变更与版本策略

- `protocolVersion` / 二进制 `version` 当前为 `1`。任何不向后兼容的字段/偏移/语义变化必须提升到 `2`，并同步更新 `docs/test-vectors.json` 与两端的拒绝规则。
- 同一版本内只允许增加可选 JSON 字段（接收端忽略未知字段）；不得改变已有字段名称、类型、必填性、二进制偏移、模式参数或字节序。
- 端口 47820/47821/47822、音频/NACK 魔数、28/16 字节头、模式枚举和 flags 属于冻结常量。

---

## 附录 A：TCP 控制信令 JSON Schema（Draft 2020-12）

> 本 Schema 描述单条控制消息（一行 JSON），不是 NDJSON 整体。所有消息 `additionalProperties: true`，接收端必须忽略未知字段。方向、状态机与语义见 §4；Schema 不能表达全部时序约束。

```json
{
  "$schema": "https://json-schema.org/draft/2020-12/schema",
  "$id": "https://hibiki.local/schema/control-v1.json",
  "title": "Hibiki TCP control message (protocol v1)",
  "oneOf": [
    { "$ref": "#/$defs/hello" },
    { "$ref": "#/$defs/helloAck" },
    { "$ref": "#/$defs/setMode" },
    { "$ref": "#/$defs/modeChanged" },
    { "$ref": "#/$defs/heartbeat" },
    { "$ref": "#/$defs/stats" },
    { "$ref": "#/$defs/bye" },
    { "$ref": "#/$defs/error" }
  ],
  "$defs": {
    "mode": {
      "type": "string",
      "enum": ["low", "balanced", "music"]
    },
    "format": {
      "type": "string",
      "enum": ["pcm16", "float32"]
    },
    "deviceId": {
      "type": "string",
      "minLength": 1,
      "maxLength": 64,
      "pattern": "^[A-Za-z0-9._:-]+$"
    },
    "deviceName": {
      "type": "string",
      "minLength": 1,
      "maxLength": 80
    },
    "requestId": {
      "type": "string",
      "minLength": 1,
      "maxLength": 64
    },
    "sessionId": {
      "type": "integer",
      "minimum": 1,
      "maximum": 4294967295
    },
    "nonNegativeNumber": {
      "type": "number",
      "minimum": 0
    },
    "nonNegativeInteger": {
      "type": "integer",
      "minimum": 0
    },
    "hello": {
      "type": "object",
      "required": [
        "type",
        "protocolVersion",
        "deviceId",
        "deviceName",
        "sessionId",
        "preferredMode"
      ],
      "properties": {
        "type": { "const": "hello" },
        "protocolVersion": { "const": 1 },
        "deviceId": { "$ref": "#/$defs/deviceId" },
        "deviceName": { "$ref": "#/$defs/deviceName" },
        "sessionId": { "$ref": "#/$defs/sessionId" },
        "preferredMode": { "$ref": "#/$defs/mode" }
      },
      "additionalProperties": true
    },
    "helloAck": {
      "type": "object",
      "required": [
        "type",
        "protocolVersion",
        "deviceId",
        "deviceName",
        "sessionId",
        "mode",
        "udpAudioPort",
        "sampleRate",
        "channels",
        "format"
      ],
      "properties": {
        "type": { "const": "helloAck" },
        "protocolVersion": { "const": 1 },
        "deviceId": { "$ref": "#/$defs/deviceId" },
        "deviceName": { "$ref": "#/$defs/deviceName" },
        "sessionId": { "$ref": "#/$defs/sessionId" },
        "mode": { "$ref": "#/$defs/mode" },
        "udpAudioPort": { "type": "integer", "minimum": 1, "maximum": 65535 },
        "sampleRate": { "const": 48000 },
        "channels": { "const": 2 },
        "format": { "$ref": "#/$defs/format" }
      },
      "additionalProperties": true
    },
    "setMode": {
      "type": "object",
      "required": ["type", "requestId", "mode"],
      "properties": {
        "type": { "const": "setMode" },
        "requestId": { "$ref": "#/$defs/requestId" },
        "mode": { "$ref": "#/$defs/mode" }
      },
      "additionalProperties": true
    },
    "modeChanged": {
      "type": "object",
      "required": ["type", "requestId", "mode", "ok"],
      "properties": {
        "type": { "const": "modeChanged" },
        "requestId": { "$ref": "#/$defs/requestId" },
        "mode": { "$ref": "#/$defs/mode" },
        "ok": { "type": "boolean" },
        "error": {
          "type": "string",
          "enum": ["invalidMode", "switchInProgress", "internalError"]
        }
      },
      "allOf": [
        {
          "if": {
            "properties": { "ok": { "const": false } },
            "required": ["ok"]
          },
          "then": { "required": ["error"] },
          "else": { "not": { "required": ["error"] } }
        }
      ],
      "additionalProperties": true
    },
    "heartbeat": {
      "type": "object",
      "required": ["type", "seq", "clientTimeMs"],
      "properties": {
        "type": { "const": "heartbeat" },
        "seq": { "type": "integer", "minimum": 1 },
        "clientTimeMs": { "type": "integer", "minimum": 0 }
      },
      "additionalProperties": true
    },
    "stats": {
      "type": "object",
      "required": [
        "type",
        "mode",
        "playing",
        "bufferMs",
        "latencyMs",
        "jitterMs",
        "packetsReceived",
        "packetsLost",
        "packetsRecovered",
        "nackRequests",
        "underruns"
      ],
      "properties": {
        "type": { "const": "stats" },
        "mode": { "$ref": "#/$defs/mode" },
        "playing": { "type": "boolean" },
        "bufferMs": { "$ref": "#/$defs/nonNegativeNumber" },
        "latencyMs": { "$ref": "#/$defs/nonNegativeNumber" },
        "jitterMs": { "$ref": "#/$defs/nonNegativeNumber" },
        "packetsReceived": { "$ref": "#/$defs/nonNegativeInteger" },
        "packetsLost": { "$ref": "#/$defs/nonNegativeInteger" },
        "packetsRecovered": { "$ref": "#/$defs/nonNegativeInteger" },
        "nackRequests": { "$ref": "#/$defs/nonNegativeInteger" },
        "underruns": { "$ref": "#/$defs/nonNegativeInteger" }
      },
      "additionalProperties": true
    },
    "bye": {
      "type": "object",
      "required": ["type"],
      "properties": {
        "type": { "const": "bye" },
        "reason": { "type": "string", "minLength": 1, "maxLength": 64 }
      },
      "additionalProperties": true
    },
    "error": {
      "type": "object",
      "required": ["type", "code", "message"],
      "properties": {
        "type": { "const": "error" },
        "code": {
          "type": "string",
          "enum": [
            "badJson",
            "unsupportedVersion",
            "badMessage",
            "busy",
            "invalidMode",
            "switchInProgress",
            "timeout",
            "internalError"
          ]
        },
        "message": { "type": "string", "minLength": 1, "maxLength": 200 },
        "requestId": { "$ref": "#/$defs/requestId" }
      },
      "additionalProperties": true
    }
  }
}
```

## 附录 B：版本 1 常量速查

```
Protocol version ........ 1
Discovery UDP ........... 47820  ("LAN-SPEAKER" JSON, discover -> unicast announce)
Control TCP ............. 47821  (UTF-8 NDJSON, messages in Appendix A)
Audio UDP ............... 47822  (binary LSPK, 28-byte header, big-endian PCM)
NACK UDP ................ to PC audio source port (binary LSNK, 16-byte header)
Audio magic ............. 4C 53 50 4B
NACK magic .............. 4C 53 4E 4B
Sample rate / channels .. 48000 / 2
Mode IDs ................ 0=low, 1=balanced, 2=music
Format IDs .............. 1=pcm16, 2=float32
Packet ms / frames ...... low 5/240, balanced 10/480, music 20/960
Payload bytes ........... low 960, balanced 1920, music 7680
Flags ................... bit0=SILENCE, bit1=RETRANSMIT
Retransmit window ....... 600 ms (music = 30 packets)
NACK max sequences ...... 64, max attempts 3, retry interval >= 25 ms
```
