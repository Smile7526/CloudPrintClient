# 云打印客户端 API 对接指南

> 版本：v5.0.15　|　CloudPrintClient · Windows 桌面端 · .NET Framework 4.8 / .NET 8 WPF
> 
> 面向云端开发、联调和运维。以下“客户端行为”以本版代码为准；“服务端建议”用于实现或排障，不表示已有对应接口。示例使用虚构设备、地址及任务，联调时替换为自己的值。

**客户端主动连接云端。** 服务端通过同一条 WebSocket 连接推送任务，或在客户端轮询时返回任务。客户端从文件服务下载 PDF，交给 Windows 打印队列，再向云端上报事件。客户端没有供服务端反向调用的 HTTP 打印接口。

| 要做什么          | 从这里开始                                                                 |
| ------------- | --------------------------------------------------------------------- |
| 搭建设备服务，选择通信方式 | [1 接口清单和最小流程](#overview) · [2 地址、鉴权和测试连接](#connect)                   |
| 推送或拉取打印任务     | [3 WebSocket 与 HTTP 轮询](#transport) · [4 任务字段、打印参数和路由](#task)         |
| 提供 PDF，排查下载失败 | [5 下载、续传和文件校验](#download)                                             |
| 接收回调，决定能否补打   | [6 事件投递](#reports) · [7 打印结果和重发](#result) · [错误码表](#errors)           |
| 维护客户端和打印机状态   | [8 设备、队列和运维事件](#events) · [9 版本检查](#version)                          |
| 联调和现场排障       | [10 验收用例和排障](#troubleshoot) · [本地配置](#config) · [数据目录和源码索引](#sources) |

<a id="overview"></a>

## 1. 接口清单和最小流程

下表是**云端或文件服务**需要提供的入口。HTTP 路径相对 `HttpBaseUrl`，同一个端口同时用于 HTTP(S) 与 WS(S)。除版本检查与代理探测等例外，配置了 Token 才会附加 Bearer 头。

| 功能                | 方式与路径                                                 | 成功条件                    | 实现范围                   |
| ----------------- | ----------------------------------------------------- | ----------------------- | ---------------------- |
| [连接测试](#connect)  | `GET /api/client/ping`                                | 2xx，媒体类型不含 `html`       | 建议提供；不是启动或收单前置握手       |
| [实时收发](#ws)       | `GET /ws/client?clientId=…`，WebSocket Upgrade         | 101，随后双向收发 JSON 文本      | 默认模式必需                 |
| [拉取任务](#poll)     | `POST /api/client/poll`                               | 2xx，顶层 `tasks` 数组       | 主动轮询、旧系统强制轮询、WS 降级必需   |
| [上报事件](#reports)  | `POST /api/client/report`                             | 推荐 204 空响应              | 轮询时必需；也是 WS 发送失败时的备用通道 |
| [下载文件](#download) | `GET {fileDownloadUrl}`                               | 200 完整 PDF 或符合续传要求的 206 | 云端打印必需；路径由任务给出，不固定     |
| [查询版本](#version)  | `GET /api/client/version?clientId=…&currentVersion=…` | 2xx，顶层版本对象              | 可选，不附加 Authorization   |

**最小联调步骤**

1. 先用 HTTP 轮询打通 `poll`、`report` 和 PDF 下载。配置好服务器、端口与 Token，加入一台可用打印机。若提供了 `ping`，先点“测试连接”。
2. 空闲时返回 `{"tasks":[]}`。收到 `ClientInfo` 和 `TaskSync` 后，按[轮询示例](#poll)只投放一个有唯一 ID 的测试任务，文件地址指向真正可下载的 PDF。
3. 在服务端按 `clientId`、`data.taskId` 查找 `PrintTaskResult`。正常默认结果是 `success/queued`，表示**已提交 Windows 队列，不等于已出纸**。
4. 需要实时推送时再切 WebSocket，验证 101、应用层心跳及同一连接上的上行事件。保留 HTTP 上报和轮询入口。

```text
客户端 → 云端     WS 握手，或 POST poll
客户端 → 云端     ClientInfo、TaskSync 等事件（示意，不保证抵达顺序）
云端   → 客户端   WS: {type:"printTask", data:任务} 或 poll 响应: {tasks:[任务]}
客户端 → 文件服务  GET 任务中的 PDF 地址
客户端 → Windows  提交打印作业
客户端 → 云端     PrintTaskResult: queued；开启完成确认后可能追加 completed / unknown
```

**功能边界**：没有专用的任务接收 ACK、结果查询、远程取消、设置默认打印机、修改路由或远程清理队列接口。暂停、取消待执行任务、设置打印参数、查看日志和清理积压属于本地操作。可观察的变更通过[事件](#reports)传递，不要据此推断存在反向控制接口。

<a id="connect"></a>

## 2. 地址、鉴权和测试连接

### 2.1 按配置推导请求地址

“服务器地址”填主机，可带协议，端口单独填写，默认 `8080`，范围 `1–65535`。不填应用上下文、接口路径、查询参数或用户信息。IPv6 主机使用方括号。客户端去掉协议前缀及末尾斜杠，自行拼接路径和 `clientId`。

| 部署环境            | 服务器地址                     | 端口   | HTTP 基址                          | WebSocket 端点（省略查询串）                      |
| --------------- | ------------------------- | ----:| -------------------------------- | ---------------------------------------- |
| 公网 `Public`（默认） | `print.example.com`       | 443  | `https://print.example.com:443`  | `wss://print.example.com:443/ws/client`  |
| 内网 `Intranet`   | `192.168.0.79`            | 8080 | `http://192.168.0.79:8080`       | `ws://192.168.0.79:8080/ws/client`       |
| 内网 `Intranet`   | `wss://print.example.com` | 8443 | `https://print.example.com:8443` | `wss://print.example.com:8443/ws/client` |

- `https://` 与 `wss://` 都选择 TLS；`http://` 与 `ws://` 只允许在可信内网使用。裸主机公网默认加密、内网默认明文。选择 **WebSocket / HTTP 轮询** 的是 `ConnectMode`，不是地址前缀。
- 两种环境下 TLS 都校验证书。内网填 `wss://192.168.0.79` 配 `8080` 仍要求该端口提供 TLS 且证书匹配该 IP。端口只提供明文服务时，改用可信内网的 `http://` 或 `ws://`，或先部署 TLS。
- 客户端固定使用 **`/ws/client`**，不请求 `/ws/admin`。若 Java 日志为 `No static resource ws/admin for request '//ws/admin'`，先对照客户端目标、网关收到的原始路径、转发路径和后端注册路由。核实是否另一个管理端在连接、拼接时多了斜杠或代理改写了路径。仅凭该日志不能断定是客户端发出的请求。
- 若后端部署在应用前缀下，由网关将上述**外部根路径**映射到内部服务，保持 Upgrade、查询参数和 Authorization，不要把前缀填入客户端。

### 2.2 身份和授权

- 客户端首次创建配置时生成 GUID 格式的 `clientId`。WS 查询参数做 URL 编码；轮询和事件使用 JSON 字段。它是关联标识，不是身份证明。建议后端校验 Token 与设备的绑定关系。
- Token 输入框填写原始令牌，客户端自动加 `Authorization: Bearer <token>`。Token 为空不加头，含控制字符无法正常连接。WS 按 WSS→HTTPS、WS→HTTP 映射后核对同源。切换服务器源时，配置页会清除原 Token、下载授权和额外来源，需重新核对。
- 下载凭据有[独立规则](#download)。版本查询不发 Token；代理连通性探测也不附加设备 Token。不要将设备请求重定向到网页登录页。不要在日志中记录令牌、代理密码或含签名的完整文件 URL。
- 接口 JSON 使用 UTF-8、camelCase；客户端上报保留 `null` 字段。时间使用 UTC ISO 8601，建议带 `Z`。下文 MB、KB 按 1024 进位。配置文件中 PascalCase 的键不是网络字段名。

### 2.3 测试连接与测试代理

```http
GET /api/client/ping HTTP/1.1
Host: print.example.com:8443
Authorization: Bearer <token>
```

| 入口           | 实际判定                                                                       |
| ------------ | -------------------------------------------------------------------------- |
| 云服务配置 → 测试连接 | 本地先检查地址、协议、端口和 Token，再 GET；超时 10 秒，不跟随跳转。接受非 HTML 的 2xx（例如 204），不校验响应 JSON |
| 云服务配置 → 测试代理 | 通过指定 HTTP 代理访问当前配置的 ping，超时 8 秒；收到 HTTP 响应就显示代理连通，即使是 401。不能据此判断设备鉴权通过     |
| 网络分层诊断       | 可以将 404 记录为“服务器可达但未提供 ping”；这与“测试连接”将 404 判为接口不匹配是两种检查                     |

`ping` 返回 401/403 时核对令牌；3xx、404 或 HTML 先核对网关和路由。**测试通过只验证该 HTTP 接口**，还需独立验证 WS 握手或轮询响应、文件下载和事件投递。

<a id="transport"></a>

## 3. 收发任务：WebSocket 与 HTTP 轮询

<a id="ws"></a>

### 3.1 WebSocket 长连接

```http
GET /ws/client?clientId=3f2a1b0c-9d8e-4f7a-8b6c-5d4e3f2a1b0c HTTP/1.1
Host: print.example.com:8443
Upgrade: websocket
Connection: Upgrade
Authorization: Bearer <token>
```

以上只展示关键头，其余握手字段由 WebSocket 库生成。握手成功必须返回 `101 Switching Protocols`。连接、单次发送超时分别为 15 秒、15 秒。只处理文本，分片拼合后按一条消息解析；忽略二进制，单条超过 4 MB 主动断开。

| 方向        | 消息                                                      | 处理                                                       |
| --------- | ------------------------------------------------------- | -------------------------------------------------------- |
| 双向        | `{"type":"ping"}`                                       | 对端用文本 `{"type":"pong"}` 应答。不是 HTTP ping，也不能只靠 WS 底层控制帧保活 |
| 服务端 → 客户端 | `type="printTask"`，任务在 `data`                           | 每条消息一个任务，示例如下                                            |
| 客户端 → 服务端 | `eventType`、`clientId`、`timestamp`、`data` | 直接解析[上行信封](#reports)，不包 `type` 或 `tasks`                 |

```json
{
  "type": "printTask",
  "data": {
    "taskId": "demo-ws-001",
    "fileDownloadUrl": "/files/demo.pdf",
    "fileName": "demo.pdf"
  }
}
```

- 客户端每 30 秒发送文本 ping，连续 3 个周期未收到文本 pong 会触发 `heartbeatTimeout`。服务端主动发 ping 时客户端也会回应。
- 兼容直接带顶层 `taskId` 的裸任务。解析先识别小写 `ping`、`pong`、`printTask`；其它类型若含顶层 `taskId` 也可能被当成任务。不要在同一通道发送带该字段的自定义 ACK 或取消命令。
- 非法 JSON、`printTask` 缺少 `data` 或任务无法解析时，客户端尝试报告 `INNER_EXCEPTION`，取不到 ID 时用 `unknown`。已处理或执行中的同 ID 不应被非法消息覆盖。其它无法识别且不含 `taskId` 的消息会被忽略。

<a id="poll"></a>

### 3.2 HTTP 轮询

`ConnectMode="HttpPolling"` 时直接轮询；.NET Framework 4.8 在系统版本低于 6.2（如 Windows 7）时强制轮询，不先试 WS。每次 `POST /api/client/poll`，请求头 `Content-Type: application/json; charset=utf-8`，按配置携带 Bearer。

```json
{
  "clientId": "3f2a1b0c-9d8e-4f7a-8b6c-5d4e3f2a1b0c",
  "clientStatus": "online",
  "timestamp": "2027-01-01T08:00:00Z"
}
```

有任务返回 HTTP 200 和以下对象。**每项直接是任务，不带 WS 的 `type/data` 包装。**

```json
{
  "tasks": [
    {
      "taskId": "demo-poll-001",
      "fileDownloadUrl": "/files/demo.pdf",
      "fileName": "demo.pdf",
      "priority": "normal"
    }
  ]
}
```

无任务也必须返回 JSON：

```json
{"tasks":[]}
```

- 响应须为 2xx、顶层对象含 `tasks` 数组，最多 4 MB。`204` 空体、裸数组和 `{"data":{"tasks":[]}}` 均不符合协议。单个元素缺 ID 或解析失败会跳过，不生成该项的结果事件。
- 单次超时 30 秒（包括读取响应体）。完成后等待 `PollInterval`，默认 5000 毫秒，界面单位秒，范围 1–3600 秒。首次进入轮询成功状态触发 `ClientInfo` 和 `TaskSync`，不会每轮重复发送。
- 正常空轮询不应重复返回已派发订单。按空闲容量分批下发；客户端最多等待 50 个任务，不含执行中的任务。请求里没有剩余容量或上次结果字段。

### 3.3 失败后是否重连

| 情况                                    | 行为与处理                                                                                                   |
| ------------------------------------- | ------------------------------------------------------------------------------------------------------- |
| WS 可重试连接失败                            | 退避表为 2、5、10、15、20、30 秒；通常连续第 3 次可重试失败即转轮询。降级期间每 60 秒探测 WS，探测超时 10 秒，恢复后切回。WS 建连成功清零失败计数                 |
| 握手被识别为协议不匹配，例如返回网页而非 101；证书或配置错误      | 属于致命错误，停止自动重试。**没有 WS 路由时请直接选 HTTP 轮询**，不要依赖“失败三次必降级”                                                   |
| WS 握手识别为 401/403、关闭码 1008，或轮询 401/403 | 进入鉴权失败处理，约 300 秒静默重试；鉴权失败不作为 WS 降级依据。更新 Token 并保存                                                       |
| 轮询 3xx、404、405 或成功响应不是规定的 `tasks` 对象  | 协议不匹配，停止自动轮询及降级探测。不要用通用业务响应包装                                                                           |
| 轮询其它非成功状态或可恢复网络异常                     | 失败次数为 n，延迟为 `min(基础间隔 × 2^min(n,6), max(基础间隔,60秒))`，成功复位。连续失败达到 2 次时，异常捕获分支可触发失败状态和诊断；不要把所有 5xx 都等同于此分支 |

**WS 恢复探测也是一次真实握手**：降级期间客户端使用同一个 `clientId` 建立短连接，探测成功后再建立正式连接。服务端不要仅因握手成功就将任务标记为已接收，也不要让旧会话关闭时误删新会话。

保存后，客户端比较 `ClientId` 与整组 `CloudServerConfig`。配置变化会重连；未变化时普通断开或失败也可重试，致命错误不会因重复保存相同配置而重试。修复服务端后可重启客户端，或修正实际连接配置再保存。测试连接本身不是切换通信模式的操作。

<a id="task"></a>

## 4. 任务、打印参数与选机

### 4.1 任务对象 CloudPrintTask

下面是 WS 的 `data` 或轮询的 `tasks[i]`，不是另一条接口。示例展示完整字段，**不要原样下发示例摘要和时间**。初次联调可省略 `fileHash` 与 `expireAt`；生产环境应使用实际 PDF 摘要和有效期。每次独立打印使用新 ID。

```json
{
  "taskId": "order-20270101-0001",
  "fileDownloadUrl": "/files/invoice-0001.pdf",
  "fileName": "invoice-0001.pdf",
  "fileHash": "sha256:9f2c1e7d8a6b5c4d3e2f1a0b9c8d7e6f5a4b3c2d1e0f9a8b7c6d5e4f3a2b1c0d",
  "expireAt": "2027-01-01T08:30:00Z",
  "priority": "high",
  "targetDevicePath": "",
  "taskType": "receipt",
  "timestamp": "2027-01-01T08:00:00Z",
  "printParam": {
    "paperSize": "A4",
    "orientation": "Portrait",
    "copies": 2,
    "colorMode": "Monochrome",
    "duplex": "None",
    "pageRange": "",
    "pagesPerSheet": 1,
    "scaleMode": "FitToPaper",
    "customScalePercent": 100
  }
}
```

| 字段                 | 类型          | 必填          | 说明                                                                                                           |
| ------------------ | ----------- | ----------- | ------------------------------------------------------------------------------------------------------------ |
| `taskId`           | string      | **是**       | 非空、区分大小写；用于去重、排队和回传。WS 任务缺失 ID 或格式非法时尝试报告 `INNER_EXCEPTION`；轮询中缺失则跳过该任务                                      |
| `fileDownloadUrl`  | string      | **是**（正常任务） | PDF 下载地址；支持同源相对路径、同源或白名单绝对 URL（公网须为 HTTPS），规则见 [下载规则](#download)。为空时任务失败 `FILE_DOWNLOAD_FAIL`；客户端本地测试页不使用该字段 |
| `fileName`         | string      | 否           | 展示与历史记录用，不参与文件落盘命名（临时文件按 `taskId` 生成）                                                                        |
| `fileHash`         | string      | 否           | 期望的 SHA256，可带 `sha256:` 前缀；提供时下载后校验，不匹配报 `FILE_HASH_MISMATCH`；未提供时结果中的 `fileHashEcho` 为空串                    |
| `expireAt`         | string(UTC) | 否           | 任务过期时间；执行前若已过期则报 `TASK_EXPIRED`。未提供时按本地入队时间 24 小时过期                                                          |
| `priority`         | string      | 否           | `high` / `normal` / `low`（忽略大小写），默认 `normal`；无法识别按 `normal`。队列按 `high → normal → low` 排序，同优先级 FIFO           |
| `targetDevicePath` | string      | 否           | 指定目标打印机设备路径（如 `\\192.168.1.50\hp-01`）；空串表示按本地路由策略自动选机                                                        |
| `taskType`         | string      | 否           | 任务类型（如 `receipt`/`ticket`/`document`），用于匹配打印机路由属性 `PrinterBind[].TaskTypes`（仅在打印机声明了类型列表时生效）                 |
| `printParam`       | object      | 否           | 云端打印参数，全部字段可空；空字段默认不覆盖本地（`pageRange` 特殊，见 [打印参数](#task)）                                                     |
| `timestamp`        | string(UTC) | 否           | 下发时间，客户端仅解析保存，不参与调度判定                                                                                        |

> 客户端内部还会维护 `localState`、`enqueuedAtUtc` 等本地状态字段；服务端无需下发这些字段，新任务入队时会重置本地状态与入队时间。

不要下发本地文件路径。`localFileOverride`、`downloadedSha256` 标记为 `JsonIgnore`，不能作为远程任务输入。服务端应拒绝空白 ID，并避免使用 `unknown` 和客户端测试页的 `test-` 前缀。

### 4.2 打印参数 printParam

**默认不接受云端覆盖**（`AllowCloudOverrideParam=false`）。请先在客户端“打印参数”中开启，再比对返回的 `effectiveParam`。此开关不影响任务优先级、有效期或指定设备。

| 字段                   | 类型     | 本地默认         | 取值与说明                                                                                                                                                                                    |
| -------------------- | ------ | ------------ | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `paperSize`          | string | `A4`         | 标准纸张 `A4`/`A5`/`B5`/`A3`，或自定义纸张标识（读取 `CustomPaperSizes[].Name`，默认有 `241x280mm`/`241x140mm`/`241x93mm`，自定义名称匹配忽略大小写）。未知纸张会使用驱动默认纸张；硬件能力读取成功且不支持标准纸张时会报 `PARAM_NOT_SUPPORT`（自定义纸张跳过专项尺寸校验） |
| `orientation`        | string | `Portrait`   | `Portrait` 纵向 / `Landscape` 横向；仅 `Landscape` 按横向处理                                                                                                                                       |
| `copies`             | int    | `1`          | 份数，最终会被限制在 `1–99`                                                                                                                                                                        |
| `colorMode`          | string | `Monochrome` | `Monochrome` 黑白 / `Color` 彩色；彩色渲染仅识别 `Color`（建议严格使用枚举拼写）                                                                                                                                 |
| `duplex`             | string | `None`       | `None` 单面 / `LongEdge` 长边翻转 / `ShortEdge` 短边翻转；其它值按单面处理                                                                                                                                  |
| `pageRange`          | string | `""`         | 例如 `1-3,5,8-10`；空白/空串表示全部页。解析时按 `,` 分隔，`a-b` 区间会自动交换起止，超出页码范围会被裁剪，单页仅接受 `1..总页数`，重复页会去重排序；解析结果为空报 `PAGE_RANGE_INVALID`                                                                   |
| `pagesPerSheet`      | int    | `1`          | 每张页数：`1`/`2`/`4`/`9`；其它值打印引擎按 `1` 处理（`printedSheets` 也按 1 计算）                                                                                                                            |
| `scaleMode`          | string | `FitToPaper` | `FitToPaper` 适应纸张 / `ActualSize` 实际大小 / `Custom` 自定义比例；其它值按 `FitToPaper`                                                                                                                 |
| `customScalePercent` | int    | `100`        | 自定义缩放百分比，最终限制在 `10–200`，仅 `scaleMode=Custom` 生效；超过单元格时会被裁剪                                                                                                                               |

开启覆盖后：

- 字符串字段（`paperSize`/`orientation`/`colorMode`/`duplex`/`scaleMode`）：非空才覆盖。
- **`pageRange` 例外**：只要云端 `printParam.pageRange` 不为 `null` 就覆盖本地；传空串 `""` 表示清空本地页码范围（即打印全部页）。
- `copies`：仅当 `> 0` 时覆盖，并限制到 `1–99`。
- `pagesPerSheet`：仅当 `> 0` 时覆盖（非法值最终按 1 处理）。
- `customScalePercent`：仅当 `> 0` 时覆盖，并限制到 `10–200`。

`effectiveParam` 记录合并结果，不是驱动执行凭证。未进入合并阶段时可能为 `null`；不支持的正数 `pagesPerSheet` 可能保留在合并结果里，但渲染按 1 处理。

<a id="route"></a>

### 4.3 选机与备用切换

1. 先合并打印参数，再选机和检查队列，最后下载文件。打印机池为空会报 `NO_BIND_PRINTER`，即使指定了设备路径也不能绕过该检查。
2. `targetDevicePath` 应使用客户端绑定事件里的 `devicePath`，不要用 IP 或显示名代替。池内指定设备优先；池外目标若在本机存在且符合可用条件也可能被选用。
3. 未指定或需要改投时，客户端按配置、能力、默认机、优先级和候选顺序选择。自动路由会考虑纸张、任务类型、色彩和双面；全部不匹配时可退回默认优先策略。**目标是偏好而非强制隔离**，有保密或专纸要求的任务须事先核对本地打印池与切换策略。
4. 结果以 `devicePath`、`targetFallback`、`routeReason` 和 `routeDetail` 为准；选择某台设备不代表提交成功。

`routeReason` 取值：

| 值                      | 含义                                             |
| ---------------------- | ---------------------------------------------- |
| `none`                 | 打印机池为空，无可用打印机                                  |
| `target`               | 按云端 `targetDevicePath` 指定目标（目标在池内，或池外但本机存在且可用） |
| `default`              | 默认机胜出，或关闭自动路由后按默认加分与优先级选机（不保证是默认机）             |
| `rule`                 | 开启自动路由后按纸张/类型/色彩/双面等属性匹配到非默认打印机                |
| `failover_busy`        | 首选打印机忙且故障切换开启，切到空闲备用                           |
| `failover_fault`       | 首选打印机故障/缺纸/卡纸/错误，切到空闲备用                        |
| `failover_unreachable` | 首选打印机队列不可达/状态读取失败，切到空闲备用                       |
| `degraded`             | 首选不可用且没有空闲可用备用，仍交给首选处理（降级）                     |

### 4.4 排队、去重与恢复

客户端队列页的“待执行、准备中、下载中、打印中、等待重试”是本地阶段，不作为进度事件上报。**客户端排队不等于 `finalStatus=queued`**，后者已经交给 Windows。

| 规则   | 行为                                                                                                                                                                         |
| ---- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 过期判定 | 有 `expireAt` 时以云端时间为准（`expireAt <= UtcNow` 即过期）；无 `expireAt` 时按本地入队时间，超过 24 小时未执行即过期。执行时上报 `PrintTaskResult`：`status=failed`、`finalStatus=failed`、`errorCode=TASK_EXPIRED` |
| 优先级  | 入队时按 `high(0) → normal(1) → low(2)` 插入到首个更低优先级之前；同优先级保持 FIFO；高优先级不抢占已在执行或重试的任务                                                                                             |
| 成功台账 | 默认保留 24 小时、容量 10000。失败、过期、取消、中断跳过、溢出不登记。[重发前先核实现场](#result)                                                                                                                |
| 队列上限 | 待执行队列最多 50 条（不含当前正在执行任务）；满队列时新任务上报失败：`status=failed`、`finalStatus=failed`、`errorCode=QUEUE_OVERFLOW`                                                                       |
| 重启恢复 | 待执行任务会持久化；重启后待执行任务恢复入队。断电/崩溃时处于执行中的任务按 `InterruptedTaskPolicy`：默认 `skip` 不重放并上报 `TASK_INTERRUPTED`，设为 `retry` 才重新入队（可能重复出纸）                                                |
| 本地取消 | 用户在任务队列页取消/清空排队任务，上报 `TASK_CANCELLED`（`failed` 终态）；已在执行的任务不提供取消                                                                                                            |

- 暂停影响后续取单，不取消当前执行或等待重试的任务。正常云端队列串行消费，手工强制恢复卡死队列前需确认原线程和实际作业。
- 入队保存本地快照，不占用成功台账；成功提交后才登记 `processed_tasks`。等待、执行、尚未结束的超时线程和成功台账都参与重复检查。重复任务静默忽略，不回放以前的结果。
- SQLite 台账或快照读写异常时停止接单和消费，不保证此时每条任务都有失败事件。保留原库及 WAL，核实在途作业、修复存储后重启。上报服务的内存缓冲不能代替任务数据库。

<a id="download"></a>

## 5. PDF 下载、续传和文件校验

### 5.1 地址与请求头

以 `HttpBaseUrl=https://print.example.com:8443` 为例：

| `fileDownloadUrl`                            | 处理                                                  |
| -------------------------------------------- | --------------------------------------------------- |
| `/files/a.pdf` 或 `files/a.pdf`               | 相对基址根目录解析，同源                                        |
| `https://print.example.com:8443/files/a.pdf` | 协议、规范化主机和有效端口全部相同，同源                                |
| `https://print.example.com/files/a.pdf`      | 默认 443 与 8443 不同；必须单独授权，且不发送客户端凭据                   |
| `https://cdn.example.com/a.pdf?…`            | 仅在额外下载源中有 `https://cdn.example.com` 时允许；可使用短时签名 URL |
| `//cdn.example.com/a.pdf`、带反斜杠、用户信息或片段的地址    | 拒绝，报告 `FILE_DOWNLOAD_FAIL`                          |

公网仅允许 HTTPS；内网支持 HTTP 或 HTTPS。`DownloadAllowedOrigins` 是源列表，界面以英文逗号分隔，不支持通配符、路径、查询串或片段。不要返回 `localhost` 或 `127.0.0.1` 指代服务器：**客户端不会改写回环地址**。下载不跟随 3xx，请返回最终地址。

| 同源时 `DownloadAuthHeader` 的值     | 实际请求头                                         |
| ------------------------------- | --------------------------------------------- |
| 空                               | 配置了 Token 时发送 `Authorization: Bearer <token>` |
| `X-Download-Token: <value>`     | 保留默认 Bearer（如有），再加该 X- 头                      |
| 裸令牌（不含冒号）                       | 改用 `Authorization: Bearer <下载令牌>`             |
| `Authorization: Bearer <value>` | 使用冒号后给出的完整值，替代默认 Authorization                |

除 `Authorization` 和 `X-` 自定义头外，不支持其它自定义头名。**异源白名单只允许取文件，不转发设备 Token 或下载鉴权头**，首次下载、续传、416 后重试均相同。

### 5.2 断点续传与超时

- 每个任务有稳定的 `.part` 分片路径；重新下载时若分片存在且长度 > 0，带 `Range: bytes={已下载}-` 发起请求。
- 响应状态处理：
  - `206 Partial Content`：校验 `Content-Range` 必须为 `bytes` 单位、`From == 已下载字节数`、`To == Length - 1` 且 `Length` 存在；任一不符会清理分片并报 `FILE_DOWNLOAD_FAIL`。合法则追加写入。
  - `200 OK`：忽略已有分片，从头覆盖下载。
  - `416 Range Not Satisfiable`（已有分片 > 0）：删除分片并从头重下一次。
  - `401/403`：报 `TOKEN_INVALID`；`404` 及其它非成功码：报 `FILE_DOWNLOAD_FAIL`。
- 超时：等待响应头 **30 秒**；读取数据期间任意连续 **60 秒**无数据视为空闲超时（`FILE_DOWNLOAD_FAIL`）；下载器本身不设总时长，任务仍受[软硬超时](#result)约束。
- 大小限制：下载前要求数据盘可用空间 ≥ **200MB**（否则 `DISK_FULL`）；声明长度或实际累计写入超过 **300MB** 中止下载并清理分片；声明 `Content-Length` 与实际接收字节数不一致同样失败（支持 206 的 `Content-Range.Length` 作为期望值）。
- 网络抖动/写入失败通常保留 `.part` 供下次续传；`416`、哈希不匹配、非 PDF、空文件、超限则会删除分片。

例：已缓存 1000 字节、文件总长 2500 字节。客户端发送 `Range: bytes=1000-`，服务端应返回余下的 1500 字节：

```http
HTTP/1.1 206 Partial Content
Content-Type: application/pdf
Content-Range: bytes 1000-2499/2500
Content-Length: 1500
```

### 5.3 文件校验与对账

1. 下载完成后文件大小必须 > 0（空文件失败）。
2. 读取前 1024 字节查找 PDF 魔数 `%PDF`（允许 PDF 头部前有少量字节）；找不到报 `UNSUPPORTED_FILE_FORMAT`。
3. 若任务提供了非空 `fileHash`：去掉可选的 `sha256:` 前缀后，与实际文件内容 SHA256 十六进制比较（忽略大小写）；不一致报 `FILE_HASH_MISMATCH` 并删除分片。校验通过后记录实际 SHA256 到结果字段 `fileHashEcho`。
4. 校验通过后把 `.part` 改名为正式临时 PDF，进入打印阶段；打印前再检查文件大小不超过 **200MB**（超过报 `PDF_TOO_LARGE`）。

服务端应对**原始 PDF 字节**计算 SHA-256，传 64 位十六进制，可带 `sha256:` 前缀，不是 32 位摘要或 Base64。不要在续传期间替换同一任务的文件。未提供摘要时不计算回传摘要；失败早于结果赋值时 `fileHashEcho` 也可为空。请使用未加密、可解析的 PDF，并按 **200 MB 打印上限**控制文件，而不是按 300 MB 下载上限。

<a id="reports"></a>

## 6. 接收事件：同一信封，两种通道

### 6.1 上行信封 ReportEnvelope

| 字段          | 类型     | 约定                                |
| ----------- | ------ | --------------------------------- |
| `eventType` | string | 区分大小写的事件类型名，见下表；不同于下行 `type`      |
| `clientId`  | string | 产生事件时的客户端 ID                      |
| `timestamp` | string | 创建事件的 UTC 时间，不是服务端收到的时间。补投可能延迟或乱序 |
| `data`      | object | 每个事件各自的数据对象；不是序列化后的 JSON 字符串      |

| 事件（点击查看完整 JSON）                          | 触发时机                | 服务端用途               |
| ---------------------------------------- | ------------------- | ------------------- |
| [PrintTaskResult](#result)               | 提交、失败、取消、超时、可选完成确认等 | 按任务和状态更新，防止误补打      |
| [ClientInfo](#client-info)               | WS 连接成功或进入轮询成功状态    | 记录版本、环境和设备档案        |
| [TaskSync](#task-sync)                   | 同上                  | 对照当时未完成的任务，不是历史对账结果 |
| [ConnectionChanged](#conn-event)         | WS 建连、断开、降级或鉴权失败    | 辅助判断在线状态            |
| [PrinterBindChanged](#bind)              | 加入打印机池、加入失败或移出      | 维护设备路径和绑定关系         |
| [PrinterStatusChanged](#printer-status)  | 首次获得状态或状态变化         | 监控在线、忙、缺纸、卡纸和开盖     |
| [DeviceFingerprintChanged](#fingerprint) | 配置签名异常后的用户选择        | 完整性告警审计，不代表机器一定更换   |
| [DiskSpaceLow](#disk)                    | 数据盘可用空间低于阈值         | 通知清理磁盘              |
| [SelfHealAction](#heal)                  | 队列清理、服务恢复、网络诊断      | 记录动作及结果             |

### 6.2 什么时候算投递成功

1. 客户端先将事件写入待投递队列（outbox），优先通过 WS 发送一条完整 JSON 文本。**WS 写出成功即视为投递成功，不等待业务 ACK，也不会再同步发一次 HTTP。**
2. WS 不可用或发送失败，改用 `POST /api/client/report`，请求体就是同一个信封，非数组；`Content-Type: application/json; charset=utf-8`，按配置附加 Bearer。超时 15 秒，不跟随重定向。
3. HTTP 端须返回 2xx，最终路径与 `/api/client/report` 一致（忽略大小写和末尾斜杠），响应媒体类型不能含 `html`。**客户端不解析业务响应体**。例如 HTTP 200 加 `{"success":false}` 仍会被视为成功。建议持久化成功后返回 `204 No Content`，失败时返回真实的非 2xx。
4. 上报 HTTP 401/403 只使本条投递失败并退避，不等于握手或轮询的 300 秒鉴权重试。下载 401/403 则是任务失败 `TOKEN_INVALID`。

HTTP 上报示例（下方 JSON 为请求体，WS 通道只发送 JSON 部分）：

```http
POST /api/client/report HTTP/1.1
Host: print.example.com:8443
Content-Type: application/json; charset=utf-8
Authorization: Bearer <token>
```

```json
{
  "eventType": "PrintTaskResult",
  "clientId": "3f2a1b0c-9d8e-4f7a-8b6c-5d4e3f2a1b0c",
  "timestamp": "2027-01-01T08:01:00Z",
  "data": {
    "taskId": "demo-expired-001",
    "status": "failed",
    "finalStatus": "failed",
    "printerName": "",
    "devicePath": "",
    "effectiveParam": null,
    "errorCode": "TASK_EXPIRED",
    "errorMsg": "已超过云端指定的有效期",
    "printCostMs": 0,
    "totalPages": 0,
    "printedSheets": 0,
    "copies": 0,
    "fileBytes": 0,
    "fileHashEcho": "",
    "attempt": 1,
    "targetFallback": false,
    "routeReason": "",
    "routeDetail": ""
  }
}
```

这里的 `failed` 描述**打印任务**过期。服务端只要已成功接收并保存该事件，仍应对本次上报返回 204，不要因业务任务失败而让客户端反复补投。

### 6.3 失败补投与容量

正常先写 SQLite `report_outbox`。无法持久化时改用内存队列（200 条，满则丢最旧项），恢复后尝试导入；进程退出会丢失未落盘数据。后台约每 500 毫秒检查一次，每轮最多读取 200 条，连续 5 次不可达后顺延本轮剩余事件。

| 策略                      | 取值/行为                                                                            |
| ----------------------- | -------------------------------------------------------------------------------- |
| 失败退避（第 1/2/3/4/5+ 次失败后） | 1s / 3s / 9s / 20s / 60s（60s 封顶）                                                 |
| outbox 最大容量             | 500 条；达到上限时**优先淘汰最旧的非 `PrintTaskResult` 事件**，不足时再淘汰最旧的 `PrintTaskResult`；淘汰计入丢弃数 |
| 事件最大保留时长                | 24 小时；超期仍未投递成功则删除并计入丢弃数                                                          |
| 退出前补投                   | 退出时最多等待约 2 秒尝试投递；已落盘的剩余事件下次启动续投                                                  |
| 积压可见性                   | 状态栏显示“上报：正常/积压 N”，可打开积压详情查看事件摘要并手动清理；清理即丢弃待投递事件                                  |
| 补投/重发                   | 任何一次状态不确定（如发出后崩溃）都可能造成同一条事件被再次投递，服务端应幂等                                          |

**服务端建议**：WS 和 HTTP 复用同一个事件处理流程。没有全局 `eventId`，不要假定严格一次、严格有序或一定送达。保留原始信封，先按设备和事件类型分流，未知类型或新增字段不要导致断连。对同一任务的多条合法状态更新，按下节规则合并。

<a id="result"></a>

## 7. 打印结果、错误码与重发决策

### 7.1 先看 finalStatus，再看 errorCode

| `status`  | `finalStatus` | 客户端含义                                      | 服务端建议                               |
| --------- | ------------- | ------------------------------------------ | ----------------------------------- |
| `success` | `queued`      | 已提交 Windows 打印队列。默认关闭完成确认，这是正常情况下的最后一条成功消息 | 标记“已提交”；不要等不到 completed 就补打         |
| `success` | `completed`   | 驱动明确报告 Printed / Completed，且无冲突状态          | 标记“驱动确认完成”，不是物理出纸证明                 |
| `success` | `unknown`     | 提交成功，无法确认最终状态                              | 标记“待核实”；不要自动重发                      |
| `failed`  | `pending`     | `PRINT_TIMEOUT` 软超时，任务仍在执行                 | 告警并等待，不能按失败重发                       |
| `failed`  | `failed`      | 本轮执行、接单或校验失败                               | 按错误码处理。卡死或中断先核实现场，不能仅凭 failed 认定未出纸 |

`EnablePrintCompletionConfirm` 默认 `false`。开启后，先记录 `queued`，再按设备、随机作业名和匹配的系统作业号约每 2 秒检查一次，默认最多 5 分钟（1–120 分钟）。瞬时错误、缺纸、离线、暂停或需要干预时继续观察；删除、连续三次未找到、等待超时等为 `unknown`。完成确认不会撤销成功台账。

### 7.2 PrintTaskResult 完整示例与字段

以下对应[完整任务示例](#task)：假设本机允许云端覆盖、选中了 A4 设备、PDF 共 4 页。首条结果为 `queued`；若后续确认完成，会用同一 `taskId` 再报告 `completed`。

```json
{
  "eventType": "PrintTaskResult",
  "clientId": "3f2a1b0c-9d8e-4f7a-8b6c-5d4e3f2a1b0c",
  "timestamp": "2027-01-01T08:00:02Z",
  "data": {
    "taskId": "order-20270101-0001",
    "status": "success",
    "finalStatus": "queued",
    "printerName": "HP LaserJet",
    "devicePath": "\\\\192.168.1.50\\hp-01",
    "effectiveParam": {
      "paperSize": "A4",
      "orientation": "Portrait",
      "copies": 2,
      "colorMode": "Monochrome",
      "duplex": "None",
      "pageRange": "",
      "pagesPerSheet": 1,
      "scaleMode": "FitToPaper",
      "customScalePercent": 100
    },
    "errorCode": "",
    "errorMsg": "",
    "printCostMs": 842,
    "totalPages": 4,
    "printedSheets": 4,
    "copies": 2,
    "fileBytes": 125678,
    "fileHashEcho": "9f2c1e7d8a6b5c4d3e2f1a0b9c8d7e6f5a4b3c2d1e0f9a8b7c6d5e4f3a2b1c0d",
    "attempt": 1,
    "targetFallback": false,
    "routeReason": "rule",
    "routeDetail": ""
  }
}
```

| 字段               | 类型          | 说明                                                                               |
| ---------------- | ----------- | -------------------------------------------------------------------------------- |
| `taskId`         | string      | 任务 ID；非法报文无法提取时为 `unknown`                                                       |
| `status`         | string      | 见 [状态表](#result)                                                                 |
| `finalStatus`    | string      | 见 [状态表](#result)                                                                 |
| `printerName`    | string      | 实际打印机名称（从 Windows 队列/路由配置取）；失败且未路由时为空串                                           |
| `devicePath`     | string      | 本次选定的设备路径，不代表已出纸；未路由时为空串                                                         |
| `effectiveParam` | object/null | 最终生效打印参数（9 字段）；失败且未进入参数合并时为 `null`                                               |
| `errorCode`      | string      | 错误码（[错误码表](#errors)）；无错误为空串                                                      |
| `errorMsg`       | string      | 可读错误/告警说明；成功但 `unknown` 时也可能带确认失败原因                                              |
| `printCostMs`    | long        | 本次执行尝试耗时（毫秒，包含路由、下载、渲染与提交打印；不包含后台完成确认轮询）；队列直接生成的取消/溢出/中断/超时告警/非法报文事件未测量，为 0      |
| `totalPages`     | int         | 页码过滤后实际送打页数                                                                      |
| `printedSheets`  | int         | N-up 合并后的逻辑版面数（不含份数；`ceil(totalPages / pagesPerSheet)`）                          |
| `copies`         | int         | 最终生效份数                                                                           |
| `fileBytes`      | long        | 源 PDF 文件字节数（校验通过后、打印前的大小）                                                        |
| `fileHashEcho`   | string      | 实际打印文件 SHA256（纯十六进制，不带 `sha256:` 前缀）；仅在提供有效 `fileHash`、校验通过且文件未超过打印大小上限后填充，否则为空串 |
| `attempt`        | int         | 当前是第几次尝试（从 1 开始）；自动重试时递增；队列侧生成的事件通常为 1                                           |
| `targetFallback` | bool        | `true` 表示云端指定的 `targetDevicePath` 未生效，实际选择了其它打印机                                 |
| `routeReason`    | string      | 见[选机与备用切换](#route)；尚未路由时为空串                                                      |
| `routeDetail`    | string      | 路由过程可读说明（排除/切换原因，多条以“；”拼接）；无备注时为空串                                               |

> `PrintTaskReportData.retryable` 是客户端内部字段（标记 `[JsonIgnore]`），不会出现在上报 JSON 中。

**对账示例**：选中 5 页、每版 2 页、2 份，`totalPages=5`、`printedSheets=3`、`copies=2`。`printedSheets` 未乘份数，未按双面折算，不是实际耗纸计数。队列直接生成的拒绝、超时或取消事件可能保留空串、0 或 `null`，不要强制要求打印机和文件字段非空。

### 7.3 客户端重试与云端重发

- **本地重试**：仅下表标“是”的 6 个错误码。总尝试次数为 `1 + MaxPrintRetries`（默认 3 次，最多 6 次），第 n 次失败等待 `PrintRetryBackoffSeconds × n` 秒，默认先等 5 秒、再等 10 秒。可重试的中间失败不上报；`attempt` 是本轮尝试序号，不是云端重发次数。
- **任务超时**：每次尝试独立计时。10 分钟软超时仅告警；硬超时默认 30 分钟，可配 5–240 分钟，可能先于软超时。`PRINT_HUNG` 会阻塞后续消费，原驱动线程可能仍在工作。先核查 Windows 作业和现场再人工恢复。
- **结果去重**：客户端内存最多记录 5000 个 ID。同一轮对 `queued`、`unknown`、`pending` 各记录一次，`completed` 或 `failed` 后抑制后续结果。重新接收同 ID 时重置该 ID 的记录，旧轮次完成确认不能覆盖新轮次。清空成功台账也会清空该记录，但不会撤回已经写入 outbox 的事件。

| 当前证据                          | 服务端如何处理                                                             |
| ----------------------------- | ------------------------------------------------------------------- |
| 只看到连接断开、结果缺失，或 TaskSync 不含该任务 | 不足以证明未打印。先核对积压、下发记录、Windows 作业和现场，不能立即转派另一台客户端                      |
| 本轮确认失败、过期、取消、溢出或中断跳过，且确认未提交   | 修复原因、更新有效期或文件授权，并确认仍需打印后可重发原 ID。尊重用户取消意图                            |
| 已提交、确认未知、卡死线程未结束              | 不自动重发，不因成功台账过期而放行补打。核实后若是全新的补打业务，使用新 ID 关联原订单                       |
| 旧事件延迟到达或新一轮再次失败               | 服务端保存下发轮次、原始事件时间与内容。同轮不得让迟到的 queued 覆盖 completed；跨轮不能只用 taskId 永久去重 |

协议没有业务批次号。建议同一个 `clientId + taskId` 同时只保留一个在途轮次；无法判定轮次的迟到事件留待对账，不自动覆盖新结果。打印机提交与数据库登记不是原子操作，客户端成功台账也有 TTL 和容量限制。

<a id="errors"></a>

### 7.4 错误码字典

错误码位于 `PrintTaskResult.data.errorCode`；服务端应按码做告警分级、补偿或重发决策。

| 错误码                       | 含义                                                        | 客户端自动重试       |
| ------------------------- | --------------------------------------------------------- | ------------- |
| `NO_BIND_PRINTER`         | 未绑定打印机/打印机池为空/无可用路由                                       | 否             |
| `PRINTER_OFFLINE`         | 打印机离线、不可达、设备路径无效                                          | **是**         |
| `PRINTER_BUSY`            | 打印机忙/驱动队列被占用（Win32 错误文本匹配 busy/in use/queue is full/忙/占用） | **是**         |
| `PRINT_SPOOLER_STOP`      | Windows Print Spooler 未运行或状态检查失败（自愈不成功时）                  | **是**         |
| `NETWORK_TIMEOUT`         | 网络超时/取消/Socket/WebSocket 异常                               | **是**         |
| `FILE_DOWNLOAD_FAIL`      | 文件下载失败（HTTP 非成功、404、超时、断点范围错误、大小/长度不符、空文件、超 300MB 等）      | **是**         |
| `DISK_FULL`               | 下载前可用磁盘不足 200MB                                           | **是**         |
| `PRINTER_HARDWARE_ERROR`  | 旧客户端完成确认异常，当前版本保留错误码                                      | 否             |
| `UNSUPPORTED_FILE_FORMAT` | 下载文件前 1024 字节内未找到 `%PDF` 魔数（非 PDF）                        | 否             |
| `PDF_PARSE_ERROR`         | PDF 解析失败（文件损坏或 JSON 异常映射）                                 | 否             |
| `PDF_ENCRYPTED`           | PDF 已加密，客户端不支持密码输入                                        | 否             |
| `PDF_TOO_LARGE`           | PDF 打印前大小超过 200MB                                         | 否             |
| `FILE_HASH_MISMATCH`      | 下载后 SHA256 与 `fileHash` 不一致                               | 否             |
| `PARAM_NOT_SUPPORT`       | 打印机硬件不支持请求的颜色/双面/标准纸张，或渲染像素超上限                            | 否             |
| `PAGE_RANGE_INVALID`      | 页码解析后无有效页（全部越界或格式无效）                                      | 否             |
| `TASK_EXPIRED`            | 任务已过期（`expireAt` 到期或本地超龄）                                 | 否             |
| `TASK_INTERRUPTED`        | 上次运行被中断（断电/崩溃），默认 skip 不重放                                | 否（由云端决定是否重发）  |
| `TASK_CANCELLED`          | 用户在本地取消排队任务                                               | 否             |
| `QUEUE_OVERFLOW`          | 待执行队列已满（50 条）拒绝新任务                                        | 否（云端限流/重发/转投） |
| `PRINT_TIMEOUT`           | 单任务软超时 10 分钟告警（`finalStatus=pending`，非终态）                 | —（客户端继续等待）    |
| `PRINT_HUNG`              | 打印线程硬超时（驱动卡死），队列已阻塞                                       | 否（需人工恢复）      |
| `INNER_EXCEPTION`         | 内部异常/非法报文                                                 | 否             |
| `TOKEN_INVALID`           | Token 无效/过期（下载 401/403 或内部未授权异常映射）                        | 否             |
| `TASK_DUPLICATE`          | 重复任务标识（保留错误码；当前客户端对重复任务直接丢弃，不上报、不产生该码）                    | —             |

> 可重试白名单仅上述 6 个错误码；自动安装已禁用，版本检查不产生 `PrintTaskResult`。

<a id="events"></a>

## 8. 设备、队列和运维事件

本节举例覆盖除 [PrintTaskResult](#result) 外的 8 种事件。所有示例既可作为 WS 文本，也可直接作为 HTTP 上报请求体。设备名、指纹摘要、打印机路径和诊断详情可能含内部信息，建议限制日志与展示权限。

<a id="client-info"></a>

### 8.1 ClientInfo · 客户端上线

```json
{
  "eventType": "ClientInfo",
  "clientId": "3f2a1b0c-9d8e-4f7a-8b6c-5d4e3f2a1b0c",
  "timestamp": "2027-01-01T07:44:00Z",
  "data": {
    "clientVersion": "5.0.15",
    "osVersion": "Microsoft Windows NT 10.0.22631.0",
    "runtimeVersion": "8.0.0",
    "cpuArchitecture": "X64",
    "fingerprintDigest": "a1b2c3d4e5f60718",
    "machineName": "DESKTOP-ABC123"
  }
}
```

| 字段                  | 取值                                                                          |
| ------------------- | --------------------------------------------------------------------------- |
| `clientVersion`     | 客户端程序集版本（三段版本号）                                                             |
| `osVersion`         | `Environment.OSVersion.ToString()`                                          |
| `runtimeVersion`    | `Environment.Version.ToString()`（.NET 8 与 .NET Framework 4.8 下字符串不同）        |
| `cpuArchitecture`   | `RuntimeInformation.ProcessArchitecture.ToString()`，常见为 `X64`/`X86`/`Arm64` |
| `fingerprintDigest` | 机器指纹 SHA256 前 16 位十六进制                                                      |
| `machineName`       | Windows 计算机名                                                                |

<a id="task-sync"></a>

### 8.2 TaskSync · 本地未完成任务快照

```json
{
  "eventType": "TaskSync",
  "clientId": "3f2a1b0c-9d8e-4f7a-8b6c-5d4e3f2a1b0c",
  "timestamp": "2027-01-01T07:44:01Z",
  "data": {
    "pendingTaskIds": ["t1", "t2"],
    "executingTaskIds": ["t2"]
  }
}
```

| 字段                 | 说明                                |
| ------------------ | --------------------------------- |
| `pendingTaskIds`   | 本地待执行队列中的任务 ID + 当前执行中的任务 ID（若存在） |
| `executingTaskIds` | 当前正在执行的任务 ID（无则为空数组；重启恢复后可能为空）    |

`executingTaskIds` 是 `pendingTaskIds` 的子集。示例中有 2 个未完成任务：t1 在排队，t2 在执行，不能相加成 3 个。只统计等待项时应做集合差。该快照在 WS 建连或重新进入轮询成功状态时产生，不是每次任务变化都发。

**列表为空不等于丢单**。任务可能尚未下发、已提交或结果还在上报队列中。首次成功轮询会先触发该快照，再处理本次响应的 `tasks`。快照中的过期任务也可能尚未执行过期检查。

<a id="conn-event"></a>

### 8.3 ConnectionChanged · 连接变化

```json
{
  "eventType": "ConnectionChanged",
  "clientId": "3f2a1b0c-9d8e-4f7a-8b6c-5d4e3f2a1b0c",
  "timestamp": "2027-01-01T07:43:00Z",
  "data": {
    "state": "disconnected",
    "reason": "network",
    "errorCode": ""
  }
}
```

| `state`        | 触发与 `reason`                                                                                                                                             |
| -------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `connected`    | WebSocket 连接建立成功；`reason=""`，`errorCode=""`                                                                                                              |
| `disconnected` | WebSocket 已连接后断开或鉴权失败；`reason` 为 `network` / `serverClose` / `authRejected` / `peerReset` / `heartbeatTimeout`；鉴权告警可带 `errorCode="TOKEN_INVALID"`，其它通常为空 |
| `polling`      | WebSocket 连续失败降级为 HTTP 轮询；`reason="wsFallback"`，`errorCode=""`                                                                                           |

补充说明：

- `network`：连接超时/不可达/TCP 异常等；`peerReset`：对端重置、异常关闭或消息超 4MB 被客户端主动断开；`serverClose`：服务端以非 1008 的 Close 帧关闭；`heartbeatTimeout`：连续 3 次未收到 pong；`authRejected`：握手 401/403 或 Close 1008。

- 用户显式配置为 `HttpPolling` 时，客户端首次轮询成功只进入 `PollingMode` 并触发 `ClientInfo`/`TaskSync`，**不会额外上报 `ConnectionChanged{state:"polling"}`**；该状态事件只用于 WebSocket 降级场景。

- 代码中保留了 `appExit` 常量，但当前实现断开时不产生该事件（程序退出不专门上报）。

- 轮询鉴权失败也可产生 `disconnected/authRejected`。已连接的 WS 遭遇 1008 关闭时，可能先记录断开，再记录带 `TOKEN_INVALID` 的鉴权告警；不要要求每次断开恰好一条事件。结合最近一次心跳、轮询及会话判断在线情况。

<a id="bind"></a>

### 8.4 PrinterBindChanged · 打印机加入或移出

```json
{
  "eventType": "PrinterBindChanged",
  "clientId": "3f2a1b0c-9d8e-4f7a-8b6c-5d4e3f2a1b0c",
  "timestamp": "2027-01-01T07:40:00Z",
  "data": {
    "bindSuccess": true,
    "printerName": "HP LaserJet",
    "devicePath": "\\\\192.168.1.50\\hp-01",
    "printerIp": "192.168.1.50",
    "isBind": true,
    "errorMsg": "",
    "printerOnline": true
  }
}
```

| 字段              | 说明                                 |
| --------------- | ---------------------------------- |
| `bindSuccess`   | 绑定/解绑操作是否成功；加入失败时为 `false` 且仍会上报一次 |
| `isBind`        | `true` 加入打印机池，`false` 移出打印机池       |
| `printerOnline` | 加入时为扫描时的在线状态；移出固定 `false`          |
| `errorMsg`      | 加入失败的原因；移出时携带移出原因（如“用户手动移出打印机池”）   |

> 只有“加入/移出”操作会触发该事件；切换默认打印机、修改路由属性不会触发（修改会本地保存并刷新状态）。

服务端建议按 `clientId + devicePath` 标识打印机；`printerName` 是显示名，`printerIp` 可能为空。移出时 `printerOnline=false` 不是离线探测结果。客户端未提供“获取完整打印机池”接口，绑定事件也不包含 `isDefault`。

<a id="printer-status"></a>

### 8.5 PrinterStatusChanged · 打印机状态变化

```json
{
  "eventType": "PrinterStatusChanged",
  "clientId": "3f2a1b0c-9d8e-4f7a-8b6c-5d4e3f2a1b0c",
  "timestamp": "2027-01-01T07:41:00Z",
  "data": {
    "devicePath": "\\\\192.168.1.50\\hp-01",
    "printerName": "HP LaserJet",
    "isOnline": true,
    "isOutOfPaper": false,
    "isPaperJammed": false,
    "isDoorOpened": false,
    "isBusy": false
  }
}
```

| 字段                                                | 说明                                      |
| ------------------------------------------------- | --------------------------------------- |
| `isOnline`                                        | 非 Offline、非 ServerUnknown、非 Error       |
| `isOutOfPaper` / `isPaperJammed` / `isDoorOpened` | 队列状态标志                                  |
| `isBusy`                                          | `Busy` / `Processing` / `Printing` 任一为真 |

- 状态轮询每 10 秒一次，启动后立即首轮；状态与上次相同不重复上报；队列读取失败（`IsUnknown`）时只更新本地状态，不向云端上报离线（避免误判解绑）。

`devicePath`、`printerName` 用于关联设备。`isBusy=true` 不等于离线；长时间没有变更事件也不能据此自动解除绑定。

<a id="fingerprint"></a>

### 8.6 DeviceFingerprintChanged · 配置完整性

```json
{
  "eventType": "DeviceFingerprintChanged",
  "clientId": "3f2a1b0c-9d8e-4f7a-8b6c-5d4e3f2a1b0c",
  "timestamp": "2027-01-01T07:42:00Z",
  "data": {
    "reason": "signatureMismatch",
    "fingerprintDigest": "a1b2c3d4e5f60718",
    "userAction": "reset"
  }
}
```

| 字段                  | 说明                                                                                        |
| ------------------- | ----------------------------------------------------------------------------------------- |
| `reason`            | `signatureMismatch`：配置签名不匹配（硬件更换/篡改/跨机拷贝）；`signatureFileMissing`：`app.json.sig` 丢失、为空或不可读 |
| `fingerprintDigest` | 当前机器指纹的 SHA256 十六进制前 16 位（读取失败时为 `unavailable`），不泄露原始 CPU/主板序列号                           |
| `userAction`        | `reset` 重置；`resign` 确认可信后解密并重新签名；两者均需二次确认。`exit` 默认取消、Esc 或关闭窗口：配置不变，仅尝试本地记账，下次可信启动后续投    |

<a id="disk"></a>

### 8.7 DiskSpaceLow · 磁盘空间告警

```json
{
  "eventType": "DiskSpaceLow",
  "clientId": "3f2a1b0c-9d8e-4f7a-8b6c-5d4e3f2a1b0c",
  "timestamp": "2027-01-01T07:46:00Z",
  "data": {
    "drive": "C:\\",
    "freeMb": 158
  }
}
```

| 字段       | 说明                                                     |
| -------- | ------------------------------------------------------ |
| `drive`  | 数据目录所在盘符根路径（客户端取临时目录前 3 个字符，形如 `C:\`；JSON 中为 `"C:\\"`） |
| `freeMb` | 当前可用空间（MB）                                             |

- 监控定时器启动 30 秒后首次检查，之后每 60 秒一次；`freeMb < 200` 且未处于告警状态时上报一次并托盘提示；只有回到 `>= 300MB` 才清除告警状态，之后再次跌破 200MB 才会再次上报。

<a id="heal"></a>

### 8.8 SelfHealAction · 自愈与诊断

```json
{
  "eventType": "SelfHealAction",
  "clientId": "3f2a1b0c-9d8e-4f7a-8b6c-5d4e3f2a1b0c",
  "timestamp": "2027-01-01T07:47:00Z",
  "data": {
    "action": "queueClean",
    "target": "HP LaserJet",
    "success": true,
    "trigger": "定时轮询",
    "taskId": "old-job-17",
    "detail": "检查 3 个作业，清理 1 个：old-job-17（卡住（10 分钟无进展））"
  }
}
```

| 字段        | 说明                                                                                                     |
| --------- | ------------------------------------------------------------------------------------------------------ |
| `action`  | `queueClean` 打印队列清理；`spoolerRestart` Print Spooler 自动启动/继续；`networkDiagnose` 网络分层诊断                    |
| `target`  | 打印机名（`queueClean`）；服务名 `Spooler`（`spoolerRestart`）；HTTP 基准地址 `HttpBaseUrl`（`networkDiagnose`）          |
| `success` | `queueClean` 成功上报时固定 `true`；`spoolerRestart` 恢复成功为 `true`；`networkDiagnose` 为链路是否正常（`NetworkOk`）       |
| `trigger` | `queueClean`：`定时轮询` / `手动检查`；`spoolerRestart`：`定时轮询` / `打印前检查`；`networkDiagnose`：`网络恢复` 或 `连接异常（{原因}）` |
| `taskId`  | 仅 `queueClean` 可能携带首个清理作业映射的真实业务 ID，不是随机 Windows 作业名；无则空串                                              |
| `detail`  | 可读详情：清理摘要、服务已恢复说明，或网络诊断结论文本（可能多行）                                                                      |

自动清理默认关闭；定时检查在启动后 5 秒开始，之后每 60 秒一次，卡住判定默认 10 分钟，设为 0 则不清理卡住作业。手动检查和自动清理均只处理**本进程登记并能匹配设备、随机作业名和系统作业号**的异常作业，跳过暂停、离线、缺纸或需要人工干预的作业。清理成功不等于原任务失败或已重打。

- `spoolerRestart` 表示 Windows 打印服务已被启动或恢复，不表示客户端远程接受“重启服务”指令。定时检查和打印前检查都可能触发恢复。
- `networkDiagnose` 的 `success` 反映链路检查结果，不代替 WS 握手和业务鉴权。自动诊断对连接异常延迟 3 秒触发，自动检查间隔至少 60 秒；“关于与更新”里的本地诊断报告不是另一种上行事件。

<a id="version"></a>

## 9. 版本检查

客户端后台服务启动后异步检查，也可从“关于与更新”手动触发。主机为空或 HTTP 基址不符合部署策略时跳过。请求不附加 Authorization，超时 15 秒，不跟随重定向。

```http
GET /api/client/version?clientId=3f2a1b0c-9d8e-4f7a-8b6c-5d4e3f2a1b0c&currentVersion={currentVersion} HTTP/1.1
Host: print.example.com:8443
```

将 `{currentVersion}` 替换为当前客户端三段版本号，不带 `v`。服务端返回 2xx、最多 64 KB 的 UTF-8 JSON 对象，不能包在 `data` 下。没有更新时可直接返回：

```json
{"hasUpdate":false}
```

有更新时：

```json
{
  "hasUpdate": true,
  "forceUpdate": false,
  "version": "6.0.0",
  "downloadUrl": "https://print.example.com/downloads/setup_6.0.0.exe",
  "signature": "sha256:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
  "releaseNotes": "修复若干打印问题并优化稳定性。"
}
```

| 字段             | 类型     | 说明                                                        |
| -------------- | ------ | --------------------------------------------------------- |
| `hasUpdate`    | bool   | 是否有新版本                                                    |
| `forceUpdate`  | bool   | 是否触发强更新提醒（仅 `hasUpdate=true` 时有意义）                        |
| `version`      | string | 目标版本号，可带 `v` 前缀；去掉前缀后只允许数字与 `.`，可解析且必须高于客户端当前版本，否则客户端不会更新 |
| `downloadUrl`  | string | 升级安装包下载地址；当前界面仅展示更新信息，不自动下载                               |
| `signature`    | string | 旧版 SHA256 摘要字段（可选），不作为可信发布者签名                             |
| `releaseNotes` | string | 版本更新说明                                                    |

版本比较使用数字版本（至少三段，也允许四段，可带 `v` 前缀）。目标无效或不高于当前版本时按无更新处理。`forceUpdate=true` 仅提醒，不禁用打印。**当前没有自动下载、安装或执行升级包的入口**，不能把摘要当成发布者签名；升级应由管理员核验后手动部署。

官方发布物为每用户 MSI 安装包（`CloudPrintClient-<版本>-win-x64.msi`）：安装向导提供「更改」按钮选择安装目录，默认 `%LocalAppData%\Programs\CloudPrintClient`，所选目录需当前用户有写入权限；静默安装可用 `msiexec /i CloudPrintClient-<版本>-win-x64.msi INSTALLFOLDER="D:\Apps\CloudPrintClient" /qn` 指定路径。安装后创建开始菜单与桌面快捷方式，支持从 Windows「应用和功能」或开始菜单卸载入口卸载；卸载不删除 `%LocalAppData%\CloudPrintClient` 用户数据目录。构建脚本为仓库根目录的 `build-msi.ps1`，安装包定义位于 `Installer/CloudPrintClient.wxs`。

<a id="troubleshoot"></a>

## 10. 联调验收和故障定位

### 10.1 建议用例（服务端联调清单，不是实测记录）

使用隔离测试环境、可控打印队列和无敏感内容的单页 PDF。每组独立用例使用新任务 ID。不要对生产订单反复投递。

| 场景         | 输入或操作                                    | 应观察到的结果                                             |
| ---------- | ---------------------------------------- | --------------------------------------------------- |
| 空轮询        | HTTP 200，`{"tasks":[]}`                  | 进入轮询成功状态，首次上报 ClientInfo、TaskSync；不会创建任务            |
| 对比两种 204   | report 返回 204；poll 返回 204                | 前者成功，后者缺少 tasks，停止轮询                                |
| 实时任务       | 完成 101，回应文本 pong，再发送一条 printTask         | 下载 PDF，收到事件信封。若 WS 写出成功，不应要求另一次 HTTP 回调             |
| 本地覆盖开关     | 本地 1 份，云端 2 份，分别在开关关闭和打开时用不同 ID 测试       | 比对 effectiveParam.copies，分别为 1 和 2                  |
| 同 ID 重复下发  | 在等待中及成功台账有效期内重发相同任务                      | 不再次打印，不应等待 TASK_DUPLICATE 回执                        |
| 失败后同 ID 纠正 | 测试订单下发过期时间，收到 TASK_EXPIRED；核实未提交后修正有效期再发 | 原 ID 可重新受理，上一轮 failed 不应遮盖新结果                       |
| 异源文件       | 先用未授权文件源，再配置测试白名单；服务端仅记录凭据头是否存在          | 未授权源拒绝；授权的异源请求不应带设备 Token 或下载鉴权头                    |
| 故意提供错误摘要   | 对测试 PDF 传不匹配的 64 位 SHA-256               | FILE_HASH_MISMATCH；不进入打印，也不在本轮内部自动重试                |
| 完成确认       | 分别关闭、打开本地确认                              | 关闭时 queued 即可结束；打开后可追加 completed 或 unknown，不将离队当成成功 |
| 上报暂不可用     | 轮询模式下 report 暂回 503，再恢复 204              | 可见积压与补投；按事件幂等处理，不应再触发一次打印                           |

### 10.2 现场排障顺序

| 现象                             | 先检查什么                                                                                  |
| ------------------------------ | -------------------------------------------------------------------------------------- |
| Java 收到 `//ws/admin`、提示找不到静态资源 | [核对端点与代理路径](#connect)。确认连接发起方，设备端应为单斜杠 `/ws/client?clientId=…`，且必须完成 WebSocket Upgrade |
| ping 正常，WS 返回 200 / 302 / 404  | 查看握手实际返回内容、认证过滤器与代理 Upgrade 头。没有实现 WS 时选择 HTTP 轮询，不要等待自动降级                             |
| 服务端反复返回 401/403                | 区分握手、poll、report 和文件下载。检查 Token 是否重复带 Bearer、代理是否保留头、文件是否异源。版本查询和代理探测没有设备 Token        |
| 显示已连接但没有任务                     | 核对 clientId 与通道，检查 WS 下行 type/data 或 poll 顶层 tasks，确认任务 ID 非空、未重复、未命中成功台账              |
| 任务收到却没有访问下载服务                  | 先查队列暂停或阻塞、过期、绑定、选机和在线检查，再核对额外下载源、协议、端口与日志。打印机检查早于下载                                    |
| 收到陌生的 `test-` 任务结果             | 本地测试页用 `test-` 加 32 位 GUID 生成 ID，直接使用本地 PDF、所选打印机与本地参数，仍走结果上报。不要自动创建或核销云端订单            |
| 任务已打印，HTTP report 没有请求         | 先查 WS 上行事件，再看客户端上报积压。HTTP 不是每条事件的第二份记录。不要为验证回调直接重发任务                                   |
| 打印机状态长期不更新                     | 先核对设备路径、池内绑定、队列是否可读和上报积压。无状态变化不会定时全量上报                                                 |
| 结果长期为 queued、unknown 或 pending | 先对照[状态表](#result)核实完成确认开关、驱动作业与上报积压；不能统一视为失败                                           |
| 存储故障或 PRINT_HUNG 阻塞            | 前者保留数据库修复后重启；后者先检查驱动线程与在途作业，再决定是否人工恢复。两种情况都不要直接删除台账                                    |

排障请保留脱敏后的 `clientId`、`taskId`、客户端版本、事件 UTC 时间、通信模式、请求路径、HTTP 状态码或 WS 关闭码。对照客户端日志、网关访问日志和服务端事件记录，区分“请求没有发出”“请求被转发到错误路径”“事件已发但尚未入库”。

<a id="config"></a>

## 附录 A · 影响联调的本地配置

以下为 `config/app.json` 配置，不是服务端请求或响应。优先在客户端界面调整；手改文件会触发配置完整性检查。页面输入有约 2 秒的自动保存等待时间，校验不通过时请先处理错误提示。

### A.1 根配置

| 配置项                             | 默认值                                                                                             | 说明                                                                                                                                                                                     |
| ------------------------------- | ----------------------------------------------------------------------------------------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| `ClientId`                      | 新 GUID                                                                                          | 客户端唯一标识；缺失/为空会重新生成默认配置；重置配置时保留                                                                                                                                                         |
| `CloudServerConfig`             | 见 A.2                                                                                           | 云服务连接与鉴权配置                                                                                                                                                                             |
| `PrinterBind`                   | `[]`                                                                                            | 打印机池（默认 + 备用）；每项含 `PrinterName`、`DevicePath`、`PrinterIp`、`IsDefault`、`PaperSizes`、`ColorMode`（空/`Monochrome`/`Color`）、`Duplex`（空/`Simplex`/`Duplex`）、`TaskTypes`、`Priority`（0–99，默认 0） |
| `PrinterRouting`                | `AutoRoute=true`, `FailoverEnabled=true`, `FailoverOnBusy=true`                                 | 多打印机路由/故障切换开关                                                                                                                                                                          |
| `SelfHeal`                      | `QueueAutoClean=false`, `StuckJobMinutes=10`, `SpoolerAutoRestart=true`, `NetworkDiagnose=true` | 自愈开关；`StuckJobMinutes` 合法范围 0–120（0 不清理卡住作业）                                                                                                                                           |
| `LocalPrintParam`               | 见 A.3                                                                                           | 本地默认打印参数                                                                                                                                                                               |
| `AllowCloudOverrideParam`       | `false`                                                                                         | 是否允许云端 `printParam` 覆盖本地参数                                                                                                                                                             |
| `EnablePrintCompletionConfirm`  | `false`                                                                                         | 是否在提交打印后轮询确认结果并追加 `completed/unknown` 上报                                                                                                                                               |
| `AutoStart`                     | `true`                                                                                          | 开机自启（写当前用户 Run 注册表，无需管理员权限）                                                                                                                                                            |
| `PrintCompletionTimeoutMinutes` | `5`                                                                                             | 完成确认超时（界面范围 1–120 分钟）；超时上报 `unknown`                                                                                                                                                   |
| `MaxPrintRetries`               | `2`                                                                                             | 可重试故障自动重试次数（0–5）；总尝试次数 = 次数 + 1                                                                                                                                                        |
| `PrintRetryBackoffSeconds`      | `5`                                                                                             | 重试退避基数秒（1–300）；第 N 次失败后等 `基数 × N` 秒                                                                                                                                                    |
| `InterruptedTaskPolicy`         | `"skip"`                                                                                        | 断电/崩溃中断任务策略：`skip` 不重放并上报 `TASK_INTERRUPTED`；`retry` 重新入队（可能重复出纸）                                                                                                                      |
| `TaskLedgerTtlHours`            | `24`                                                                                            | 成功提交台账 TTL 小时（运行时收敛 1–720）                                                                                                                                                             |
| `TaskLedgerCapacity`            | `10000`                                                                                         | 成功提交台账容量上限（运行时收敛 10–1000000）                                                                                                                                                           |
| `PrintHardTimeoutMinutes`       | `30`                                                                                            | 打印线程硬超时分钟（5–240）；超时上报 `PRINT_HUNG` 并阻塞队列                                                                                                                                               |
| `PrintFileRetentionDays`        | `0`                                                                                             | 临时 PDF 保留天数（0–365；0 表示打印后删除，定期清理仍会清掉超过 1 小时的 PDF 与超过 1 天的 `.part`）                                                                                                                     |
| `CustomPaperSizes`              | 3 项默认纸张                                                                                         | 每项 `Name`、`WidthMm`、`HeightMm`、`Description`；默认 `241x280mm`/`241x140mm`/`241x93mm`；与云端 `paperSize` 按 `Name` 匹配（忽略大小写）；启动时会去重、迁移旧默认 `240x140mm` 为新默认集                                   |
| `LogFormat`                     | `"Text"`                                                                                        | 日志格式：`Text` 或 `Json`                                                                                                                                                                   |
| `LogLevel`                      | `"Info"`                                                                                        | 日志级别：`Debug`/`Info`/`Warn`/`Error`，可运行时切换并立即生效                                                                                                                                         |
| `Hotkey`                        | `"Ctrl+Alt+P"`                                                                                  | 全局唤起热键，格式如 `Ctrl+Alt+Shift+Win+P`（修饰键 Ctrl/Alt/Shift/Win，主键 A-Z/0-9/F1-F12）                                                                                                            |
| `WindowState`                   | 默认位置尺寸                                                                                          | 窗口位置、尺寸与选中页签（`Left`/`Top`/`Width`/`Height`/`SelectedTab`）                                                                                                                              |

### A.2 `CloudServerConfig`

| 配置项                         | 默认值           | 说明                                                                                                                                        |
| --------------------------- | ------------- | ----------------------------------------------------------------------------------------------------------------------------------------- |
| `DeploymentMode`            | `"Public"`    | 部署环境：`Public`（公网，仅 HTTPS/WSS）或 `Intranet`（内网，允许 HTTP/WS）；忽略大小写，非法值加载/保存时归一化为 `Public`                                                     |
| `ServerAddr`                | `""`          | 服务器主机 IP/域名，可带 `http(s)://`/`ws(s)://` 前缀选择协议；公网仅允许 HTTPS/WSS（裸主机自动 HTTPS/WSS），内网允许 HTTP/HTTPS/WS/WSS 及裸主机（默认 HTTP/WS）；不可填端口/路径；IPv6 用方括号 |
| `Port`                      | `8080`        | 端口 1–65535                                                                                                                                |
| `Token`                     | `""`          | Bearer Token（持久化 DPAPI 加密；运行时内存明文）                                                                                                        |
| `ConnectMode`               | `"WebSocket"` | `"WebSocket"` 或 `"HttpPolling"`（忽略大小写）；.NET Framework 在 OS < 6.2 时强制轮询                                                                    |
| `PollInterval`              | `5000`        | 轮询间隔毫秒（界面按秒 1–3600 填写；运行时收敛 1000–3600000ms）                                                                                               |
| `DownloadAuthHeader`        | `""`          | 同源下载鉴权头，`X-…: value`、`Authorization: value` 或裸 Token（DPAPI 加密）                                                                            |
| `DownloadAllowedOrigins`    | `[]`          | 额外下载源字符串数组；公网仅允许 HTTPS，内网允许 HTTP/HTTPS；按部署模式过滤、去重，精确匹配且不携带客户端凭据，见 [下载规则](#download)                                                       |
| `AllowUntrustedCertificate` | `false`       | 旧版兼容字段，始终忽略并归一化为 `false`，两种部署模式都严格校验证书                                                                                                    |
| `ProxyConfig`               | 见下            | 代理配置                                                                                                                                      |

`ProxyConfig`：

| 配置项        | 默认值     | 说明                 |
| ---------- | ------- | ------------------ |
| `Enabled`  | `false` | 是否启用代理             |
| `Address`  | `""`    | 代理主机               |
| `Port`     | `0`     | 代理端口               |
| `Username` | `""`    | 代理用户名（导出配置时清除）     |
| `Password` | `""`    | 代理密码（持久化 DPAPI 加密） |

### A.3 `LocalPrintParam`

| 配置项                  | 默认值            | 说明                                      |
| -------------------- | -------------- | --------------------------------------- |
| `PaperSize`          | `"A4"`         | 本地默认纸张；可选标准 `A4/B5/A5/A3` 或自定义纸张 `Name` |
| `Orientation`        | `"Portrait"`   | `Portrait`/`Landscape`                  |
| `Copies`             | `1`            | 份数 1–99                                 |
| `ColorMode`          | `"Monochrome"` | `Monochrome`/`Color`                    |
| `Duplex`             | `"None"`       | `None`/`LongEdge`/`ShortEdge`           |
| `PageRange`          | `""`           | 页码范围，空为全部                               |
| `PagesPerSheet`      | `1`            | 1/2/4/9                                 |
| `ScaleMode`          | `"FitToPaper"` | `FitToPaper`/`ActualSize`/`Custom`      |
| `CustomScalePercent` | `100`          | 10–200                                  |

### A.4 保存、备份与身份

- 本地配置受签名保护；Token、代理密码、下载鉴权头通过 Windows DPAPI 按当前用户加密保存。签名不匹配或丢失时默认取消退出，只有确认可信时才重签。签名告警中的“重置”保留 `ClientId`，清除原凭据与绑定。
- 导出和导入都会清除 Token、代理用户名与密码、下载鉴权头。导入时若备份 `ClientId` 与当前相同会检查签名；不同 ID 的备份不会执行这项校验，且会采用备份中的 ID。只导入可信备份，避免两台设备使用同一 ID。
- 新建默认配置会生成新 ID。不要把硬件指纹摘要、机器名、IP 或客户端 ID 单独当作设备授权凭据。

<a id="sources"></a>

## 附录 B · 数据目录和源码索引

数据根目录：`%LocalAppData%\CloudPrintClient\`；`config`、`temp`、`data` 目录 ACL 会收紧为仅当前用户完全控制（失败仅记录日志，不阻断启动）。

| 路径                                                      | 内容                                                                                                                        |
| ------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------- |
| `config/app.json`                                       | 客户端配置（PascalCase；敏感字段 DPAPI 密文）                                                                                           |
| `config/app.json.sig`                                   | 配置 JSON 的 HMAC-SHA256 签名（十六进制）                                                                                            |
| `logs/`                                                 | 运行日志（Text 或 JSON 格式，按日期/体积换卷，7 天自动清理）                                                                                     |
| `temp/`                                                 | 任务临时 PDF（`task_{taskId}_{guid}.pdf`）、下载分片（`.part`）、测试页 PDF 等                                                              |
| `temp/pending_tasks.json`                               | 旧版恢复或异常时保留的任务快照；不能凭该文件绕过 SQLite 故障继续打印                                                                                    |
| `temp/report_outbox.json` / `temp/processed_tasks.json` | 旧版 JSON 上报与台账数据，供迁移使用                                                                                                     |
| `data/client.db`（及 `-wal`/`-shm`）                       | SQLite 本地数据库（WAL 模式）：`report_outbox`（待投递事件）、`pending_tasks`（未处理任务快照）、`processed_tasks`（已成功提交 taskId 去重台账）；数据库损坏时保留原库并阻塞打印 |
| `dumps/`                                                | 崩溃 minidump，仅保留最近 5 个（写失败/内存耗尽时跳过）                                                                                        |

数据库结构版本为 **3**。迁移时移除与未完成快照对应的旧台账占位；无法判断的其它旧记录保留至过期或容量淘汰。不应靠删除库或清空成功台账来恢复自动接单。

| 核对内容             | 实现入口（相对主项目目录）                                                                                                                                                            |
| ---------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| 地址、通信、心跳与轮询      | [Models/AppConfig.cs](../Models/AppConfig.cs) · [Services/CloudConnectionService.cs](../Services/CloudConnectionService.cs)                                              |
| 请求授权、白名单、续传      | [OriginPolicy.cs](../Services/OriginPolicy.cs) · [FileDownloadService.cs](../Services/FileDownloadService.cs)                                                            |
| 任务字段和执行流程        | [PrintModels.cs](../Models/PrintModels.cs) · [TaskQueueService.cs](../Services/TaskQueueService.cs) · [PrintService.cs](../Services/PrintService.cs)                     |
| 选机和设备状态          | [PrinterRouter.cs](../Services/PrinterRouter.cs) · [PrinterService.cs](../Services/PrinterService.cs)                                                                    |
| 事件字段、触发和投递       | [ReportModels.cs](../Models/ReportModels.cs) · [App.cs](../App.cs) · [ReportService.cs](../Services/ReportService.cs)                                                    |
| 成功台账、结果去重和存储     | [ProcessedTaskLedger.cs](../Services/ProcessedTaskLedger.cs) · [ReportIdempotencyGuard.cs](../Services/ReportIdempotencyGuard.cs) · [LocalDb.cs](../Services/LocalDb.cs) |
| 错误码、JSON 规则、版本检查 | [Common.cs](../Utils/Common.cs) · [UpdateService.cs](../Services/UpdateService.cs)                                                                                       |
| 配置、诊断和离线回归       | [ConfigService.cs](../Services/ConfigService.cs) · [NetworkDiagnostics.cs](../Services/NetworkDiagnostics.cs) · [Tests/Program.cs](../Tests/Program.cs)                  |
