# 迁移说明：原有技能已下线

本目录原来放两份面向智能体的技能文档，现已按盲法消融实验的结论下线（实验记录与预登记规则见仓库历史提交）：

| 原技能 | 现在的事实源 |
| --- | --- |
| `soufflepet-review`（审查清单） | 验证命令在 `AGENTS.md`「常用命令」；仓库约定由 `scripts/check-docs.mjs` 强制执行；代码级约束（线程安全、生命周期、超时取消）由 `SoufflePet.Core.Tests` / `SoufflePet.Plugins.Tests` 覆盖 |
| `soufflepet-ui-contract`（46 KB 桥契约） | 传输与错误码：`SoufflePet/web/src/bridge/protocol.ts`；DTO：`contracts.ts` 与宿主 `Presentation/Web/Dto/Dto.cs`；方法 / 事件 / ChatOp 白名单：`pnpm --dir SoufflePet/web check:contract`；安全与存储：宿主 `LocalFileServer.cs`、`ChatRpc.cs`、`SoufflePetPaths.cs` |

新增约定时不要往回写文档：能给检查脚本表达的写成 `scripts/check-docs.mjs` 的规则并补 `scripts/check-docs.test.mjs` 用例。
