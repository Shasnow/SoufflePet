# AGENTS.md

面向在本仓库工作的 AI 编码代理。人读文档见 [README.md](README.md)，插件开发见 [docs/plugin-development.md](docs/plugin-development.md)。

本文件只写**自动化检查抓不到**的东西。其余约定已经变成会失败的脚本，见最后一节；不要把这些规则再抄回文字。

## 项目概览

SoufflePet 是基于 [Avalonia](https://avaloniaui.net/) 的 Windows Live2D 桌面桌宠与 Agent 框架。主程序 `SoufflePet/`（`net10.0`，`WinExe`），内嵌 Live2D 渲染 SDK，通过插件系统扩展工具 / 正文后处理 / 消息平台。

## 常用命令

```powershell
pnpm --dir SoufflePet/web install                  # 首次：安装前端依赖
dotnet build SoufflePet.sln                        # 构建整个解决方案（含 pnpm build → wwwroot/app，内含仓库结构检查）
dotnet build SoufflePet.sln -p:SkipWebBuild=true   # 只验证 .NET，跳过前端构建（需已有 wwwroot/app）
dotnet test SoufflePet.Core.Tests\SoufflePet.Core.Tests.csproj        # 后端单测
dotnet test SoufflePet.Plugins.Tests\SoufflePet.Plugins.Tests.csproj  # 插件单测
dotnet run --project SoufflePet                    # 原生桌宠（Live2DCSharpSDK + OpenGL ES2）
dotnet run --project SoufflePet -- --open-ui       # 启动即呼出 React 主窗口（默认只显示桌宠）
dotnet run --project SoufflePet  # Debug 从源码启动自动拉起 Vite dev server，前端热更新（--no-web-dev 关闭）
pnpm --dir SoufflePet/web verify                   # 前端全量门禁：typecheck + 颜色 + CSS + 契约 + 仓库结构 + 单测 + 构建
node scripts/check-docs.mjs                        # 只跑仓库结构检查
node scripts/check-docs.mjs --list                 # 列出所有面向智能体的文档及字节数
```

- 运行依赖：Windows 10+、.NET 10 SDK；React 主窗口需 WebView2 Runtime，桌宠需支持 OpenGL ES2 的显卡驱动。
- React UI 构建依赖 **Node.js 22.12+ 与 pnpm 10+**；`dotnet build` 默认调 `pnpm build`，缺依赖会给出可操作错误。
- **输出文件被占用（MSB3026 / CS2012）**：运行中的宿主进程锁住了 `obj` 或 `bin` 里的 dll。先加 `-p:UseSharedCompilation=false` 重跑；仍失败再换输出目录：

  ```powershell
  dotnet build SoufflePet.sln -p:BaseOutputPath=.verifybuild\bin\ -p:UseSharedCompilation=false
  dotnet test SoufflePet.Plugins.Tests\SoufflePet.Plugins.Tests.csproj -p:UseSharedCompilation=false
  ```

  **不要**加 `-p:BaseIntermediateOutputPath`（会把旧的 `obj` 与新目录一起编译，报 CS0579），也**不要**终止用户正在运行的进程。`.verifybuild` 已 gitignore。

## 判断性内容（检查脚本无法表达）

- **不做向后兼容**：项目未正式发布、快速迭代，外部契约以外的地方不为旧行为留兼容分支。JSON-RPC 方法、DTO 字段、`plugin.json`、存储键名、配置键属于外部契约，只增不改语义，语义变更必须升 `protocolVersion`。
- **不做「大扫除」**：只改与任务相关的文件；顺手重构会把 diff 搅浑、让审查失效。
- **最小必要**：能用现有类型直接表达，就不新增包装、镜像或抽象。落盘结构直接复用领域类型（例如 `state.json` 的 `contextParts` 就是 `PromptPart`），不为「隔离 schema」再声明一套字段相同的存储类；只有确实需要不同字段、缺省值容错或固定键名时才单独建类。复用后改动该类型的字段语义时，要同时考虑已落盘的旧数据。
- **新约定的落点**：如果一条约定以后还会被反复提醒，把它写成 `scripts/check-docs.mjs` 的一条规则（配 `scripts/check-docs.test.mjs` 用例），**不要**写进本文件。本文件只保留「该做但没法自动判定」的取舍。
- **先读代码再改契约**：React 桥的传输与错误码在 `SoufflePet/web/src/bridge/protocol.ts`，DTO 在 `contracts.ts` 与宿主 `Presentation/Web/Dto/Dto.cs`，方法 / 事件 / ChatOp 白名单由 `pnpm --dir SoufflePet/web check:contract` 校验。改契约时先改代码，再跑它；方法或事件漏实现会被当场拦下。

## 自动化检查（写进文字之前先看这里能不能表达）

`node scripts/check-docs.mjs`（`pnpm build` 与 `pnpm verify` 都会跑）执行以下规则，全部有 `scripts/check-docs.test.mjs` 自测：

1. **SPDX 头**：`SoufflePet/`、`SoufflePet.Core/`、`SoufflePet.Core.Tests/`、`SoufflePet.Plugins.Tests/`、`SoufflePet.Plugin.Sdk/`、`Plugins/`、`scripts/` 新增源码用 `// SPDX-License-Identifier: GPL-3.0-or-later` + `// Copyright (C) 2026 Shasnow`；`Live2DCSharpSDK.App/.Framework/.OpenGL` 用 `// SPDX-License-Identifier: MIT`。项目文件用 `<!-- SPDX-License-Identifier: ... -->`。
2. **行尾**：Live2D SDK 子项目必须 CRLF（与上游 diff 依赖）；其余由 `.gitattributes` 统一 LF。
3. **命名空间 = 目录**：`<root>/A/B/X.cs` → `namespace <Root>.A.B`（插件是 `SoufflePet.Plugins.<短名>.<子目录>`）；`GlobalUsings.cs` 例外。
4. **分层**：`SoufflePet.Core` 不得引用 Avalonia 或宿主程序集，源码不得 `using SoufflePet.Presentation.*`。
5. **插件契约共享**：插件工程不得 `PackageReference` / `HintPath` / 复制 `SoufflePet.Plugin.Sdk` 与 `Microsoft.Extensions.AI.Abstractions`。
6. **迁移期开关**：`--legacy-ui`、`--react-ui`、`--webview` 已删除，不得复活。
7. **字号**：TSX 的 `className` 不得裸用 `text-sm` / `text-base` 等（自带 line-height 会盖掉 `body` 的 1.6）；写 `text-[13px]`。
8. **颜色**：TSX 的 `className` 任意值里不得出现 `#hex`；颜色只来自 `styles/tokens.css`（`pnpm check:colors` 另有全量扫描）。

其余事实源（不要去文档里找，直接读代码或跑脚本）：

- **桥接契约**：`SoufflePet/web/src/bridge/contracts.ts`、`protocol.ts`、`mock-host.ts` 与宿主 `Presentation/Web/` 的对齐由 `check:contract` 校验；传输、握手与错误码见 `protocol.ts`。
- **安全边界**：`LocalFileServer`（CSP、`/local-file` token、`/state` 分片）、`ChatRpc` 的路径白名单、可执行扩展名拒绝，全部在读代码即得；`docs/architecture.md` 是模块索引。
- **存储路径**：`SoufflePet.Core/Infrastructure/SoufflePaths.cs` 是唯一事实源，`SOUFFLEPET_DATA_DIR` 可重定向；测试里设它可隔离用户数据。
- **插件扩展点**：`SoufflePet.Plugin.Sdk/PluginBase.cs`、`PluginManifest.cs`、`IMessagePlatform.cs` 的 XML 注释即规范。
- **Live2D SDK 本地改造**：见 README 的「对 Live2DCSharpSDK 的本地修改」，改动前必读。

## 解决方案结构

```
SoufflePet.sln
├─ SoufflePet/                 # 主程序（Avalonia）
│  ├─ Presentation/            # 表现层：Windows / Native / Pet / Tray / Web（Bridge / Rpc / Dto / Theme）
│  ├─ Hosting/                 # 主窗口单例、热键、本地文件服务、UI 线程调度
│  ├─ Utils/                   # 开机自启、全局光标、窗口几何、WebView 数据目录
│  ├─ web/                     # React SPA 源码（Vite / React 19 / TS / Tailwind 4）
│  ├─ wwwroot/                 # 前端产物（app/，gitignore）
│  └─ Assets/                  # 图标、Live2DCubismCore.dll
├─ SoufflePet.Core/            # 无 Avalonia 的领域层
├─ SoufflePet.Core.Tests/      # xUnit
├─ SoufflePet.Plugins.Tests/   # xUnit
├─ SoufflePet.Plugin.Sdk/      # 插件契约
├─ Plugins/                    # 内置插件
├─ Live2DCSharpSDK.{App,Framework,OpenGL}/
├─ scripts/                    # check-docs.mjs 与规则自测
└─ docs/                       # 人读文档
```
