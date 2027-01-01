namespace CloudPrintClient.Docs;

/**内置帮助与API文档*/
public static class HelpContent
{
    public const string Html = """
<!DOCTYPE html>
<html lang="zh-CN">
<head>
<meta charset="utf-8">
<title>云打印客户端 使用教程</title>
<style>
  body { font-family: "Microsoft YaHei", sans-serif; margin: 0; display: flex; }
  nav { width: 200px; background: #f4f6f8; padding: 16px 8px; border-right: 1px solid #e0e4e8; position: fixed; top:0; bottom:0; overflow-y:auto; }
  nav a { display: block; padding: 8px 10px; color: #2c3e50; text-decoration: none; border-radius: 4px; font-size: 13px; }
  nav a:hover { background: #dce8f5; }
  main { margin-left: 216px; padding: 24px 32px; max-width: 760px; line-height: 1.7; color: #333; }
  h1 { font-size: 22px; border-bottom: 2px solid #4a90d9; padding-bottom: 8px; }
  h2 { font-size: 18px; color: #2c5aa0; margin-top: 32px; }
  h3 { font-size: 15px; }
  code, pre { background: #f5f5f5; font-family: Consolas, monospace; font-size: 12.5px; }
  pre { padding: 10px 14px; border-radius: 6px; overflow-x: auto; border: 1px solid #e0e0e0; }
  table { border-collapse: collapse; width: 100%; font-size: 13px; margin: 8px 0; }
  th, td { border: 1px solid #d9dde2; padding: 6px 10px; text-align: left; }
  th { background: #eef3f9; }
  .tip { background: #fff8e1; border-left: 4px solid #f0ad4e; padding: 8px 14px; margin: 10px 0; border-radius: 4px; }
  .warn { background: #fdecea; border-left: 4px solid #d9534f; padding: 8px 14px; margin: 10px 0; border-radius: 4px; }
</style>
</head>
<body>
<nav>
  <a href="#c1">1. 客户端安装部署</a>
  <a href="#c2">2. 云服务器配置教程</a>
  <a href="#c3">3. 局域网打印机绑定</a>
  <a href="#c4">4. 对接开发说明</a>
  <a href="#c5">5. 软件更新说明</a>
  <a href="#c6">6. 任务队列与可靠性策略</a>
  <a href="#api">附：后端对接 API 文档</a>
  <a href="#err">附：错误码对照表</a>
</nav>
<main>

<h1>云打印客户端 使用教程</h1>
<p>本客户端部署在 Windows 终端上，接收云服务下发的 PDF 打印任务，调用局域网打印机完成打印，并将结果反馈给后台。</p>

<h2 id="c1">1. 客户端安装部署</h2>
<h3>软件安装</h3>
<ol>
<li>推荐使用官方 MSI 安装包 <code>CloudPrintClient-&lt;版本&gt;-win-x64.msi</code>。双击后按安装向导选择安装路径：默认是 <code>%LocalAppData%\Programs\CloudPrintClient</code>，可点击「更改」选择其他文件夹，所选目录需当前用户有写入权限（每用户安装，默认无需管理员权限）。安装后创建开始菜单和桌面快捷方式；也可将发布目录中的 <code>CloudPrintClient.exe</code> 与 <code>pdfium.dll</code> 一起复制作为绿色版使用。</li>
<li>双击运行后客户端驻留系统托盘，主窗口关闭按钮只会最小化到托盘，不会退出程序。</li>
<li>数据目录位于 <code>%LocalAppData%\CloudPrintClient</code>（config / logs / temp / data 数据库 / dumps）。</li>
<li>卸载：在 Windows「设置 → 应用 → 已安装的应用」中找到「云打印客户端」点击卸载，或打开开始菜单中的「CloudPrintClient」文件夹运行「卸载云打印客户端」；也可执行 <code>msiexec /x {产品代码}</code>。卸载会移除程序和快捷方式，不会删除 <code>%LocalAppData%\CloudPrintClient</code> 用户数据目录。</li>
</ol>
<h3>开机自启</h3>
<p>托盘右键菜单底部勾选「开机自动启动」，写入当前用户注册表（HKCU\...\Run），无需管理员权限。</p>
<div class="tip">提示：全局热键 <b>Ctrl+Alt+P</b> 可随时快速唤起主窗口。</div>

<h2 id="c2">2. 云服务器配置教程</h2>
<ol>
<li>打开主界面「云服务配置」页，先选择「部署环境」：公网部署必须使用 https:// 或 wss:// 地址（或直接填写域名自动使用 HTTPS/WSS）；内网部署允许 http://、ws:// 或裸主机（默认 HTTP/WS），仅限可信内网使用。HTTPS/WSS 始终严格校验证书，不能跳过。服务器地址只填 IP 或域名，端口单独填写，默认 8080；更换服务器源后需重新填写凭据。</li>
<li>填写后台下发的鉴权 Token（本地经 Windows DPAPI 加密存储，不会明文落盘）。</li>
<li>通信模式选择：
  <ul>
    <li><b>WebSocket</b>（推荐）：长连接实时接收任务，30s 心跳保活，断线自动指数退避重连（2s/5s/10s…最大 30s）。</li>
    <li><b>HTTP 轮询</b>：按设定的轮询间隔（秒）定时拉取任务，适合受限网络环境。</li>
  </ul>
</li>
<li>点击「测试连接」验证连通性与 Token，结果会明确提示协议不匹配、证书异常、端口不可达、Token 无效或连接超时；协议、证书或配置错误会停止自动重连，请修正并保存配置后重试。</li>
<li>额外下载源：公网仅允许 HTTPS，内网支持 HTTP/HTTPS；额外下载源不携带 Token 或下载鉴权头，客户端不跟随下载重定向。</li>
<li>填写有效的地址与端口后，点击「保存配置」、按 Ctrl+S，或停止输入 2 秒自动保存。连接参数变化后客户端会重连。</li>
</ol>
<h3>代理配置说明（v2.0）</h3>
<p>内网通过代理上网的环境：勾选「启用代理」，填写代理地址、端口及可选的用户名/密码（密码同样 DPAPI 加密存储）。WebSocket 与 HTTP 请求均走该代理。</p>
<h3>配置备份</h3>
<p>「导出配置」将当前运行配置备份为 *.cpcfg。备份不含 Token、代理密码和下载鉴权头；导入会覆盖现有配置，请重新填写所需凭据。</p>

<h2 id="c3">3. 局域网打印机绑定操作教程</h2>
<ol>
<li>确保目标打印机已开机、接入局域网，并已在 Windows「设置-打印机和扫描仪」中添加。</li>
<li>打开「打印机管理」页，点击「扫描打印机」（超时 8 秒）。</li>
<li>在打印机管理和任务队列页，拖动表头分隔线调整列宽，双击分隔线适应内容；拖动标题可换列，不会改变任务执行顺序。手调后列宽固定，超宽可横向滚动。上下拖动两张表之间的短条可调整高度，双击短条还原比例。「重置布局」恢复本页默认列宽、列顺序和高度比例。</li>
<li>在下方「本机打印机」列表选中目标打印机（含名称、设备路径、IP、在线状态），点击「加入打印机池」。加入的第一台自动成为<b>默认打印机</b>，之后加入的为<b>备用打印机</b>。</li>
<li>在上方「打印机池」列表中可选中任意一台，设为默认打印机、移出打印机池，或点击「编辑路由属性」设置它负责的纸张尺寸、色彩 / 双面能力、任务类型和优先级。</li>
<li>加入 / 移出打印机池的结果会立即上报后台（PrinterBindChanged 事件，每台打印机一条）。</li>
<li>点击「打印测试页」可验证端到端通路（生成含 ClientId、时间戳、二维码的内置测试 PDF，走完整打印流程并上报结果）；未选中时打到默认打印机。</li>
</ol>
<h3>多打印机：任务会从哪台打印机出纸</h3>
<ul>
<li>任务指定了 targetDevicePath：优先使用该打印机；它离线、缺纸、卡纸或不可达时，自动改由打印机池中其他空闲可用的打印机出纸。</li>
<li>任务未指定：按「按任务属性自动匹配打印机」开关决定。开启时按纸张、彩色 / 黑白、双面、任务类型选择最匹配的打印机（没有更匹配的就用默认打印机）；关闭时一律使用默认打印机。</li>
<li>「不可用时切换到备用打印机」关闭后，不做任何自动切换，主打印机不可用时任务按原逻辑失败并自动重试。</li>
<li>「忙时也切换」默认开启：上一份文档还在打印时打印机即为「忙」，连续任务会在多台打印机之间轮流出纸。需要同一类文档固定从同一台出纸时请关闭。</li>
<li>没有填写路由属性的打印机视为「不限」，任何任务都可以交给它。建议为票据机、标签机等专用打印机填写纸张尺寸，避免文档任务被切换到专用打印机上。</li>
</ul>
<h3>打印参数与自定义纸张</h3>
<p>「打印参数」左侧设置纸张、份数和排版，右侧设置云端覆盖、完成确认及重试。选择「编辑尺寸」可以逐行添加或移除纸张，标识须与云端一致。保存后可从纸张大小中选择。</p>
<p>「读取打印机默认值」只回填可识别的硬件参数，不立即生效。切换页面会保留当前草稿；关闭客户端前请点击「保存参数」或按 Ctrl+S。「撤销更改」恢复上一次保存的内容。</p>
<h3>常见问题：扫描不到打印机</h3>
<ul>
<li>确认 Windows Print Spooler 服务已启动（services.msc 查找 Print Spooler）。</li>
<li>确认打印机与本机在同一网段，且本机已添加该打印机。</li>
<li>确认 445/9100 等打印相关端口未被防火墙拦截。</li>
<li>启动后每 10 秒检测池内打印机。两张列表按设备路径显示同一份池内状态；未入池设备显示扫描时的状态。<b>未知</b>表示暂时无法读取队列，会自动重试。离线或读取失败不会清除默认打印机。如已卸载，请手动「移出池」。</li>
</ul>

<h2 id="c4">4. 对接开发说明</h2>
<p>客户端将三类事件反馈给云服务端：<b>PrinterBindChanged</b>（绑定变更）、<b>PrintTaskResult</b>（打印任务结果）、<b>PrinterStatusChanged</b>（打印机状态变更，v2.0）。</p>
<ul>
<li>上报双通道：WebSocket 连接直推（优先）；断开时自动降级 HTTP POST <code>/api/client/report</code>。</li>
<li>每条云端下发的打印任务，客户端<strong>一定</strong>回一条 PrintTaskResult（成功或失败），后端需做超时兜底判定。</li>
<li>完整报文格式、字段说明与错误码请查阅下方「后端对接 API 文档」，工程 Docs/API.md 提供了可直接交付后端的完整文档。</li>
</ul>

<h2 id="c5">5. 软件更新说明</h2>
<ol>
<li>客户端启动时会自动调用 <code>/api/client/version</code> 检查更新；也可在「关于与更新」页手动检查。</li>
<li>可选更新为托盘提示，强制更新为弹窗提醒。客户端不下载、不运行安装包，请联系管理员核验发布者后手动升级。</li>
</ol>

<h2 id="c6">6. 任务队列与可靠性策略（v2.2 新增）</h2>
<p>「任务队列」页用于现场排障与人工干预，分为三个区域：</p>
<table>
<tr><th>区域</th><th>内容</th><th>可做的操作</th></tr>
<tr><td>队列状态</td><td>当前处理阶段、尝试次数、下次重试时间</td><td>暂停或恢复后续任务，当前任务及重试不受影响</td></tr>
<tr><td>排队中</td><td>当前任务在首行，等待重试时保留原位；待执行任务按优先级与入队顺序排列。双击可查看详情</td><td>仅可取消或清空待执行任务（上报 <code>TASK_CANCELLED</code>）</td></tr>
<tr><td>最近完成</td><td>最近 50 条本地处理结果，重试过程不重复记录。「已提交」表示已送至 Windows 打印队列，并非确认出纸</td><td>仅查看（本机内存记录）</td></tr>
</table>

<h3>6.1 打印不会被并发执行</h3>
<p>客户端保证<b>同一时刻只有一个打印任务</b>。任务执行超过 10 分钟（软超时）时，只会上报一条
<code>PRINT_TIMEOUT</code> 告警（finalStatus=pending），并<b>继续等待</b>该任务结束，绝不会启动下一个任务。
只有超过硬超时上限（默认 30 分钟，可在「打印参数」页配置）才判定打印线程卡死，此时：</p>
<ol>
<li>上报 <code>PRINT_HUNG</code> 终态结果；</li>
<li>队列<b>停止消费</b>并弹窗告警；</li>
<li>您需要检查打印机与 Print Spooler，清理残留作业后在「任务队列」页点击<b>「强制恢复（卡死）」</b>。</li>
</ol>
<div class="warn">强制恢复意味着您接受「卡死的打印线程可能仍存活、可能与后续任务重叠输出」的风险，请务必先确认打印机已恢复正常。</div>

<h3>6.2 失败自动重试</h3>
<p>仅对<b>临时性故障</b>自动重试（次数与退避间隔在「打印参数」页配置，默认 2 次、退避基数 5 秒）：
<code>PRINTER_OFFLINE</code> / <code>PRINTER_BUSY</code> / <code>PRINT_SPOOLER_STOP</code> /
<code>NETWORK_TIMEOUT</code> / <code>FILE_DOWNLOAD_FAIL</code> / <code>DISK_FULL</code>。
确定性错误（PDF 损坏/加密/超大、参数不支持、页码非法）不会重试，避免无意义重打。</p>

<h3>6.3 断电/崩溃后不会重复出票</h3>
<p>v2.2 默认策略 <code>skip</code>：上次运行期间「执行中被中断」的任务<b>不再自动重放</b>，
而是上报 <code>TASK_INTERRUPTED</code> 交由云端决定是否重发。若要恢复 v2.1 的自动重放行为，
可在「打印参数」页把「断电中断任务策略」改为 <code>retry</code>（注意：可能重复出票）。</p>
<p>同时客户端维护一份<b>持久化去重台账</b>（本地数据库 <code>data/client.db</code> 的 <code>processed_tasks</code> 表，
带 24h TTL 与容量上限），仅登记成功提交 Windows 的任务；失败、取消、中断或溢出后可由云端核对并用原 ID 重发。数据库异常时停止接单，修复后重启。</p>

<h3>6.4 事件上报不会丢</h3>
<p>所有上报事件先写入<b>本地小数据库</b>（<code>data/client.db</code>，SQLite；打印结果为同步提交）再发送，发送成功才删除该条记录。
查看状态栏「上报：正常 / 积压 N」即可判断投递是否通畅：</p>
<ul>
<li>显示积压说明云服务不可达或 Token 失效，事件已持久化，网络恢复后自动续投；</li>
<li>点击状态栏「上报：积压 N」可打开积压明细，必要时一键清理；</li>
<li>退出程序时客户端会在后台最多排水 2 秒，未投完的留待下次启动续投；</li>
<li>可在「关于与更新」页点击「一键诊断」查看 outbox 积压明细与所用存储后端。</li>
</ul>

<h2 id="c7">7. 自动自愈（v2.5 新增）</h2>
<p>客户端在遇到以下几类常见故障时会尝试自行恢复，所有自愈动作都会写入日志（模块名 <code>Printer</code> / <code>Spooler</code> / <code>NetDiag</code>），
并上报 <code>SelfHealAction</code> 事件。三项开关都在「打印机管理」页顶部的「自动自愈」一栏，默认全部开启。</p>
<table>
<tr><th>自愈项</th><th>什么时候触发</th><th>会做什么</th><th>不会做什么</th></tr>
<tr><td>打印队列</td><td>每 60 秒检查一次打印机池内每台打印机的作业队列</td>
<td>默认关闭，仅对本次运行提交并核实身份的作业生效。清理<b>出错作业</b>；清理<b>卡住作业</b>（队首作业显示正在打印、打印机却是空闲，且连续多分钟没有进展，默认 10 分钟，可调）</td>
<td>不动等待缺纸、卡纸、离线或已暂停的作业；不会重新打印被清理的任务</td></tr>
<tr><td>打印服务</td><td>检测到 Windows 打印服务（Print Spooler）停止时（定时检查和每次打印前）</td>
<td>尝试启动服务并等待其运行（30 分钟内最多 3 次）</td><td>权限不足时不会成功，只记录原因；需要客户端以管理员身份运行</td></tr>
<tr><td>网络</td><td>云服务连接出现网络异常时（延迟 3 秒，排除瞬间抖动；持续故障时最多每分钟一次）</td>
<td>依次检测本机网卡、网关、DNS、服务器端口、HTTP 接口、代理，把每一步的结果和结论写入日志；网络正常时立即重连</td><td>不修改本机的网络、DNS 或代理设置</td></tr>
</table>
<div class="warn">被清理的打印作业对应的任务不会自动重新打印。云端会收到 <code>SelfHealAction</code> 事件，其中带有被清理作业的名称；
如需补打，请在业务系统中重新下发该打印任务。</div>
<p>如需手动处理，可在「打印机管理」页选中一台打印机后点击<b>「立即检查打印队列」</b>；在「关于与更新」页点击<b>「一键诊断」</b>可查看网络诊断的逐项结果。</p>

<h2 id="api">附：后端对接 API 文档（客户端反馈结果获取）</h2>
<h3>1. 降级 HTTP 上报接口</h3>
<pre>POST {服务器地址}:{端口}/api/client/report
请求头：
  Content-Type: application/json
  Authorization: Bearer {客户端配置Token}
Body：完整 JSON 上报报文</pre>

<h3>2. 版本检查接口</h3>
<pre>GET {服务器地址}:{端口}/api/client/version?clientId={uuid}&amp;currentVersion={x.x.x}
响应示例（从 5.0.0 更新到 5.0.1）：
{
  "hasUpdate": true,
  "forceUpdate": false,
  "version": "5.0.1",
  "downloadUrl": "http://xxx/setup.exe",
  "signature": "sha256:abc...",
  "releaseNotes": "修复了..."
}</pre>

<h3>3. 报文通用字段</h3>
<table>
<tr><th>字段</th><th>说明</th></tr>
<tr><td>eventType</td><td>PrinterBindChanged / PrintTaskResult / PrinterStatusChanged</td></tr>
<tr><td>clientId</td><td>客户端唯一 ID，终端标识</td></tr>
<tr><td>timestamp</td><td>UTC ISO8601 时间戳</td></tr>
<tr><td>data</td><td>业务数据对象，随 eventType 变化</td></tr>
</table>

<h3>4. 事件报文示例</h3>
<p><b>PrinterBindChanged</b></p>
<pre>{"eventType":"PrinterBindChanged","clientId":"uuid-xxxx","timestamp":"2026-08-19T12:10:00Z",
 "data":{"bindSuccess":true,"printerName":"HP LaserJet","devicePath":"\\\\192.168.1.50\\hp-01",
         "printerIp":"192.168.1.50","isBind":true,"errorMsg":"","printerOnline":true}}</pre>
<p><b>PrintTaskResult</b></p>
<pre>{"eventType":"PrintTaskResult","clientId":"uuid-xxxx","timestamp":"2026-08-19T12:11:00Z",
 "data":{"taskId":"task-xxxx","status":"success","finalStatus":"queued","printerName":"HP LaserJet",
         "devicePath":"\\\\192.168.1.50\\hp-01",
         "effectiveParam":{"paperSize":"A4","orientation":"Portrait","copies":1,"colorMode":"Monochrome",
                           "duplex":"None","pageRange":"1-3,5","pagesPerSheet":1,"scaleMode":"FitToPaper"},
         "errorCode":"","errorMsg":"","printCostMs":1500}}</pre>
<p><b>PrinterStatusChanged</b></p>
<pre>{"eventType":"PrinterStatusChanged","clientId":"uuid-xxxx","timestamp":"2026-08-19T12:12:00Z",
 "data":{"devicePath":"\\\\192.168.1.50\\hp-01","printerName":"HP LaserJet","isOnline":true,
         "isOutOfPaper":false,"isPaperJammed":false,"isDoorOpened":false,"isBusy":false}}</pre>

<h3>5. 后端处理建议</h3>
<ul>
<li>按 eventType 分发处理，按 clientId 区分终端，taskId 关联打印任务记录。</li>
<li>WebSocket 与 HTTP POST 收到的消息处理逻辑完全一致。</li>
<li>按心跳维护客户端在线状态：WebSocket 30s 心跳或 HTTP 轮询携带状态，超过 2 个周期未收到视为离线。</li>
<li>长时间未收到 PrintTaskResult 的任务需做超时兜底（判定客户端离线/任务异常）。</li>
</ul>

<h2 id="err">附：错误码对照表</h2>
<table>
<tr><th>errorCode</th><th>说明</th></tr>
<tr><td>NO_BIND_PRINTER</td><td>客户端没有绑定打印机</td></tr>
<tr><td>FILE_DOWNLOAD_FAIL</td><td>打印文件下载失败</td></tr>
<tr><td>PDF_PARSE_ERROR</td><td>PDF 文件损坏解析失败</td></tr>
<tr><td>PRINTER_OFFLINE</td><td>打印机离线不可用</td></tr>
<tr><td>PRINT_SPOOLER_STOP</td><td>Windows 打印假脱机服务未启动</td></tr>
<tr><td>PARAM_NOT_SUPPORT</td><td>打印机硬件不支持该打印参数</td></tr>
<tr><td>INNER_EXCEPTION</td><td>客户端内部未知异常</td></tr>
<tr><td>TASK_EXPIRED</td><td>任务已过期</td></tr>
<tr><td>TOKEN_INVALID</td><td>服务端 Token 鉴权失败</td></tr>
<tr><td>NETWORK_TIMEOUT</td><td>网络请求超时</td></tr>
<tr><td>DISK_FULL</td><td>本地磁盘空间不足</td></tr>
<tr><td>PRINTER_BUSY</td><td>打印机忙/队列已满</td></tr>
<tr><td>PRINTER_HARDWARE_ERROR</td><td>打印机硬件通用错误（缺纸/卡纸等）</td></tr>
<tr><td>UNSUPPORTED_FILE_FORMAT</td><td>文件格式不支持（非 PDF）</td></tr>
<tr><td>TASK_DUPLICATE</td><td>重复任务 ID</td></tr>
<tr><td>FILE_HASH_MISMATCH</td><td>文件 Hash 校验失败</td></tr>
</table>

</main>
</body>
</html>
""";
}
