<p align="center">
  <img src="./SoufflePet/Assets/pet.ico" alt="SoufflePet" width="128" height="128" style="border-radius: 10%;" />
</p>

# SoufflePet

**一个住在你桌面上的 Live2D 伙伴，也是一个真能帮你干活的本地 Agent。**

它会跟着你的光标转动视线，在你打开游戏时换上手柄表情、放起音乐时轻轻对口型；需要的时候，按一下 `Ctrl+Alt+Space`（或直接点点它），就能打开对话窗口，读写文件、执行命令、检索资料、接入 MCP 工具，甚至替你回复 QQ 消息。

SoufflePet 想做的不是「带聊天框的桌宠」，而是把**陪伴**和**生产力**放进同一个常驻桌面的进程里：渲染足够轻、对话足够长、操作足够可逆、扩展足够简单。

> **许可证**：主程序 [GPL-3.0-or-later](LICENSE)，内嵌 Live2DCSharpSDK 子项目 [MIT](Live2DCSharpSDK.Framework/LICENSE)，详见文末[「许可证」](#许可证)。

## 它特别在哪

### 原生渲染，而不是网页套壳

桌宠窗口由内嵌的 Cubism SDK 直接走 OpenGL ES2 绘制，而不是塞一个浏览器。为了让它能在桌面上一天开十几个小时，我们对 SDK 做了一轮针对性改造：

- 修掉了会让模型「抽搐眨眼」的整数除法 bug，以及只处理队列首个动作、原生导出名写错等一批上游问题；
- 把矩阵乘法交给 `System.Numerics` / SIMD，实测从 ~60ns 降到 ~9ns；
- 重写渲染缓冲：位置数据原地更新、UV 与索引只上传一次，去掉每帧全量重传和大量冗余的状态复位；
- 渲染默认跟随显示器刷新率；托盘「帧率上限」可切 90 / 60 / 30 FPS ；
- 为桌宠补上视线开关、手柄参数钩子、外部口型输入等能力，模型作者设计的物理效果才能真正跑起来。

改动细节见[「对 Live2DCSharpSDK 的本地改造」](#对-live2dcsharpsdk-的本地改造)。

### 一个真正能动手的 Agent

对话只是入口，工具才是它和桌宠的区别：

- **写文件可追溯**：原子替换、旧版本备份，消息里直接看行级 diff；
- **长对话不失控**：按服务端返回的真实 token 计算上下文水位，逼近窗口 90% 时自动生成摘要并落盘，摘要本身还能打开手改；
- **能反悔**：检查点把对话和工作区文件一起回滚到某一轮提问之前；
- **时间感知不靠工具**：当前时间直接附在消息末尾，既让模型知道「现在」，又不破坏前缀缓存；
- **提醒不打扰**：QQ / NapCat 的消息固定进独立会话，你正在看的对话不会被切走。

### 所有能力都能长出来

插件可以增加工具、清理模型输出、接入全新的消息平台；技能是可以按需读取的说明文档；MCP 服务器可直接复用 VS Code / Claude 的配置格式。宿主不认识插件内部实现，插件也不必改主程序。

## 快速开始

需要 Windows 10+ 与 .NET 10 SDK；React 主窗口依赖 [WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/)，桌宠需要支持 OpenGL ES2 的显卡驱动；构建前端还需要 Node.js 22.12+ 与 pnpm 10+。

```powershell
# 首次：安装前端依赖
pnpm --dir SoufflePet/web install

# 构建整个解决方案（会调用 pnpm build 生成 wwwroot/app）
dotnet build SoufflePet.sln

# 运行：默认只显示桌宠，Ctrl+Alt+Space / 托盘 / 左键单击桌宠呼出主窗口
dotnet run --project SoufflePet
```

前端独立开发与验收：

```powershell
pnpm --dir SoufflePet/web dev          # http://127.0.0.1:5173/app/（独立浏览器调试）
pnpm --dir SoufflePet/web test         # Vitest
pnpm --dir SoufflePet/web screenshots  # 五档宽度截图 → .verifybuild/ui
```

前端热更新：Debug 构建从源码目录启动时会自动拉起 Vite dev server（已有 dev server 则直接复用），
修改 React 源码后经 HMR 立即生效，无需重新 `dotnet build`；退出应用时自动回收子进程。

```powershell
dotnet run --project SoufflePet                  # 自动热更新（需已安装 web 依赖）
dotnet run --project SoufflePet -- --open-ui     # 启动即呼出主窗口
dotnet run --project SoufflePet -- --no-web-dev  # 关闭自动 dev server，加载内置 wwwroot/app 产物
dotnet run --project SoufflePet -- --web-dev     # Release 或无法自动判断时强制使用 Vite dev server
```

后端单测与跳过前端构建：

```powershell
dotnet build SoufflePet.sln -p:SkipWebBuild=true                                   # 只验证 .NET（需已有 wwwroot/app）
dotnet test SoufflePet.Core.Tests\SoufflePet.Core.Tests.csproj                     # 会话 / 记忆 / 调度 / token
dotnet test SoufflePet.Plugins.Tests\SoufflePet.Plugins.Tests.csproj               # 插件消息解析
```

## 桌宠

无边框、透明、置顶，默认停靠屏幕右下角。它不只有站桩和眨眼：会跟随光标，在检测到游戏或音乐时自动换成对应表情，在音乐模式下按播放的音频同步口型；桌宠隐藏或显示器关闭时会停掉这些轮询，恢复后再按当前设置拉起。

| 操作 | 效果 |
| --- | --- |
| 左键拖动 / 中键拖动 | 移动窗口 / 移动模型 |
| 左键单击 | 呼出或收起主窗口 |
| 右键 | 交互菜单：戳一戳、摸摸头、切换模型 / 表情 / 动作 |
| 滚轮 | 缩放模型 |

托盘图标左键直接呼出对话窗口，右键菜单提供显示 / 隐藏、重置模型、主窗口、帧率上限与退出；关闭窗口默认只是隐藏到托盘。

## Agent

`Ctrl+Alt+Space`、左键单击桌宠或托盘菜单「主窗口」呼出 React 主窗口（再次触发收起）。窗口为单例，关闭只隐藏、内容保留，隐藏期间暂停 WebView2 渲染以省 CPU/GPU，呼出即恢复原页面。输入区的停止按钮可中断当前一轮生成。对话、设置与会话管理都在同一个单页应用里。

### 对话模型

走 OpenAI 兼容接口，按**提供商**配置：左侧「更多 → 对话模型」打开设置面板，每个提供商填一次名称、接口地址与 API 密钥，同一提供商下的模型共用。名称、地址、密钥与模型勾选都是**待保存的编辑副本**——点「保存配置」才写回，保存前校验名称非空且不重名、地址为合法 http/https；「还原」丢弃未保存改动，切换提供商会一并放弃。

「获取模型列表」按接口请求 `GET {base}/models` 并把结果合并进清单，接口没实现时也可以手动添加模型标识；勾选并保存后，这些模型才进入输入区的模型选择列表。列表按提供商分组，点条目切换当前模型。

配置写在 `~/.souffle/SoufflePet.json`（首次运行自动生成），唯一事实源是 `ChatProviders`：

| 字段 | 说明 |
| --- | --- |
| `Name` | 提供商名称，也是模型列表的分组标题 |
| `BaseUrl` | 兼容接口地址，例如 `https://api.example.com/v1` |
| `ApiKey` | API 密钥，可留空（本地 / 无鉴权接口） |
| `Models` | 模型清单：`ModelId`（请求中的 `model`）、`Name`（显示名，留空用 `ModelId`）、`IsActive`（是否加入选择列表） |

`ChatModelKey`（`提供商/模型标识`）记录当前选中的模型。`AuxiliaryModelKeys`（最多 3 个）是辅助模型列表，只用于生成会话标题等辅助用途，不参与主对话模型的选择与回退：前一个辅助模型不可用时按顺序回退下一个；开启 `TitleGenerationEnabled` 后自动用它生成会话标题，用户手动改名的标题不会被覆盖。人设由 `ChatSystemPrompt` 决定，称呼 `PetName` 会同步到窗口标题与默认人设。

### 命令

输入框里以 `/` 开头即弹出命令面板（实时匹配、顶部显示用法预览）；也可以点输入区的「命令」按钮或消息气泡上的命令按钮唤起，后者不占用输入框，作用于该消息所属会话。`↑↓` 移动、`Tab`/`Enter` 确认、`Esc` 关闭。

| 命令 | 作用 |
| --- | --- |
| `/model [名称 / 标识]` | 切换当前会话模型并记为默认；支持模型名称、标识、`提供商/标识`、序号与模糊匹配 |
| `/stop` | 停止当前正在生成的回复 |
| `/rewind [序号 / 检查点ID]` | 把对话与工作区文件一起回滚到某一轮提问之前，并把提问回填输入框；仅桌面端可用 |
| `/compact` | 手动压缩上下文 |
| `/clear` | 清空当前会话的模型上下文、压缩摘要与回滚检查点（聊天记录、工作区与文件保留） |
| `/help` | 列出全部命令 |

已知命令由宿主执行、结果写进会话通知气泡，不进入模型上下文；未知的 `/xxx` 仍按普通文本发给模型。命令定义在 [SlashCommands.cs](SoufflePet.Core/Chat/SlashCommands.cs)。

消息平台里也能直接用命令：插件上报的正文以 `/` 开头且是已知命令时，宿主在「平台消息」会话执行并回执到原会话。**默认全部拒绝**——只有在平台插件设置里填了「命令管理员」（平台侧稳定用户 id）的发送者才能触发；`/rewind` 等敏感命令只能在桌面端主窗口执行。

### 工具

模型可调用的本地工具由方法签名与 `Description` 自动生成，大致分几类：

- **桌宠**：`get_expressions` / `set_expression` 列出与切换 Live2D 表情；`get_statistics` 查询陪伴时长、token 等统计。
- **文件与命令**：`read_file` / `show_file` 读取或展示文件；`write_file` 新建或覆盖文本，`edit_file` 按顺序批量定向替换文本（一次调用多处编辑、失败整体不写盘）；`grep`、`glob` 搜索内容与路径（结果超限时落盘到会话目录）；`pwsh` 执行 PowerShell 7 命令。
- **协作**：`ask_user` 向用户提问（由 `ask-user` 插件提供，内联在输入卡上方，支持逐题预设选项与自由输入）；`todo` 规划任务并在输入卡上方追踪进度、`submit_plan` 在计划模式下提交计划等待批准（由 `plan-todo` 插件提供）；`remember` / `forget` 读写长期记忆；`read_skill` 读取技能正文；`list_plugins` / `reload_plugins` / `set_plugin_enabled` 管理插件。
- **平台**：`list_platform_conversations`、`get_platform_messages`、`send_platform_message` 在不同消息平台会话间收发。

窗口列表、截屏与键鼠操作由 `computer-use` 插件提供，浏览器操作由 `browser-use` 插件提供，联网搜索由 `web-search` 插件提供（需在插件配置中填写百度千帆 API Key）。向用户提问由 `ask-user` 插件提供，界面通过通用插件插槽 `composer.panel` 内联在输入卡上方。每轮最多 `MaxToolRounds` 次调用（默认 100）。工具调用前可由插件拦截器介入：内置 `approval` 插件通过插件 UI 展示自己绘制的确认卡片，并在输入框左下角操作区注册插件自绘的审批模式切换菜单（`manual` 每次确认 / `full` 直接放行，也可在「插件与扩展 → 审批系统」中配置 `mode` 与需要确认的 `tools` 列表）；停用该插件后工具直接执行。插件是进程内受信任代码，拦截器只是提醒，不是沙箱。工具调用与思考过程以折叠面板展示，标题会按工具生成摘要。

> 升级说明：旧版 `SoufflePet.json` 中的 `ToolApproval` 设置已随审批系统插件化移除，不再读取；审批模式由 `approval` 插件配置（或输入框左下角菜单）控制，首次默认 `manual`。
>
> 升级说明：旧版 `SoufflePet.json` 中的 `WebSearchApiKey` 设置已随联网搜索插件化移除，不再读取；请在「插件」页配置 `web-search` 的 `apiKey`。
>
> 升级说明：提问工具已插件化，`ask_user` 由 `ask-user` 插件提供；停用该插件后模型不再拥有提问能力。

### 上下文窗口

每轮响应结束后，用服务端返回的实际输入 token 更新上下文占用（含系统提示词、工具定义与历史，不做本地估算），达到触发阈值（`ContextCompactionTriggerPercent`，默认窗口的 **80%**）时自动压缩：让模型把完整历史写成一段 Markdown 摘要，再用「`<conversation_summary>` 摘要 + 保留预算内的最近原文」替换请求历史。

- 触发阈值可在「设置 → 通用设置」里调整（`ContextCompactionTriggerPercent`，百分比，范围 10–95）：越小越早压缩、更省窗口，越大保留更多原文。

- 窗口按模型配置：设置页每行模型填「上下文」，留空 / 0 时用全局默认 `DefaultContextWindowTokens`（默认 128K）；手动值最小 64K，最大 2,000,000。
- 对话页底部显示当前占用（实际输入 token / 窗口大小与百分比），达到触发线时数字变黄；数据随会话落盘在 `state.json`，重启后继续显示。
- 摘要随会话落盘在 `summary.md`（纯 Markdown，可直接打开查看或手改），重启后自动包上 `<conversation_summary>` 挂回请求历史开头；界面里的历史消息与 `conversation.jsonl` 全量记录都不变。
- 拆分点只看 token 用量、与轮数无关：从末尾往前累计到窗口的 10%，更早的内容才进摘要，因此「轮数少但单轮长」的会话同样能压缩。
- 只剩当前这一轮且它自身超出保留预算（工具循环把这一轮撑大）时，会保留本轮提问原文 + 最近一段完整的工具往返，把中间较早的工具调用与结果折进摘要；因此同一轮对话内反复超窗也能反复压缩，不会在压缩一次后卡住直到下一轮。
- 水位只认服务端返回的 `usage`；接口不回传用量时界面保持 `—`，也不会自动压缩。
- 压缩失败（请求出错或模型没返回摘要）时退回按轮数丢弃，只保留最近 `HistoryKeepTurns` 轮（默认 30，至少 1），保证这次请求不因超窗失败，原因写进通知气泡。

上下文由 `ContextPolicy`（起始轮、摘要覆盖）从 `conversation.jsonl` 派生：`/clear` 只推进起始轮并清摘要/检查点、不改对话记录；`/compact` 只更新摘要与覆盖轮次。所有入口（重启、回滚、回合开始、工具循环中途）都按同一策略重建上下文，因此重启后的第一次请求仍能命中服务端前缀缓存。

### MCP 服务器

左侧「更多 → MCP 服务器」配置，单独保存在 `~/.souffle/mcp.json`（不写进 `SoufflePet.json`），格式可直接照抄 VS Code / Claude 等客户端：

```json
{
  "mcpServers": {
    "files": {
      "command": "npx",
      "args": ["-y", "@modelcontextprotocol/server-filesystem", "D:\\"]
    },
    "remote": {
      "type": "http",
      "url": "http://localhost:3000/mcp",
      "headers": { "Authorization": "Bearer ..." }
    }
  }
}
```

支持 Stdio（本地子进程）与 Http（远程服务）两种传输，额外支持 `enabled`、`timeout`、`cwd` 等可选键，不认识的键在设置界面保存时原样保留。启用的服务器在下次对话时连接，其工具以「服务器名_工具名」暴露给模型。

### 插件

插件是独立程序集，通过 `plugin.json` 声明，无需修改主程序即可增加工具、对回复做流式后处理、接入消息平台、拦截工具调用（`IToolInterceptor`）或通过声明式组件树展示自己的插件 UI（`IPluginUi`）。左侧「插件」页可以查看、启用 / 禁用、编辑配置、重新扫描与导入 zip 包；插件从应用目录的 `plugins/` 与 `~/.souffle/plugins` 读取，导入后自动启用，启用状态记录在 `SoufflePet.json` 的 `DisabledPlugins`。

内置插件：

| 插件 | 作用 |
| --- | --- |
| `approval` | 工具调用拦截器 + 插件自绘确认卡片，并在输入框左下角注册审批模式菜单；可在插件配置中设置 `mode`（manual/full）与需要确认的 `tools` 列表 |
| `computer-use` | 窗口列表、屏幕 / 窗口截图、鼠标与键盘输入；输入类工具默认由 `approval` 插件确认 |
| `browser-use` | 自带浏览器窗口（与主窗口共用 WebView2 用户数据目录）：打开网页、读取、点击、输入、滚动、后退、截图 |
| `web-search` | 通过百度千帆 AI 搜索查询网页信息，返回网页标题、链接与摘要；在插件配置中填写 `apiKey` |
| `ask-user` | 提供 `ask_user` 工具：在输入卡上方（`composer.panel` 插槽）逐题展示问题、预设选项与自由输入，全部答完后把问答结果回传给模型 |
| `plan-todo` | 提供 `/plan` 切换计划模式（只读调研、`submit_plan` 提交计划并由用户批准后才执行）、`todo` 工具在输入卡上方追踪任务进度（可点面板上的「关闭」手动收起） |
| `dsml-cleaner` | 清理模型正文中泄漏的 DSML 工具调用标记 |
| `napcat` | 通过 NapCat 的 OneBot 11 正向 WebSocket 接入 QQ，被 @ 时提醒并按会话回复 |
| `qqbot` | 通过 QQ 官方机器人 API v2 接入 QQ：群聊 @ 与单聊消息提醒桌宠；被动回复窗口用尽时可回退主动消息；支持在左侧导航栏「QQ 机器人」页面里用手机 QQ 扫码获取 AppID 与 Secret |
| `loopback` | 本机调试用的回环消息平台，监听 `127.0.0.1:18765`，用于验证消息链路 |

启用消息平台后，平台提醒固定投递到「平台消息」专用会话，不会切换你正在看的对话；回复仍由模型调用 `send_platform_message` 发回原平台会话。定时任务提醒按配置投递到目标任务会话；未指定时进入该任务在同工作区下的同名独立会话（目标会话已删除时也回退到该独立会话）。平台命令（`/model`、`/stop`、`/help`）默认不执行，需在插件设置里指定「命令管理员」，结果回执到原会话。

清单字段、生命周期钩子、配置表单、消息平台接入与打包规则见[插件开发指南](docs/plugin-development.md)。

### 技能

技能是模型按需读取的说明文档，放在 `.agents/skills/<技能名>/SKILL.md` 或 `.agents/skills/<技能名>.md`。扫描当前工作区与用户家目录下的 `.agents/skills`、`.souffle/skills`。已启用的技能以清单形式注入系统提示词，模型需要时用 `read_skill` 取正文；`DisabledSkills` 记录停用项。设置界面支持从 zip 安装技能，安装到 `~/.souffle/skills`，卸载前有二次确认。

### 会话与长期记忆

对话按工作区分组落盘到 `~/.souffle/sessions`（`ChatMemoryEnabled` 控制长期记忆档案的注入与 `remember`/`forget`，不影响对话记录落盘）：

- `<workspace-group>/<id>/meta.json` 保存该会话自己的元数据（标题、更新时间、工作区、消息数、模型、父会话 id），列表与父子关系直接扫描各会话目录得到；目录缺失元数据时优先沿用旧版 `index.json` / `state.json` 里的标题、任务归属与父会话 id，再按 `conversation.jsonl` 现场重建；
- `<workspace-group>/<id>/conversation.jsonl` 记录每轮问答与工具调用，启动时据此重建请求上下文；
- `diffs/` 存编辑工具的完整行级差异，按需加载，避免会话文件膨胀；
- `checkpoints/` 每个用户轮次生成一个检查点（记录该轮时间与改动前的文件快照），保留最近 50 个，供消息菜单与 `/rewind` 使用；
- `tool-results/` 存 `grep` / `glob` 超限时的完整结果；
- `state.json` 存上下文策略（起始轮、摘要覆盖轮次）、上次实际输入 token 与分项，重启后据此恢复；
- `summary.md` 存上下文摘要正文；
- `~/.souffle/memory.json` 存模型通过 `remember` 写入的事实，所有会话共享。

删除的会话移到 `sessions/.deleted`，旧对话不会自动注入请求。

### 统计

`~/.souffle/statistics.json` 记录有史以来的**陪伴时长**（关闭即停、下次接着累加）与 **token 累计用量**（输入 / 输出与缓存命中率），常驻主窗口侧栏底部实时增长，模型可用 `get_statistics` 查询。助手气泡下方显示本轮时间、复制按钮与用量胶囊，点开可看提供方 / 模型、缓存命中率、未缓存输入、缓存读取 / 写入与输出等明细。

## 项目结构

```
SoufflePet.sln
├─ SoufflePet/                  # 主程序（Avalonia 桌面应用）
│  ├─ Presentation/              #   表现层：Windows / Native / Pet / Tray / Web 桥
│  ├─ Hosting/                   #   主窗口单例、热键、本地文件服务、UI 线程调度
│  ├─ Utils/                     #   窗口几何、WebView 配置等辅助代码
│  ├─ web/                       #   React SPA 源码（Vite / React 19 / TS / Tailwind）
│  ├─ wwwroot/                   #   前端产物（app/，构建生成）
│  └─ Assets/                    #   应用图标等资源
├─ SoufflePet.Core/              # 无 Avalonia 的领域层（Abstractions / Models / Chat / Services / Infrastructure）
├─ SoufflePet.Core.Tests/        # xUnit（会话状态机、记忆、调度、token 格式）
├─ SoufflePet.Plugins.Tests/     # xUnit（插件消息解析）
├─ SoufflePet.Plugin.Sdk/        # 插件契约（清单、基类、配置表单、消息平台接口）
├─ Plugins/                      # 内置插件：AskUser / PlanTodo / WebSearch / ComputerUse / BrowserUse / DsmlCleaner / NapCat / QqBot
├─ Live2DCSharpSDK.Framework/    # Cubism 框架层
├─ Live2DCSharpSDK.App/          # 应用封装
├─ Live2DCSharpSDK.OpenGL/       # OpenGL ES2 渲染后端
└─ docs/                         # 架构、插件规范与桥契约
```

React 单页应用与宿主桥（`AppWebWindow` / JSON-RPC）实现并冻结 v1 契约；契约的方法 / 事件 / ChatOp 白名单由 `pnpm --dir SoufflePet/web check:contract` 校验，`session.*` / `chat.*` 由 `ChatRpc` 转发到 Core，七个设置页由 `SettingsApi` 提供真实读写。

## 对 Live2DCSharpSDK 的本地改造

内嵌的 SDK 子项目来自上游 [Live2DCSharpSDK](https://github.com/Coloryr/Live2DCSharpSDK)（MIT），实际编译 `App` / `Framework` / `OpenGL` 三个项目。为适配桌宠，这三个项目有大量本地修改，源文件行尾为 CRLF，与上游 diff 需加 `--strip-trailing-cr`。

**为桌宠开放的能力**：`LAppModel.EnableFaceTracking` 让视线可关闭并自然回正；`GamepadValueUpdate` 在动作 / 表情之后、物理演算之前写入手柄参数；`LipSyncValue` / `LipSyncWideValue` 接收外部音量，并在缺少 `LipSync` 组时回退到标准口型参数；`ResetExpression` 清空表情队列；`ModelToClip` 支持逐像素命中检测；`LAppView` 暴露缩放 / 平移操作。

**Bug 修复**：眨眼间隔的整数除法（恒为 0）、动作队列只处理首个 motion、原生导出名 `csmGetRenderOrders` 写错、表达式淡入淡出权重跨实例共享等。

**性能与渲染**：`CubismMatrix44.MultiplyByMatrix` 改用 `System.Numerics.Matrix4x4`（约 60ns → 9ns）；裁剪包围盒计算缓存原生数组指针并用 `Vector<float>` 做无分支归约；`CubismRenderer_OpenGLES2` 改为每 drawable 独立缓冲，位置原地 `BufferSubData`、UV / 索引 `STATIC_DRAW` 仅上传一次；`LAppModel.Update` 修正待机循环动作下的眨眼门控；`SetClippingMaskBufferSize` 一并重建 offscreen 遮罩管理器，宿主按窗口设备像素把裁剪遮罩缓冲从 SDK 默认的 256² 逐档提上去，上限 2048²

## 资源说明

Live2D 模型放在 `~/.souffle/models/`（`ModelsDirectory` 控制子目录名）。**本项目不附带、不分发任何模型资源**，模型美术著作权归原作者所有，请自行获取已获授权的模型。

首次使用可在「更多 → Live2D 模型」里直接导入 zip：面板会解压到 `~/.souffle/models/`、自动登记表情与动作、识别水印部件并设为当前模型。也可以手动放置 `目录名/主文件名.model3.json` 再在面板里登记。未配置模型时应用仍可正常启动，只是不渲染模型。

模型配置写在 `SoufflePet.json` 的 `Live2DModels`，每项包含 `Name`（目录名与主文件名，一致时只写一段，不一致写成 `目录名/主文件名`）、`WatermarkPartId`、`GameExpression` / `MusicExpression`（游戏 / 音乐状态下自动切换的表情名，跟随模型配置）。切换模型时表情名随之切换，并重算自动表情与联动；VTube Studio 导出的模型会读取 `.vtube.json` 的参数设置，把面捕角度映射到自定义参数，保证物理链有输入。

## 许可证

| 范围 | 许可证 | 许可证文件 |
| --- | --- | --- |
| SoufflePet 主程序（`SoufflePet/` 及解决方案配置） | [GPL-3.0-or-later](LICENSE) | 根目录 `LICENSE` |
| Live2DCSharpSDK 子项目（`.App` / `.Framework` / `.OpenGL`） | [MIT](Live2DCSharpSDK.App/LICENSE) | 各子项目目录下的 `LICENSE` |

所有源文件头部均带 `SPDX-License-Identifier` 标注，与上表许可范围一一对应。SDK 子项目源码来自上游 Live2DCSharpSDK（MIT），本项目对其的本地修改同样以 MIT 发布并保留上游署名；第三方 NuGet 依赖各自遵循上游许可证。Live2D Cubism Core 原生库受 Live2D 官方许可协议约束，模型资源著作权归原作者所有，均不在上述许可证覆盖范围内。

## 鸣谢

[Live2D Cubism](https://www.live2d.com/zh-CHS/)

[Live2DCSharpSDK](https://github.com/Coloryr/Live2DCSharpSDK)
