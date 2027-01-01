CloudPrintClient 客户端版本管理 & 变更日志

### 产品说明

> 版本：v5.0.15　|　CloudPrintClient · Windows 桌面端 · .NET Framework 4.8 / .NET 8 WPF
> 
> 面向云端开发、联调和运维。以下“客户端行为”以本版代码为准；“服务端建议”用于实现或排障，不表示已有对应接口。示例使用虚构设备、地址及任务，联调时替换为自己的值。
> 
> CloudPrintClient-5.0.15-win-x64.msi 安装包放在：\CloudPrintClient\dist 目录

**客户端主动连接云端。** 服务端通过同一条 WebSocket 连接推送任务，或在客户端轮询时返回任务。客户端从文件服务下载 PDF，交给 Windows 打印队列，再向云端上报事件。客户端没有供服务端反向调用的 HTTP 打印接口。

<img width="2250" height="1300" alt="ccb16584-23ca-4a60-8ba2-6f7eaf6215a2" src="https://github.com/user-attachments/assets/6c06735a-4b46-452d-8b4c-f4ec47ed4d8e" />

图 1：云打印客户端主界面，展示服务连接状态、任务列表与基础操作面板，可查看打印任务实时状态、任务提交记录。
<img width="2250" height="1294" alt="46885b29-a94a-4f68-b83b-3fc1ee3cca59" src="https://github.com/user-attachments/assets/674a3c75-7d25-4329-9215-3fe95549c5c6" />

图 2：云服务配置页面，支持设置服务器地址、代理参数、部署模式（公网 / 内网），管理证书校验、下载源白名单等安全相关配置项。
<img width="2250" height="1304" alt="3cd3606b-0804-4209-b431-2e2ab96214e7" src="https://github.com/user-attachments/assets/a6e6524c-1c79-4be5-b79c-e4b2f4fb1c9a" />

图 3：连接测试与状态诊断界面，可执行连通性检测，区分协议不匹配、证书异常、端口不可达、Token 无效等各类故障提示。
<img width="2254" height="1294" alt="65e0171b-a563-4eb3-9f57-ea75946e41b6" src="https://github.com/user-attachments/assets/a899f398-827f-4311-948d-926437c44aa4" />

图 4：任务台账与作业管理视图，由API推送，展示本地 SQLite 存储的打印任务台账，支持异常作业查看、手动清理匹配的异常打印作业。

<img width="2254" height="1298" alt="735b0653-21b0-4dc7-b41a-72f68ae029e9" src="https://github.com/user-attachments/assets/a4763924-9581-43f3-9519-01cbd822644e" />

图 5：客户端偏好设置界面，包含自动清理策略、版本提醒、UI 显示参数，可开关自动清理异常作业等功能。

<img width="2248" height="1292" alt="45675e80-5fdf-47d1-8c68-286333aad586" src="https://github.com/user-attachments/assets/1af2462d-6d8c-49f2-b128-31bd51e3803a" />

图 6：使用说明，MSI 安装向导界面，支持自定义选择安装目录，提供中文许可协议、安装完成提示，静默部署支持通过 INSTALLFOLDER 指定路径。

<img width="2252" height="1290" alt="9ef29076-1a95-4664-8d27-3fe657e61c52" src="https://github.com/user-attachments/assets/c3fde0bb-51b4-44f2-8638-ef4887adca05" />

图 7：版本与关于页面，展示客户端产品版本、文件版本，查看运行环境信息、安全配置摘要，用于问题排查与版本核对。

* * *

版本管理规则

每次交付客户端新改动时必须升级版本号。在本目录调用一次 `./bump-version.ps1`，默认修订号加一，用户指定更高版本时传 `-Version`。以 `CloudPrintClient.csproj` 的 Version 为准，两个目标框架、测试、重编译与重新打包共用同一版本，不重复递增。交付前核对两个目标 EXE 的产品版本和文件版本。

### 后续维护规则

1. 每次修复、功能或交互修改均升级项目版本；同一批交付共用一个版本。执行 `./bump-version.ps1 -Changes "修改摘要" -ApiChanges "接口核对结果"`，同步主项目、清单、测试和 API 版本。
2. 每次修复后在本文件对应的 `## 版本号` 下追加本机日期、时间、时区和改动，保留历史记录。若脚本生成待补项，交付前必须补齐并核对测试结果。
3. 每次检查 `Docs/API.md`。如有接口、字段、鉴权、重发或状态语义变化，补充说明和示例；无新增或行为变化时只更新版本号。
4. 安全回归：运行 `dotnet run --project Tests/CloudPrintClient.Safety.csproj -c Release -f net48`，再以 `-f net8.0-windows` 运行一次。使用独立临时配置、SQLite、模拟打印和内存连接，不能操作用户打印队列。

* * *

5.0.10

1. 任务仅成功提交后登记；同 ID 失败、取消、过期、中断、溢出后可重收并重置本轮上报护栏。SQLite v3 迁移旧占位，台账或快照出错停止接单，保留现场。
2. 配置签名失败默认取消退出，重置或信任重签需二次确认；先解密再保存，防止重复 DPAPI 加密，禁止加密失败时明文落盘。
3. 手动和自动清理只处理本进程提交且设备、随机作业名和作业号匹配的异常作业；新配置默认关闭自动清理。离队不判完成，暂时故障继续观察。
4. 下载使用同源 HTTPS 或显式授权的额外 HTTPS 源，异源不带凭据；不跳过证书验证或跟随下载重定向。保留版本提醒，禁用自动下载安装。
5. 退出时分步隔离异常，UI 资源在 UI 线程释放，启动线程释放互斥量，重启等待旧进程退出；隔离 WS、心跳、轮询和探测代次。
6. Docs/API.md：同步版本、下载白名单、鉴权和终态/重发规则、存储故障与迁移策略、安装限制；无新增服务端路由。
7. 双目标离线验证：各 179 项原回归及 51 项专项检查。未连接生产云、未用实体打印机或进行跨 Windows 系统实机测试。

5.0.11

1. 新增公网/内网部署模式：公网强制 HTTPS/WSS 并严格校验证书，内网允许 HTTP/WS 且 HTTPS/WSS 仍严格校验证书；测试连接与状态栏明确区分协议不匹配、证书异常、端口不可达、Token 无效；协议/证书/配置致命错误停止自动重连，云配置未变化不自动重试；保留下载白名单与跨域凭据保护。
2. Docs/API.md：补充 DeploymentMode 与公网/内网连接、Token 同源、下载源 HTTP/HTTPS 规则；补充连接失败分类、致命错误停重连、测试连接提示、版本检查限制与 AllowUntrustedCertificate 归一化；无新增服务端路由。
3. 双目标离线验证：Debug 双目标构建均 0 警告 0 错误；net48、net8 Release 安全回归分别 100、101 项通过（含部署模式、白名单凭据、配置归一化、错误分类与致命错误停重连）。本机运行中的 5.0.10 客户端锁定了默认 net48 Release EXE，未强制结束进程，net48 Release 改用替代输出目录构建与测试，并核对两个目标版本均为 5.0.11.0 / 5.0.11。未连接生产云、未使用实体打印机。

5.0.12

1. 云服务配置页重新排版：服务器与代理的地址、端口共用标签行、输入行和校验行；统一字段间距与卡片布局，调整客户端偏好、下载提示在窄窗口内的显示。
2. Docs/API.md：仅调整页面布局及提示显示，未修改接口、字段或通信行为，仅同步版本号。
3. 修正首次载入时的下载源提示；双目标 Release 构建 0 警告 0 错误，net48 / net8 离线回归分别通过 110 / 111 项。新增 10 项离屏检查，覆盖 1126×550、940×540、740×400 的地址与端口对齐、错误换行、代理及轮询展开、底部操作栏和内网提示。未连接生产云、未操作实体打印机或进行跨系统实机验证。

5.0.13

1. 按云打印功能重整后端对接文档，区分已实现的接口、本地功能与服务端建议；未修改通信和打印逻辑。
2. Docs/API.md：按接入、任务、文件、结果、设备事件、版本和联调组织内容；更正握手降级、鉴权、任务快照与补打、哈希示例及存储版本说明，无新增路由或字段。
3. 核对 5 条固定路由及任务指定的下载地址；17 段 JSON 解析通过，核对 9 种事件示例字段、完整任务与打印参数、24 个错误码和 6 个自动重试码，检查 65 个文档链接。双目标 Release 构建 0 警告 0 错误，EXE 产品版本 5.0.13、文件版本 5.0.13.0；net48 / net8 离线回归分别 110 / 111 项通过。未连接生产云、调用 Java 服务或使用实体打印机。

5.0.14

1. 新增 MSI 安装包制作：使用 WiX Toolset 5.0.2 本地工具与 build-msi.ps1，按用户安装到 `%LocalAppData%\Programs\CloudPrintClient`，创建开始菜单/桌面快捷方式及开始菜单卸载入口，支持从 Windows 应用和功能卸载且保留用户数据；帮助内容更新为 MSI 安装说明。
2. Docs/API.md：无新增或变更服务端接口、字段、鉴权、重发或状态语义；补充 MSI 安装/卸载与用户数据保留说明，并同步版本号。
3. 验证：Debug 双目标构建 0 警告 0 错误；net48、net8 Release 安全回归分别 110、111 项通过；build-msi.ps1 生成 `dist\CloudPrintClient-5.0.14-win-x64.msi`（56.67 MB，SHA256 fe25a562830c704d22673da1603d3e99895d9bee02d8f1e86c921e48ae88c73d）。实测静默安装/卸载成功：安装文件版本 5.0.14.0，开始菜单、桌面快捷方式和开始菜单卸载入口均存在；卸载后程序目录、快捷方式与卸载注册项清理干净，`%LocalAppData%\CloudPrintClient` 用户配置数据保持不变。已恢复为未安装状态；未连接生产云或操作打印机。

5.0.15

1. MSI 安装向导新增安装路径选择：接入 WiX UI 扩展的 WixUI_InstallDir 中文向导，默认 `%LocalAppData%\Programs\CloudPrintClient`，可点击「更改」选择其他目录，也支持静默安装通过 INSTALLFOLDER 属性指定；快捷方式与卸载跟随所选路径；新增中文安装许可提示与完成页提示。
  
2. Docs/API.md：无新增或变更服务端接口、字段、鉴权或状态语义；补充 MSI 向导选择安装目录与静默安装 INSTALLFOLDER 用法，并同步版本号。
  
3. 验证：Debug 双目标构建 0 警告 0 错误，net48、net8 Release 安全回归分别 110、111 项通过；build-msi.ps1 生成 `dist\CloudPrintClient-5.0.15-win-x64.msi`（56.95 MB，SHA256 09bdac3a4ba08ad18321a5805a7224b75c8b572d9a62da02aa0ca699c45fa137）。MSI 界面表确认中文 WixUI_InstallDir 向导包含目标文件夹、更改按钮和 WIXUI_INSTALLDIR=INSTALLFOLDER。实测 5.0.14 静默升级 5.0.15、通过 INSTALLFOLDER 安装到含中文和空格的自定义目录、默认目录安装均成功，快捷方式与卸载入口跟随所选目录；卸载后程序文件、快捷方式与 ARP 项清理干净，安装目录与开始菜单均无残留，`%LocalAppData%\CloudPrintClient` 用户配置哈希保持不变。验证后已卸载并恢复未安装状态。
  

* * *

### 开源协议

> Copyright © CloudPrintClient ContributorsLicensed under the Apache License, Version 2.0 (the "License");you may not use this file except in compliance with the License.You may obtain a copy of the License athttp://www.apache.org/licenses/LICENSE‑2.0Unless required by applicable law or agreed to in writing, softwaredistributed under the License is distributed on an "AS IS" BASIS,WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.See the License for the specific language governing permissions andlimitations under the License.

    ✅ **本项目遵循 Apache‑2.0 开源协议，支持学习研究以及商业场景使用。**

* 允许行为：复制、分发、修改源代码、集成至商业产品、闭包二次开发。
  
* 协议约束：衍生作品需要保留原始版权声明与 Apache‑2.0 协议文本；对文件做出修改时，需要标注变更记录。
  
* 免责说明：本协议不提供专利授权赠与；软件按“现状”提供，不提供任何明示或暗示担保，使用本项目带来全部风险由使用者自行承担。
  
  > 附加说明：本附加说明仅作补充参考，**一旦附加内容与 Apache‑2.0 官方协议文本存在冲突，以 Apache‑2.0 协议为准**。本项目相关事宜的补充解释权归 GitHub 账号 `Smile7526` 的持有者所有。
  

####

#### 本项目完全开源免费，开发维护需要投入大量时间精力，欢迎打赏，助力项目持续迭代。

<img width="772" height="936" alt="30faabdd-83ed-4efb-a503-eaa53acb5662" src="https://github.com/user-attachments/assets/bb98b8f4-3fd0-4d0b-827b-f62956a08df0" />
