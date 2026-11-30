# 插件架构规范

本文约定 SoufflePet 插件的目录组织、生命周期与对外契约。插件实现只依赖 `SoufflePet.Plugin.Sdk`，不要引用 `SoufflePet` 或 `SoufflePet.Core`。

## 1. 标准目录

```text
Plugins/SoufflePet.Plugin.<Name>/
├─ plugin.json              # 清单：id、名称、版本、host、config、approvalTools
├─ <Name>Plugin.cs          # 入口：PluginBase 子类，保留在根目录
├─ Common/                  # 纯工具与常量
├─ Configuration/           # 配置模型、默认值、校验
├─ Contracts/               # 内部接口与数据契约
├─ Events/                  # 入站事件解析/分发
├─ Features/                # 对外能力（工具、命令）
├─ History/                 # 会话缓存与上下文同步
├─ Messaging/               # 出站消息构造与发送
├─ Support/                 # 平台辅助逻辑（引用、冷却、去重）
└─ Transport/               # 网络连接（WebSocket/HTTP/本地监听）
```

`NapCat` 是参考实现；`WebChat`、`QqBot`、`BrowserUse`、`DsmlCleaner` 已按同一规范对齐。入口类保持在插件根目录，子目录使用与目录一致的子命名空间。

## 2. 生命周期

1. 宿主扫描 `SoufflePet/bin/.../plugins` 与 `~/.souffle/plugins` 下的 `plugin.json`。
2. 首次需要工具或平台能力时创建独立 `AssemblyLoadContext` 并加载程序集。
3. 调用 `InitializeAsync(PluginContext)`；插件可在此读取配置、订阅事件、启动连接。
4. 插件实现 `IMessagePlatform` 时由 `PluginService` 自动注册到 `PlatformService`。
5. 停用/卸载时依次 `ShutdownAsync` → 退订事件 → 卸载 `AssemblyLoadContext`；退订必须完成，否则程序集无法回收。
6. 单个插件加载或调用失败只影响自身，宿主与其它插件继续运行。

## 3. 三种扩展形态

### 3.1 工具

在 `BuildTools` / `GetTools` 中返回 `AIFunction`。插件工具与宿主本地工具重名时自动加 `插件id__` 前缀。工具超时会触发 `CancellationToken` 取消，插件必须把该令牌传入内部等待与 I/O，否则会占用执行锁导致后续调用排队。

### 3.2 正文后处理

实现响应过滤器并通过 `ResponsePipeline` 参与流式正文处理；异常由管线兜底，原样放行正文。参考 `DsmlCleaner`。

### 3.3 消息平台

实现 `IMessagePlatform`：接收平台事件后通过 `OnMentioned` 上报 `PlatformIncomingMessage`（按 `MessageId` 去重），并实现发送、会话枚举、历史读取与命令回执。平台提示词放在 `PlatformPrompt`，不要写进消息正文。

## 4. 配置与数据

| 内容 | 路径 |
| --- | --- |
| 默认配置 | `plugin.json` 的 `config` 段 |
| 用户配置 | `~/.souffle/plugin-configs/<id>.json`（覆盖默认值，重建插件不丢失） |
| 运行期数据 | `~/.souffle/plugin-data/<id>/` |
| 用户安装目录 | `~/.souffle/plugins/<id>/` |

`plugin.json` 描述插件 id、名称、版本、配置默认值与 `approvalTools`；不要修改插件 id 或程序集名。

## 5. 审批与安全

- 只有 `plugin.json` 的 `approvalTools` 显式声明的工具才走人工审批；未声明的工具直接执行。
- 审批不是安全沙箱：插件仍以宿主进程权限运行。涉及文件、命令、网络的工具应自行做参数校验与路径约束。
- 插件不要自带 `SoufflePet.Plugin.Sdk.dll` 与 `Microsoft.Extensions.AI.Abstractions.dll` 副本，二者由宿主共享。

## 6. 打包

```powershell
# 本地调试：构建后自动部署到宿主插件目录
dotnet build Plugins\SoufflePet.Plugin.<Name>

# 发行：生成可导入 zip
dotnet publish Plugins\SoufflePet.Plugin.<Name> -c Release
```

产物与 `plugin.json` 的目录结构必须保持一致，不要修改插件 id 或程序集名。
