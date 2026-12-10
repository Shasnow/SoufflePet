# AGENTS.md

面向在本仓库工作的 AI 编码代理的指引。人读文档见 [README.md](README.md)，插件开发见 [docs/plugin-development.md](docs/plugin-development.md)。

## 项目概览

SoufflePet 是基于 [Avalonia](https://avaloniaui.net/) 的 Windows Live2D 桌面桌宠与 Agent 框架。主程序 `SoufflePet/`（`net10.0`，`WinExe`），内嵌 Live2D 渲染 SDK，通过插件系统扩展工具 / 正文后处理 / 消息平台。

## 常用命令

```powershell
pnpm --dir SoufflePet/web install                  # 首次：安装前端依赖
dotnet build SoufflePet.sln                        # 构建整个解决方案（含 pnpm build → wwwroot/app）
dotnet build SoufflePet.sln -p:SkipWebBuild=true   # 只验证 .NET，跳过前端构建（需已有 wwwroot/app）
dotnet test SoufflePet.Core.Tests\SoufflePet.Core.Tests.csproj        # 后端单测
dotnet test SoufflePet.Plugins.Tests\SoufflePet.Plugins.Tests.csproj  # 插件单测
dotnet run --project SoufflePet                    # 原生桌宠（Live2DCSharpSDK + OpenGL ES2）
dotnet run --project SoufflePet -- --open-ui       # 启动即呼出 React 主窗口（默认只显示桌宠）
pnpm --dir SoufflePet/web dev && dotnet run --project SoufflePet -- --web-dev  # 前端热更新
pnpm --dir SoufflePet/web test                     # 前端单测（Vitest）
pnpm --dir SoufflePet/web screenshots              # 五档截图（18 场景 × 5 宽度，固定时钟，可逐像素比对；SOULLE_UI_URL / SOULLE_UI_OUT 可指向别的服务与输出目录）
```

- 运行依赖：Windows 10+、.NET 10 SDK；React 主窗口需 WebView2 Runtime，桌宠需支持 OpenGL ES2 的显卡驱动。
- React UI 构建依赖 **Node.js 22.12+ 与 pnpm 10+**；`dotnet build` 默认调 `pnpm build`，缺依赖会给出可操作错误。
- `SoufflePet.Core` **不得引用 Avalonia**；平台能力（桌宠表情、UI 线程）通过 `IPetController` / `IUiDispatcher` 抽象注入。
- 插件工程在 `SoufflePet.sln` 中随整体构建；调试时仍可单独构建部署到宿主插件目录（见「关键约束」）。
- 改动后至少跑 `dotnet build SoufflePet.sln`（`-warnaserror` 未启用，但勿引入新警告）。
- **输出文件被占用（MSB3026）**：通常是运行中的 `.NET Host` 锁定了 dll，**改用 `.verifybuild` 输出目录重试**，不要终止用户进程：

  ```powershell
  dotnet build SoufflePet.sln -p:BaseOutputPath=.verifybuild\bin\
  ```

  `.verifybuild` 已 gitignore，仅供编译验证。

## 解决方案结构

```
SoufflePet.sln
├─ SoufflePet/                 # 主程序（Avalonia）
│  ├─ Presentation/            # 表现层
│  │  ├─ Windows/              #   原生桌宠窗口、IPetWindow、Web/AppWebWindow.cs
│  │  ├─ Native/               #   OpenGL 渲染控件、Avalonia→OpenGL 桥、Win32 声明
│  │  ├─ Pet/                  #   表情/口型/手柄/电源事件/应用检测
│  │  ├─ Tray/                 #   托盘
│  │  └─ Web/                  #   React 桥：Bridge / Rpc / Dto / Theme
│  ├─ Hosting/                 # 主窗口单例、热键、本地文件服务、UI 线程调度
│  ├─ Utils/                   # 开机自启、全局光标、窗口几何、WebView 数据目录
│  ├─ web/                     # React SPA 源码（Vite / React 19 / TS / Tailwind 4）
│  ├─ wwwroot/                 # 前端产物（app/，gitignore）
│  └─ Assets/                  # 图标、Live2DCubismCore.dll
├─ SoufflePet.Core/            # 无 Avalonia 的领域层（Abstractions/Models/Chat/Utils/Services/Infrastructure）
├─ SoufflePet.Core.Tests/      # xUnit（会话/记忆/调度/token/命令/平台消息路由）
├─ SoufflePet.Plugins.Tests/   # xUnit（插件消息解析：装饰只置字段、不拼正文）
├─ SoufflePet.Plugin.Sdk/      # 插件契约（PluginBase、清单、配置表单、IMessagePlatform）
├─ Plugins/                    # 内置插件：ComputerUse / BrowserUse / DsmlCleaner / NapCat / QqBot
├─ Live2DCSharpSDK.Framework/  # Cubism 框架层
├─ Live2DCSharpSDK.App/        # 应用封装
├─ Live2DCSharpSDK.OpenGL/     # OpenGL ES2 渲染后端
└─ docs/                       # 架构、插件规范与桥契约
```

## 许可证与文件头

双许可证，**新增源文件必须带对应 SPDX 头**：

- 主程序 `SoufflePet/`、`SoufflePet.Plugin.Sdk/`、`Plugins/`、解决方案配置 → GPL-3.0-or-later

```csharp
// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow
```

- Live2D SDK 子项目 `Live2DCSharpSDK.App` / `.Framework` / `.OpenGL` → MIT

```csharp
// SPDX-License-Identifier: MIT
```

## 编码约定

- `Nullable` 一律 `enable`，不要引入新的可空性警告。
- 命名空间与目录、文件名对齐：Core 用 `SoufflePet.Core.*`，宿主表现层用 `SoufflePet.Presentation.*`，宿主基础设施用 `SoufflePet.Hosting`，前端组件放 `SoufflePet/web/src/`。
- 分层命名空间的集中导入写在各自的 `GlobalUsings.cs`（Core / 宿主 / Core.Tests），新增子命名空间时同步维护，业务文件内不再散落重复 using。
- 依赖注入优先：`Presentation/` 与 `Hosting/` 中面向窗口消费的服务用 `IXxxService` 接口 + 实现，在 `App.axaml.cs` 注册（如 `IAutoExpressionService`、`IAppWindowService`），新增服务遵循同一模式。
- 日志统一用 Serilog：`private static readonly ILogger Logger = Log.ForContext<T>();`。
- UI 线程：涉及 UI 的更新经 `Avalonia.Threading.Dispatcher` 切换；后台线程（平台回调、检测轮询）不要长时间同步阻塞。
- 前端样式：布局、间距、字号、语义色一律用 Tailwind 工具类写在 JSX 里（语义色来自 `base.css` 的 `@theme` 映射，写 `bg-surface-1` / `text-text-2` / `border-line` / `bg-accent` 这类）。`.css` 只保留工具类表达不了的：渐变、keyframes、伪元素与复杂子选择器，以及 `.md` / KaTeX / Shiki 这类生成内容的排版。**跨文件复用的组件（`.nav-item`、`.session-item`、`.window-btn`、`.card` 等）的几何仍留在 CSS**——把它们的布局搬到某个调用点，另一处调用就会塌；工具类只用来做一次性微调。**字号写 `text-[13px]` 而不是 `text-sm` / `text-base`**——后者会带 Tailwind 的 line-height，覆盖 `body` 的 1.6，导致整行文字偏移。
- 样式文件按域拆分在 `SoufflePet/web/src/styles/`：`base.css` 是入口（`@import` 顺序即层叠顺序），`tokens.css` 是唯一色值来源，其余模块放 `components/<域>.css` 并包在 `@layer components` 中；组件规则在 `components` 层、工具类在 `utilities` 层，所以 JSX 里的工具类总能压住组件规则。修改样式回到所属模块，**不要**在文件末尾追加同名选择器；`pnpm --dir SoufflePet/web check:css` 会拦截重复选择器、越界 `!important` 与超过 800 行的模块文件。
- 现有代码注释与提交均为**中文**，保持一致。

## 关键约束与陷阱

- **Live2D SDK 子项目为本地改造版**：源自上游 [Live2DCSharpSDK](https://github.com/Coloryr/Live2DCSharpSDK)（MIT），本仓库有大量适配桌宠的修改与 Bug 修复。改动前先读 README 的「对 Live2DCSharpSDK 的本地修改」一节，避免覆盖已有本地改动。源文件行尾为 CRLF，与上游 diff 需 `--strip-trailing-cr`。
- **wwwroot 不入库**：`SoufflePet/wwwroot/`（前端产物 `app/`）全部 gitignore；Live2D 模型放用户数据目录 `~/.souffle/models`（不入库、随用户数据隔离），**不附带、不分发任何 Live2D 模型资源**，不要提交模型文件或把它当作可用资源断言。
- **插件与宿主分开部署**：插件工程虽在 `SoufflePet.sln` 中，但本地调试部署与发行打包仍按下面操作。插件契约 `SoufflePet.Plugin.Sdk.dll` 与 `Microsoft.Extensions.AI.Abstractions.dll` 由宿主共享，插件**不要**自带副本。

  ```powershell
  # 本地调试：Debug 构建后自动部署到 SoufflePet/bin/Debug/net10.0/plugins/<id>/
  dotnet build Plugins\SoufflePet.Plugin.ComputerUse
  # 发行：生成可导入的 zip 到 Plugins\<项目>\artifacts\
  dotnet publish Plugins\SoufflePet.Plugin.ComputerUse -c Release
  ```

- **配置落盘位置**：用户级数据统一在 `~/.souffle`（`SOUFFLEPET_DATA_DIR` 可覆盖根目录）：
  - 应用配置 `SoufflePet.json`（首次运行生成）、MCP `mcp.json`、长期记忆 `memory.json`、统计 `statistics.json`、调度日志 `scheduled-tasks.log`、主窗口几何 `ui-window.json`、技能 `skills/`；
  - 附件 `attachments/`、Live2D 模型 `models/`（`ModelsDirectory` 控制子目录名）、插件 `plugins/<id>`、插件运行期数据 `plugin-data/<id>`、插件配置 `plugin-configs/<id>.json`（用户保存值，覆盖 `plugin.json` 的 `config` 默认段，独立存放以免重建插件时被清单覆盖）；
  - 会话 `sessions/`：`index.json` + 按工作区分组 `<workspace-group>/<id>/`，含 `conversation.jsonl`（JSONL 只存引用，每条记录带高精度时间 `Time`）、`state.json`（父会话、窗口轮数、上下文水位、摘要覆盖轮次）、`diffs/`（编辑 diff）、`checkpoints/`（每轮逐轮生成的统一检查点：轮次用户消息时间 + 改动前文件快照；保留最近 50 个，供 `/rollback` 与用户消息菜单）、`tool-results/`（grep/glob 超限的完整结果）。
  - 不要把 MCP / 记忆写进 `SoufflePet.json`。
- **验收/测试隔离用户数据**：设 `SOUFFLEPET_DATA_DIR` 可把用户数据根目录指向临时目录；不设时为 `~/.souffle`。
- **UI 架构**：React SPA 是唯一对话/设置界面；桌宠只有 `NativePetWindow` 一个原生渲染窗口。WebView2 初始化失败记录错误并弹一次系统提示，**不回退旧 Avalonia 窗口**；`--legacy-ui`、`--react-ui`、`--webview` 等迁移期开关已删除。
- **不做向后兼容**：项目未正式发布、快速迭代，不做向后兼容。

## 快速定位

| 需求 | 入口文件 |
| --- | --- |
| 应用启动 / DI 注册 | [Program.cs](SoufflePet/Program.cs)、[App.axaml.cs](SoufflePet/App.axaml.cs) |
| React SPA 源码 | [web/src](SoufflePet/web/src)、[App.tsx](SoufflePet/web/src/app/App.tsx) |
| React 宿主窗口 / 桥 | [AppWebWindow.cs](SoufflePet/Presentation/Windows/Web/AppWebWindow.cs)、[WebBridgeServer.cs](SoufflePet/Presentation/Web/Bridge/WebBridgeServer.cs)、[ChatRpc.cs](SoufflePet/Presentation/Web/Rpc/ChatRpc.cs) |
| 设置 API / 设置页 | [SettingsApi.cs](SoufflePet/Presentation/Web/Rpc/SettingsApi.cs)、[SettingsDto.cs](SoufflePet/Presentation/Web/Dto/SettingsDto.cs)、[features/settings](SoufflePet/web/src/features/settings) |
| 桥接契约 / mock 宿主 | [SKILL.md](.agents/skills/soufflepet-ui-contract/SKILL.md)、[client.ts](SoufflePet/web/src/bridge/client.ts)、[mock-host.ts](SoufflePet/web/src/bridge/mock-host.ts) |
| OKLCH 主题 | [tokens.css](SoufflePet/web/src/styles/tokens.css)、[oklch.ts](SoufflePet/web/src/theme/oklch.ts)、[ThemeService.cs](SoufflePet/Presentation/Web/Theme/ThemeService.cs) |
| Core 领域层 / 组合根 | [SoufflePet.Core](SoufflePet.Core)、[CoreServiceCollectionExtensions.cs](SoufflePet.Core/Services/CoreServiceCollectionExtensions.cs) |
| 架构总览 / 插件规范 | [architecture.md](docs/architecture.md)、[plugin-architecture.md](docs/plugin-architecture.md) |
| 会话状态机 / 会话管理 | [ChatSession.cs](SoufflePet.Core/Chat/ChatSession.cs)、[ChatSessionManager.cs](SoufflePet.Core/Chat/ChatSessionManager.cs)、[ChatSessionStore.cs](SoufflePet.Core/Chat/ChatSessionStore.cs) |
| Core 测试 | [CoreTests.cs](SoufflePet.Core.Tests/CoreTests.cs)、[ChatSessionTests.cs](SoufflePet.Core.Tests/ChatSessionTests.cs) |
| 对话与工具调用 | [LlmChatService.cs](SoufflePet.Core/Services/Llm/LlmChatService.cs)、[ChatTools.cs](SoufflePet.Core/Services/Tools/ChatTools.cs) |
| 命令（/model 等） | [SlashCommands.cs](SoufflePet.Core/Chat/SlashCommands.cs)、[Composer.tsx](SoufflePet/web/src/features/chat/Composer.tsx)、[SlashCommandMenu.tsx](SoufflePet/web/src/features/chat/SlashCommandMenu.tsx) |
| 平台消息路由 / 命令管理 | [ChatTriggerRouter.cs](SoufflePet.Core/Chat/ChatTriggerRouter.cs)、[PlatformService.cs](SoufflePet.Core/Services/Platforms/PlatformService.cs)、[NapCatConfig.cs](Plugins/SoufflePet.Plugin.NapCat/Configuration/NapCatConfig.cs) |
| 平台消息解析（@ 了你 / 引用） | [NapCatMessageParser.cs](Plugins/SoufflePet.Plugin.NapCat/Messaging/NapCatMessageParser.cs)、[NapCatQuoteTracker.cs](Plugins/SoufflePet.Plugin.NapCat/Support/NapCatQuoteTracker.cs)、[IMessagePlatform.cs](SoufflePet.Plugin.Sdk/IMessagePlatform.cs) |
| NapCat 插件分层架构 | [napcat-plugin-architecture.md](docs/napcat-plugin-architecture.md)、[NapCatPlugin.cs](Plugins/SoufflePet.Plugin.NapCat/NapCatPlugin.cs) |
| 上下文压缩 / 水位 | [ContextCompaction.cs](SoufflePet.Core/Chat/ContextCompaction.cs)、[TokenEstimator.cs](SoufflePet.Core/Services/Llm/TokenEstimator.cs)、[ChatSession.cs](SoufflePet.Core/Chat/ChatSession.cs) |
| 主窗口呼出 / 热键 / 戳一戳 | [AppWindowService.cs](SoufflePet/Hosting/AppWindowService.cs) |
| 对话模型配置 / 设置页 | [ChatProviderConfig.cs](SoufflePet.Core/Models/ChatProviderConfig.cs)、[LlmSettings.tsx](SoufflePet/web/src/features/settings/llm/LlmSettings.tsx)、[LlmModelCatalog.cs](SoufflePet.Core/Services/Llm/LlmModelCatalog.cs) |
| 消息气泡 / Markdown 渲染 | [MessageList.tsx](SoufflePet/web/src/features/chat/MessageList.tsx)、[Markdown.tsx](SoufflePet/web/src/ui/Markdown.tsx) |
| 桌宠渲染窗口 | [NativePetWindow.cs](SoufflePet/Presentation/Windows/NativePetWindow.cs) |
| 插件系统 | [PluginService.cs](SoufflePet.Core/Services/Plugins/PluginService.cs)、[PluginBase.cs](SoufflePet.Plugin.Sdk/PluginBase.cs) |
| MCP 集成 | [McpToolService.cs](SoufflePet.Core/Services/Mcp/McpToolService.cs) |
| 定时任务 / 记忆 / 调度 | [ScheduledTaskService.cs](SoufflePet.Core/Services/Scheduling/ScheduledTaskService.cs)、[ChatMemory.cs](SoufflePet.Core/Services/Memory/ChatMemory.cs) |
| 自动表情 / 口型 | [AutoExpressionService.cs](SoufflePet/Presentation/Pet/AutoExpressionService.cs)、[LipSyncService.cs](SoufflePet/Presentation/Pet/LipSyncService.cs) |
