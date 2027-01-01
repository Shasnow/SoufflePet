# 插件架构规范

本文约定 SoufflePet 插件的目录组织、生命周期与对外契约。插件实现只依赖 `SoufflePet.Plugin.Sdk`，不要引用 `SoufflePet` 或 `SoufflePet.Core`。

## 1. 标准目录

```text
Plugins/SoufflePet.Plugin.<Name>/
├─ plugin.json              # 清单：id、名称、版本、host、config、configSchema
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

`NapCat` 是参考实现；`QqBot`、`BrowserUse`、`WebSearch`、`DsmlCleaner` 已按同一规范对齐。入口类保持在插件根目录，子目录使用与目录一致的子命名空间。

## 2. 生命周期

1. 宿主扫描 `SoufflePet/bin/.../plugins` 与 `~/.souffle/plugins` 下的 `plugin.json`。
2. 首次需要工具或平台能力时创建独立 `AssemblyLoadContext` 并加载程序集。
3. 调用 `InitializeAsync(PluginContext)`；插件可在此读取配置、订阅事件、启动连接。
4. 插件实现 `IMessagePlatform` 时由 `PluginService` 自动注册到 `PlatformService`。
5. 停用/卸载时依次 `ShutdownAsync` → 退订事件 → 卸载 `AssemblyLoadContext`；退订必须完成，否则程序集无法回收。
6. 单个插件加载或调用失败只影响自身，宿主与其它插件继续运行。

## 3. 扩展形态

### 3.1 工具

在 `BuildTools` / `GetTools` 中返回 `AIFunction`。插件工具与宿主本地工具重名时自动加 `插件id__` 前缀。工具超时会触发 `CancellationToken` 取消，插件必须把该令牌传入内部等待与 I/O，否则会占用执行锁导致后续调用排队。

### 3.2 正文后处理

实现响应过滤器并通过 `ResponsePipeline` 参与流式正文处理；异常由管线兜底，原样放行正文。参考 `DsmlCleaner`。

### 3.3 消息平台

实现 `IMessagePlatform`：接收平台事件后通过 `OnMentioned` 上报 `PlatformIncomingMessage`（按 `MessageId` 去重），并实现发送、会话枚举、历史读取与命令回执。平台提示词放在 `PlatformPrompt`，不要写进消息正文。

### 3.4 工具拦截器

入口类同时实现 `IToolInterceptor`：宿主自动登记所有启用插件的拦截器，按 `Order`（默认 0，越小越先）再按插件加载顺序串联，包裹本地、插件与 MCP 工具。拦截器可查看工具名/参数与会话调用上下文，调用 `next` 继续执行或直接返回结果；异常由宿主兜底为错误文本且不执行后续工具。

### 3.5 插件 UI

入口类通过 `PluginContext.Ui`（`IPluginUi`）调用 `ShowAsync` 展示 `PluginUiView`：标题、说明与声明式组件树。宿主渲染通用 `plugin-ui` 卡片，用户点击按钮后把 `ActionId` 与表单 `Values` 回传给插件；关闭、取消或界面不可用时返回 `null`。插件可多次调用实现多步交互。设置 `PluginUiView.Slot = PluginUiSlots.ComposerPanel` 时，界面不插入消息流，而是内联在输入卡上方（内置 `ask-user` 插件用它在提问时逐题展示问题）。

插件还可以通过 `RegisterSlotAsync` / `UpdateSlotAsync` / `UnregisterSlotAsync` 把常驻 UI 注册到宿主界面插槽（例如 `PluginUiSlots.ComposerLeading`：对话输入框左下角操作区），使用 `Popover` / `MenuItem` 等通用节点自行绘制入口与菜单；会话级常驻项通过 `RegisterSessionSlotAsync` / `UpdateSessionSlotAsync` / `UnregisterSessionSlotAsync` 注册到 `composer.panel` 或 `composer.leading`，只在该会话显示。宿主通过通用 `plugin.ui.action` 回传操作，插件停用/卸载或会话删除时自动清理对应插槽项。

### 3.6 插件命令、消息提醒与会话生命周期

- 重写 `OnCommandsBuilding`（宿主调用 `BuildCommands`）注册 `PluginSlashCommand`；宿主将其并入 `chat.command.list`、`/help` 与执行链路，`AllowFromPlatform` 默认 `false`。
- 实现 `IPromptContextContributor` 可按 `sessionId` 返回本轮用户消息的补充说明，宿主作为 `<system_reminder>` 块追加在用户消息末尾，不修改系统提示词。
- 实现 `ISessionLifecycle` 可接收 `OnSessionDeletedAsync(sessionId)`，在会话删除时清理插件保存的会话级状态。
- 工具调用内通过 `PluginContext.CurrentSessionId` 获取当前会话 id。

## 4. 配置与数据

| 内容 | 路径 |
| --- | --- |
| 默认配置 | `plugin.json` 的 `config` 段 |
| 用户配置 | `~/.souffle/plugin-configs/<id>.json`（覆盖默认值，重建插件不丢失） |
| 运行期数据 | `~/.souffle/plugin-data/<id>/` |
| 用户安装目录 | `~/.souffle/plugins/<id>/` |

`plugin.json` 描述插件 id、名称、版本、配置默认值与配置表单 `configSchema`；不要修改插件 id 或程序集名。

## 5. 安全与权限

- 插件可扩展工具、斜杠命令、本轮消息提醒、正文后处理、消息平台、工具拦截器（`IToolInterceptor`）、插件 UI（`IPluginUi`）与会话生命周期（`ISessionLifecycle`）。
- 插件以宿主进程权限运行，不是安全沙箱；涉及文件、命令、网络的工具应自行做参数校验与路径约束。
- 工具拦截器按 `Order`（默认 0，越小越先）再按插件加载顺序串联所有工具调用，不调用 `next` 即短路；拦截器抛异常时宿主返回错误文本且不执行后续工具。
- 插件 UI 是声明式组件树白名单（stack/row/text/code/image/divider/input/textarea/select/checkbox/button/popover），宿主只渲染白名单节点并限制节点数量、深度与文本长度，不执行任意 HTML/JS。
- 内置 `approval` 插件通过工具拦截器 + 插件 UI 提供工具确认：模式（`manual`/`full`）与需要确认的工具列表写在插件配置中；停用该插件即移除拦截，工具直接执行。
- 插件不要自带 `SoufflePet.Plugin.Sdk.dll` 与 `Microsoft.Extensions.AI.Abstractions.dll` 副本，二者由宿主共享。

## 6. 打包

```powershell
# 本地调试：构建后自动部署到宿主插件目录
dotnet build Plugins\SoufflePet.Plugin.<Name>

# 发行：生成可导入 zip
dotnet publish Plugins\SoufflePet.Plugin.<Name> -c Release
```

产物与 `plugin.json` 的目录结构必须保持一致，不要修改插件 id 或程序集名。
