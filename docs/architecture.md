# SoufflePet 架构说明

本文是仓库的模块索引与分层约定。插件开发细节见 [plugin-architecture.md](plugin-architecture.md)，React 桥契约以 `SoufflePet/web/src/bridge/` 与 `SoufflePet/Presentation/Web/` 代码为准（方法 / 事件清单由 `pnpm --dir SoufflePet/web check:contract` 校验）。

## 1. 分层与依赖方向

```
┌─────────────────────────────────────────────────────────────┐
│ 表现层                                                       │
│  React SPA（web/src）        原生桌宠窗口（Presentation）      │
└──────────────┬──────────────────────────────┬───────────────┘
               │ JSON-RPC / 大载荷 token       │ 直接方法调用
┌──────────────▼──────────────────────────────▼───────────────┐
│ 宿主与桥接层（SoufflePet）                                    │
│  Presentation.Windows / Native / Pet / Tray                  │
│  Presentation.Web.Bridge / Rpc / Dto / Theme                 │
│  Hosting（窗口生命周期、本地文件服务、UI 线程调度）             │
└──────────────────────────────┬──────────────────────────────┘
                               │ 服务接口
┌──────────────────────────────▼──────────────────────────────┐
│ 领域层 SoufflePet.Core                                       │
│  Chat（会话状态机/索引/触发路由）                              │
│  Services.{Llm,Tools,Memory,Skills,Scheduling,Platforms,      │
│            Plugins,Mcp,Users,Files,Live2D,Statistics,Subagents}│
│  Infrastructure（路径/JSON/文件 IO/令牌存储）                  │
└──────────────────────────────┬──────────────────────────────┘
                               │ 插件契约
┌──────────────────────────────▼──────────────────────────────┐
│ 扩展层：SoufflePet.Plugin.Sdk + Plugins/* + Live2D SDK        │
└──────────────────────────────┬──────────────────────────────┘
                               │ 网络 / 文件 / 系统 API
┌──────────────────────────────▼──────────────────────────────┐
│ 外部依赖：LLM API、MCP 服务器、QQ/网页/回环平台、本地系统       │
└─────────────────────────────────────────────────────────────┘
```

硬约束：

- 依赖只允许向下：`宿主 → Core → Plugin.Sdk`。Core **不引用 Avalonia**，平台能力通过 `Abstractions/IPetController`、`IUiDispatcher` 注入。
- 程序集名保持不变：`SoufflePet`、`SoufflePet.Core`、`SoufflePet.Plugin.Sdk`；`InternalsVisibleTo` 依赖程序集名。
- 宿主的 `Presentation.Web` 放在 Presentation 下，是为了避开前端源码目录 `SoufflePet/web/`（Windows 文件系统不区分大小写）。

## 2. 目录与模块索引

### 2.1 SoufflePet.Core

| 目录 | 命名空间 | 职责 |
| --- | --- | --- |
| `Abstractions/` | `SoufflePet.Core.Abstractions` | 宿主能力抽象：`IPetController`、`IUiDispatcher` |
| `Models/` | `SoufflePet.Core.Models` | 纯数据模型：设置、LLM 配置、会话记录、附件、MCP 配置、定时任务 |
| `Conversation/` | `SoufflePet.Core.Conversation` | 对话与上下文领域模型：`TranscriptStore`（conversation.jsonl/diffs）、`ConversationStateStore`（策略/摘要/水位与 state.json）、`ContextPolicy` |
| `Agent/` | `SoufflePet.Core.Agent` | 回合运行时：`AgentTurn`（回合/工具循环与追踪）、`SystemPromptBuilder`、`ToolRunner`、`ToolsetBuilder` |
| `Chat/` | `SoufflePet.Core.Chat` | 会话状态机（`SessionPhase`）、`MessageProjection`、上下文预算守卫、会话管理器、索引/存储、触发路由、命令解析、压缩纯算法与水位计量、diff |
| `Services/Llm/` | `SoufflePet.Core.Services.Llm` | LLM 传输门面 `LlmChatService` 与流事件、模型目录、token 估算、Web 搜索 |
| `Services/Tools/` | `SoufflePet.Core.Services.Tools` | 主程序内置工具实现（文件、命令、搜索、会话、调度、统计、表情等）、工具名、检查点 |
| `Services/Subagents/` | `SoufflePet.Core.Services.Subagents` | 子代理创建与等待 |
| `Services/Memory/` | `SoufflePet.Core.Services.Memory` | 长期记忆：`MemoryProfile` 档案（memory.json） |
| `Services/Skills/` | `SoufflePet.Core.Services.Skills` | 技能发现、读取与安装 |
| `Services/Scheduling/` | `SoufflePet.Core.Services.Scheduling` | 定时任务与执行日志 |
| `Services/Platforms/` | `SoufflePet.Core.Services.Platforms` | 消息平台注册、发送与命令权限 |
| `Services/Plugins/` | `SoufflePet.Core.Services.Plugins` | 插件发现/加载/启停/导入/工具收集 |
| `Services/Mcp/` | `SoufflePet.Core.Services.Mcp` | MCP 配置、工具缓存与调用 |
| `Services/Users/` | `SoufflePet.Core.Services.Users` | 向用户提问与回答解析 |
| `Services/Files/` | `SoufflePet.Core.Services.Files` | 附件落盘、上传与展示 |
| `Services/Live2D/` | `SoufflePet.Core.Services.Live2D` | 模型导入、切换与元数据 |
| `Services/Statistics/` | `SoufflePet.Core.Services.Statistics` | 会话/工具/交互统计 |
| `Infrastructure/` | `SoufflePet.Core.Infrastructure` | `SoufflePaths`、`SouffleJson`、`SouffleFileIo`、令牌存储、工作区上下文 |
| `Utils/` | `SoufflePet.Core.Utils` | 纯展示/格式化辅助 |

### 2.2 宿主 SoufflePet

| 目录 | 命名空间 | 职责 |
| --- | --- | --- |
| `Presentation/Windows/` | `SoufflePet.Presentation.Windows` | `NativePetWindow`、`IPetWindow` |
| `Presentation/Windows/Web/` | `...Presentation.Windows.Web` | `AppWebWindow`（WebView2 生命周期、拖拽/缩放） |
| `Presentation/Native/` | `...Presentation.Native` | `NativePetControl`、OpenGL 桥、共享 Win32 声明 |
| `Presentation/Pet/` | `...Presentation.Pet` | 表情、口型、手柄、电源事件、应用检测 |
| `Presentation/Tray/` | `...Presentation.Tray` | 托盘图标与菜单 |
| `Presentation/Web/Bridge/` | `...Presentation.Web.Bridge` | `WebBridgeServer`（JSON-RPC 信封、大载荷 token） |
| `Presentation/Web/Rpc/` | `...Presentation.Web.Rpc` | `ChatRpc`、`SettingsApi` 方法分发 |
| `Presentation/Web/Dto/` | `...Presentation.Web.Dto` | 前端契约 DTO |
| `Presentation/Web/Theme/` | `...Presentation.Web.Theme` | 主题（OKLCH）读写 |
| `Hosting/` | `SoufflePet.Hosting` | 主窗口单例与热键、本地文件服务、UI 线程调度、运行模式 |
| `Utils/` | `SoufflePet.Utils` | 开机自启、光标、窗口几何、WebView 数据目录 |

### 2.3 前端 SoufflePet/web/src

| 目录 | 职责 |
| --- | --- |
| `app/` | 应用外壳、路由、顶栏、侧栏（会话/工作区分组） |
| `bridge/` | `client.ts`、`protocol.ts`、`contracts.ts`、`mock/` 与 mock 宿主入口 |
| `features/chat/` | 消息列表、输入框、工具/附件/差异气泡、流式渲染 |
| `features/settings/` | `llm/ mcp/ plugins/ tasks/ memory/ skills/ appearance/ persona/ models/ shared/` |
| `features/sessions/` | 会话列表与搜索 |
| `stores/` | 客户端状态与偏好 |
| `ui/` | 通用组件与格式化（`Dialog`、`Popover`、`format.ts`） |
| `theme/` | OKLCH 主题计算 |
| `styles/` | Tailwind 与 token 样式 |

### 2.4 插件

统一目录：`Common/`、`Configuration/`、`Contracts/`、`Events/`、`Features/`、`History/`、`Messaging/`、`Support/`、`Transport/`。详见 [plugin-architecture.md](plugin-architecture.md)。

## 3. 数据流

### 3.1 用户对话

1. React `chat.send` → `WebBridgeServer` → `ChatRpc` → `ChatSessionManager`。
2. `ChatSession` 串行生成一轮：用 `ContextPolicy` 从 `TranscriptStore` 派生上下文 → `AgentTurn` 流式请求 LLM；每轮请求前由 `SystemPromptBuilder` 拼装系统提示词（人设、技能、平台、记忆、`AGENTS.md` / `SOUFFLE.md`），`ToolsetBuilder` 聚合本地 / 插件 / MCP 工具，`ToolRunner` 执行工具调用。
3. `AgentTurn` 产出文本/思考/工具事件与累计用量；`TurnProjector` 把事件投影到 `MessageProjection`（界面气泡 + `ChatOp`）并把完成的段落与工具记录写入 `TranscriptStore`（`conversation.jsonl`）。
4. 上下文策略、摘要与水位由 `ConversationStateStore` 写入 `state.json` / `summary.md`。
5. 通过 `ChatOp` 事件 → `ChatRpc` → 页面更新气泡；大载荷走 `LocalFileServer` 的 `/state` token。

### 3.1.1 会话回滚

每一轮开始都会在会话目录 `checkpoints/` 生成一个统一检查点，记录该轮用户消息的精确时间与当时的 `ContextPolicy` 快照（起始轮、摘要覆盖）与上下文水位，编辑工具改动文件前再把旧字节懒记进去。用户消息气泡的「回滚到此处」或 `/rollback`（别名 `rewind` / `checkpoint`）→ `ChatSession.RollbackToCheckpointAsync`：按检查点还原文件、按用户消息时间精确截断 `conversation.jsonl`，并恢复检查点的策略快照（限制在剩余轮次内；摘要覆盖到已删除轮次时失效并清除）；重建后的整段状态通过 `session:reset` 一次性下发。回滚无法撤销，检查点也不再作为模型工具暴露。

### 3.1.2 上下文模型与水位

对话记录（`conversation.jsonl`）是唯一事实源，模型上下文是派生视图：`ContextPolicy { StartTurn, SummaryCoversThroughTurn }` 决定跳过多少最早用户轮、摘要覆盖到第几轮；上下文派生读取 `RawStartTurn` 之后的记录（必要时挂上 `summary.md`）并重建 `ChatMessage` 历史。`/clear` 只把 `StartTurn` 推进到当前用户轮数并清摘要/检查点（记录保留）；`/compact` 只更新摘要与覆盖轮次；重启与回滚都只按同一策略重新派生，不再使用窗口轮数哨兵。

`AgentTurn` 每次组装请求时把系统块、工具定义与历史交给 `PromptComposition`，按来源拆成 `system / tools / chat / files / results` 分项估算，并通过 `IChatSession.OnPromptComposed` 回给会话。服务端返回 `usage.input_tokens` 后，`ContextMeter` 把分项等比缩放到实测值，实测远大于估算时单列 `upstream`；请求在途时用「上次实测 + 估算增量」锚定（随 `state.json` 持久化）。自动压缩优先用实测值判断；只有估算可用时触发线收紧到九成。预算守卫统一在 `ChatSession.GuardContextBudgetAsync`。

### 3.2 平台消息

插件 `IMessagePlatform.OnMentioned` → `PlatformService`（按 `MessageId` 去重）→ `ChatTriggerRouter` → 固定「平台消息」会话 → 模型调用 `send_platform_message` → `PlatformService` → 插件发送。

### 3.3 定时任务与桌宠交互

`ScheduledTaskService.Triggered` → 任务指定的目标会话（未指定时为该任务工作区下与任务同名的独立会话，目标会话已删除时回退到独立会话）；戳一戳/摸头/托盘 → 当前活动会话。三者复用同一 `ChatSession` 生成链路。

## 4. 存储路径

| 内容 | 路径 | 是否受 `SOUFFLEPET_DATA_DIR` 影响 |
| --- | --- | --- |
| 应用设置 | `~/.souffle/SoufflePet.json` | 是 |
| 会话 | `~/.souffle/sessions/<group>/<id>/` | 是 |
| 长期记忆 | `~/.souffle/memory.json` | 是 |
| 统计 | `~/.souffle/statistics.json` | 是 |
| 调度日志 | `~/.souffle/scheduled-tasks.log` | 是 |
| 主窗口几何 | `~/.souffle/ui-window.json` | 是 |
| 附件 | `~/.souffle/attachments/<sessionId>/` | 是 |
| Live2D 模型 | `~/.souffle/models/<ModelsDirectory>/` | 是 |
| 插件配置 | `~/.souffle/plugin-configs/<id>.json` | 是 |
| 插件运行期数据 | `~/.souffle/plugin-data/<id>/` | 是 |
| 用户插件 | `~/.souffle/plugins/<id>/` | 否（固定家目录） |
| 技能安装 | `~/.souffle/skills/` | 否（固定家目录） |
| MCP 配置 | `~/.souffle/mcp.json` | 否（固定家目录） |
| MCP OAuth token | `~/.souffle/mcp-oauth/<server>.json` | 否（固定家目录） |

所有路径统一由 `SoufflePaths` 提供，禁止在业务代码中再次拼接 `~/.souffle`。

## 5. 扩展点

- **插件**：`PluginBase` + `plugin.json`；工具、正文后处理、`IMessagePlatform` 三种扩展形态。
- **MCP**：`~/.souffle/mcp.json` 配置服务器，`McpToolService` 合并工具；远程服务器支持静态请求头或 OAuth 2.1（授权码 + PKCE），首次连接开浏览器授权，token 落盘到 `~/.souffle/mcp-oauth/` 并自动刷新。
- **技能**：`skills/<name>/SKILL.md`，按需读取，不常驻系统提示词。
- **子代理**：`ISubagentService` 创建独立会话，通过 `wait_agent` 回收结果。

## 6. 编码约定

- 命名空间必须与目录一致；Core 使用 `SoufflePet.Core.*`，宿主使用 `SoufflePet.Presentation.* / SoufflePet.Hosting / SoufflePet.Utils`。
- Core、宿主与测试项目各自通过 `GlobalUsings.cs` 统一导入分层命名空间；新增子命名空间时同步维护该文件。
- 大类按职责使用 `partial` 拆分，单文件只承载一个子领域；拆分只移动代码，不改行为。
- 外部契约（JSON-RPC 方法、DTO 字段、`plugin.json`、存储键名、配置键）不做兼容性改名。
- 新增源文件必须带 SPDX 头；注释与提交使用中文。
