---
name: soufflepet-ui-contract
description: SoufflePet React SPA 与宿主之间的 v1 桥接契约（JSON-RPC over NativeWebView）。当需要改动或排查桥方法、DTO、事件/ChatOp、主题色、会话存储、安全白名单、路由或窗口行为时使用；按主题加载 references 下的分册，避免一次读完整份长文档。
---

# SoufflePet React UI 桥接契约（v1，冻结）

> 状态：**已冻结**，实现以此 skill 为准。
> TypeScript 类型镜像：`SoufflePet/web/src/bridge/contracts.ts`；宿主实现：`SoufflePet/Presentation/Web/`（`ChatRpc` / `SettingsApi` / `Dto`）；mock 宿主：`SoufflePet/web/src/bridge/mock-host.ts`。
> 变更规则：任何字段 / 方法 / 事件的新增都必须升 `protocolVersion`；v1 内只允许**新增可选字段**与**新增方法**，不允许改语义或删除。
> §13 是 v4 时期的历史变更记录，具体行为以当前代码与 §1–§12 为准。
> 历史方案：v4 重构方案与 WebView 前置结论已归档进 §13，见 [06-routing-window-mock-version.md](references/06-routing-window-mock-version.md)。

## 分册索引

| 分册 | 内容 | 什么时候读 |
| --- | --- | --- |
| [01-overview-transport-errors.md](references/01-overview-transport-errors.md) | 分层目的、页面↔宿主报文、握手/重同步、合帧/分片、错误码 | 改传输层、排查 rev 跳号或超大 payload |
| [02-dto.md](references/02-dto.md) | `ChatMessageDto`、`ChatSnapshotDto`、`SessionSummaryDto`、`ThemeDto` 等全部 DTO | 新增/修改任何桥字段 |
| [03-methods.md](references/03-methods.md) | 方法白名单（应用/会话/对话/命令/窗口/设置） | 新增 RPC 或改参数 |
| [04-events-and-ops.md](references/04-events-and-ops.md) | 宿主推送事件与 `ChatOp` 增量操作 | 改会话增量同步 |
| [05-theme-storage-security.md](references/05-theme-storage-security.md) | 颜色/主题约束、落盘位置与兼容、安全白名单与 CSP | 动主题 token、文件访问、本地服务 |
| [06-routing-window-mock-version.md](references/06-routing-window-mock-version.md) | 路由、窗口行为、mock 场景、版本与 v4 差异记录 | 改窗口/路由、补 mock、升级协议 |

## 改契约时的同步清单

1. **宿主 DTO**：`SoufflePet/Presentation/Web/Dto/Dto.cs` + 对应 `ChatRpc` / `SettingsApi` 映射。
2. **前端类型**：`SoufflePet/web/src/bridge/contracts.ts`（字段可选性与注释保持一致）。
3. **mock 宿主**：`SoufflePet/web/src/bridge/mock-host.ts` 补同名方法与事件，保证纯前端可跑。
4. **本 skill**：更新对应分册；新增方法同时进 `03-methods.md`，新增 DTO 字段进 `02-dto.md`。
5. **验证**：`pnpm --dir SoufflePet/web verify`（typecheck + check:colors + test + build）、必要时 `dotnet build SoufflePet.sln`。

## 不可违反的约束

- 页面不直接读本地文件、不进数据库、不发任意外网请求；一切状态读写走白名单方法。
- 主题色只用 tokens（`check:colors` 会校验），不要写死颜色值。
- 本地文件只经 `/local-file?token=` 或 `chat.file.open`（限会话附件 / 工作区内文件 / 本会话 read_file 引用过的文件，拒绝可执行扩展名）。
- 外部链接只允许 `http/https`；`file:///` 链接转本地路径后走 `chat.file.open`。
- 页面崩溃或刷新只靠 `hello → snapshot` + `rev` 重同步恢复。
