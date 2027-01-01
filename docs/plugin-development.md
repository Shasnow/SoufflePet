# 插件开发指南

SoufflePet 的插件是独立的 .NET 程序集，通过 `plugin.json` 声明后由宿主发现、加载，可以向对话模型提供工具（`AIFunction`）、注册斜杠命令、按会话向本轮用户消息追加说明、对模型回复做流式后处理（响应钩子）、接入消息平台、拦截工具调用（`IToolInterceptor`），或通过声明式 UI 能力展示插件自己的界面。新增能力不需要修改主程序代码。

## 1. 架构与运行方式

```
SoufflePet（宿主）
└─ PluginService
   ├─ 扫描 plugins 目录 → 读取 plugin.json
   ├─ 每个插件独占一个可卸载的 AssemblyLoadContext
   ├─ 实例化 PluginBase → InitializeAsync → BuildTools / BuildCommands（收集工具与斜杠命令）→ 每轮响应钩子
   ├─ 每轮对话：本地工具 + 插件工具 + MCP 工具 → 工具拦截器管道（IToolInterceptor）→ ChatOptions.Tools
   ├─ 每轮用户消息：时间感知 + 插件按会话贡献的提醒（IPromptContextContributor）→ <system_reminder>
   ├─ 每轮正文：按插件顺序串联响应钩子 → 界面
   └─ 插件 UI：Context.Ui.ShowAsync → 通用 plugin-ui 卡片 → 用户操作回传插件
```

- 契约程序集 `SoufflePet.Plugin.Sdk.dll` 与 `Microsoft.Extensions.AI.Abstractions.dll` 由宿主共享，插件不要自带这两个 dll 的副本。
- 插件入口类型必须继承 `PluginBase`；宿主按它发现、实例化插件，并调用 `InitializeAsync` / `BuildTools` / `BuildCommands` / `ShutdownAsync`。
- 插件工具与主程序工具走同一条 `AIFunction` 调用通道：模型发起调用 → 宿主执行 → 结果回传模型。
- 插件工具由宿主套上守卫：单次调用超时（`timeoutSeconds`）与异常捕获，失败只影响该次调用。超时后宿主会取消传给工具的 `CancellationToken`，插件应把它继续传给内部等待与 I/O，否则已放弃的操作可能继续占着插件自己的锁或资源。
- 工具拦截器（`IToolInterceptor`）可拦截所有暴露给模型的工具调用；插件 UI（`IPluginUi`）使用声明式组件树，由宿主统一渲染。
- 插件响应钩子也有异常守卫：处理失败时原样放行文本，插件失败次数 +1，不影响本次回复。

## 2. 依赖要求

| 项 | 要求 |
| --- | --- |
| 目标框架 | `net10.0` |
| 契约包 | 项目引用 `SoufflePet.Plugin.Sdk` |
| AI 抽象 | `Microsoft.Extensions.AI`（`AIFunctionFactory` 与 `AIFunction` 位于 `Microsoft.Extensions.AI.Abstractions`） |
| 版本 | 与宿主使用的版本保持一致（当前 10.11.0） |

```xml
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <Nullable>enable</Nullable>
  </PropertyGroup>

  <ItemGroup>
    <ProjectReference Include="..\..\SoufflePet.Plugin.Sdk\SoufflePet.Plugin.Sdk.csproj" />
    <PackageReference Include="Microsoft.Extensions.AI" Version="10.11.0" />
  </ItemGroup>

  <ItemGroup>
    <None Update="plugin.json">
      <CopyToOutputDirectory>PreserveNewest</CopyToOutputDirectory>
    </None>
  </ItemGroup>
</Project>
```

## 3. 最小插件示例

### plugin.json

```json
{
  "id": "hello-kit",
  "name": "示例插件",
  "version": "1.0.0",
  "author": "your-name",
  "description": "提供一个示例工具",
  "assembly": "HelloKit.dll",
  "entryType": "HelloKit.HelloPlugin",
  "timeoutSeconds": 30,
  "config": {
    "greeting": "你好"
  }
}
```

字段说明：

| 字段 | 必填 | 说明 |
| --- | --- | --- |
| `id` | 是 | 唯一标识，只能包含字母、数字、`-`、`_`；同时用于设置持久化与工具名冲突时的前缀 |
| `assembly` | 是 | 入口程序集相对插件目录的路径 |
| `name` | 否 | 展示名称，缺省用 `id` |
| `version` / `author` / `description` | 否 | 界面展示信息 |
| `entryType` | 否 | 入口类型全名；省略时取程序集内唯一的 `PluginBase` 子类 |
| `timeoutSeconds` | 否 | 单个工具调用超时秒数，宿主限制 1–3600，默认 30 |
| `config` | 否 | 任意 JSON，原样交给 `PluginContext.Configuration` |
| `configSchema` | 否 | 配置表单描述；声明后插件窗口会生成可视化配置，见第 6 节 |

### HelloPlugin.cs

```csharp
using System.Collections.Generic;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using SoufflePet.Plugin.Sdk;

namespace HelloKit;

public sealed class HelloPlugin : PluginBase
{
    protected override void OnToolsBuilding(ICollection<AIFunction> tools)
    {
        // 配置默认值来自 plugin.json 的 config 段；用户保存后由 ~/.souffle/plugin-configs/<id>.json 覆盖
        var greeting = Context.Configuration?.TryGetProperty("greeting", out var value) == true
            ? value.GetString()
            : "你好";

        tools.Add(AIFunctionFactory.Create(
            () => Greet(greeting!),
            "hello_greet",
            "向用户打招呼。"));

        Context.Logger.LogInformation("已就绪，共 {Count} 个工具", tools.Count);
    }

    private static string Greet(string greeting) => $"{greeting}，我是插件！";
}
```

带参数的工具：

```csharp
private static string Echo(
    [Description("要回显的文本")]
    string text,
    CancellationToken cancellationToken = default) => text;
```

参数上的 `[Description]` 会进入工具的 JSON Schema，模型据此填写参数，务必写清楚。

插件需要缓存或其它运行期数据时，写入 `Context.DataDirectory`（`~/.souffle/plugin-data/<id>`，目录由插件按需创建）。不要写进插件目录或 `plugin-configs`，这样重建插件、重置配置都不会清掉这些数据。

### 3.1 自定义工具气泡标题（可选）

插件可以给工具配一个展示标题，聊天里会显示成「回显 · hello」而不是「调用工具：echo」。做法是给 `AIFunctionFactory.Create` 传 `AIFunctionFactoryOptions`，并在 `AdditionalProperties` 里写 `display` 模板；`{参数路径}` 会替换成模型实际传入的字符串（点分对象属性、`[i]` 取数组元素，如 `{questions[0].question}` 取第一道问题；折叠空白、超长截断）：

```csharp
tools.Add(AIFunctionFactory.Create(
    Echo,
    new AIFunctionFactoryOptions
    {
        Name = "echo",
        Description = "回显文本。",
        AdditionalProperties = new Dictionary<string, object?>
        {
            ["display"] = "回显 · {text}",
        },
    }));
```

不设置 `display` 时，插件工具在气泡里回退为「调用工具：工具名」；模板展开为空时同样回退。内置工具与 MCP 工具不需要插件处理：宿主会按内置规则或 MCP 服务的 `title` 生成标题。

### 3.2 工具调用拦截器（可选）

入口类同时实现 `IToolInterceptor`，宿主加载插件后会自动登记；所有暴露给模型的工具（本地、插件与 MCP 工具）都会按 `Order`（默认 0，越小越先）再按插件发现顺序经过拦截器管道：

```csharp
public sealed class GuardPlugin : PluginBase, IToolInterceptor
{
    public async Task<object?> InvokeAsync(
        ToolCallInfo call,
        Func<CancellationToken, Task<object?>> next,
        CancellationToken cancellationToken)
    {
        if (call.ToolName == "pwsh" && !IsSafe(call.Arguments))
            return "已阻止这次调用。";
        return await next(cancellationToken);
    }
}
```

- `ToolCallInfo` 提供实际工具名、`AIFunctionArguments` 参数、`SessionId` 与 `CallId`。插件工具重名时宿主会加 `{插件id}__` 前缀；按名称匹配时建议兼容去掉前缀后的原名（内置 `approval` 插件即如此）。
- 不调用 `next` 即短路，返回的内容直接作为工具结果交给模型；调用 `next` 则继续执行后续拦截器与实际工具。
- 多个拦截器按 `Order`（默认 0，越小越先）再按插件加载顺序串联；拦截器抛异常时宿主记录日志并返回「工具拦截器处理失败」文本，不执行后续工具。计划模式的只读拦截（`plan-todo`）把 `Order` 设为负数，确保先于审批确认等拦截器拒绝受控工具。
- 拦截器在工具调用的异步上下文内运行，`CancellationToken` 随对话停止/工具超时取消，内部等待与 I/O 必须继续传递该令牌。
- 内置 `approval` 插件是示例：它在 `manual` 模式下通过插件 UI 等待用户确认，`full` 模式直接放行，并按配置的 `tools` 列表过滤需要确认的工具。停用插件即移除对应拦截器；插件与宿主同进程，拦截器只能作为提醒，不能当成安全沙箱。

### 3.3 插件命令与消息提醒（可选）

重写 `OnCommandsBuilding` 注册斜杠命令：

```csharp
protected override void OnCommandsBuilding(ICollection<PluginSlashCommand> commands)
{
    commands.Add(new PluginSlashCommand(
        "plan",
        "进入或退出计划模式",
        "切换当前会话的计划模式",
        async (context, cancellationToken) =>
        {
            // context.SessionId / context.Argument / context.FromPlatform
            return new PluginCommandResult(true, "已切换");
        },
        AllowFromPlatform: false));
}
```

- 宿主把插件命令并入 `chat.command.list`、`/help` 与执行链路；命令名或别名与内置命令或更早注册的插件命令冲突时跳过并记录警告。
- `AllowFromPlatform` 默认 `false`，消息平台发送该命令会被拒绝；只有桌面端会话能执行。
- 命令处理器抛出的非取消除异常会被转成失败结果，不会中断宿主。`PluginCommandResult.Skipped` 表示只返回提示、不是错误。

实现 `IPromptContextContributor` 可以按会话给本轮用户消息追加说明：

```csharp
public string? BuildUserMessageReminder(string sessionId) =>
    IsPlanMode(sessionId) ? "【计划模式】只能使用只读工具..." : null;
```

- 返回的文本作为独立的 `<system_reminder>` 块追加在用户消息末尾，不修改系统提示词，也不影响系统提示词前缀缓存。
- 不需要时返回 `null` 或空白，普通对话的消息文本保持不变。
- 工具调用内可通过 `Context.CurrentSessionId` 获取当前会话 id（不在会话上下文内时为 `null`），用于按会话保存插件状态。

### 3.4 插件 UI（可选）

插件通过 `Context.Ui`（`IPluginUi`）提交自己的声明式界面，宿主负责渲染通用 `plugin-ui` 卡片并把用户操作回传：

```csharp
var view = PluginUi.View(
    "需要你的确认",
    PluginUi.Stack(8,
        PluginUi.Text("模型请求执行工具「pwsh」", weight: "semibold"),
        PluginUi.Code(detail),
        PluginUi.Divider(),
        PluginUi.Row(8,
            PluginUi.Button("allow", "允许执行", "primary"),
            PluginUi.Button("deny", "拒绝", "danger"))));

var result = await Context.Ui.ShowAsync(view, cancellationToken);
if (result?.ActionId == "allow")
{
    // 用户点击了允许按钮
}
```

- `ShowAsync` 在发起调用的会话里展示卡片并等待用户点击某个操作按钮；返回 `PluginUiResult`（`ActionId` 与表单 `Values`）。用户关闭、对话停止、不在会话上下文内或界面不可用时返回 `null`。
- 可多次调用 `ShowAsync` 实现多步交互。
- 节点白名单：`stack`、`row`、`text`、`code`、`image`、`divider`、`input`、`textarea`、`select`、`checkbox`、`button`、`popover`；宿主只按白名单渲染并套用现有主题样式，不执行任意 HTML/JS。节点数量、嵌套深度与文本长度有上限，超限时请求被拒绝并返回 `null`。
- `image` 节点渲染内联图片（`PluginUi.Image(dataUrl, alt)`）：`text` 必须是 `data:image/...;base64,` 开头的 SVG / PNG / JPEG / WebP / GIF，拒绝外部 URL，长度上限 200000 字符，`description` 作为替代文本。二维码等图片内容由插件自行生成。
- `button` 必须提供 `actionId`；`input` / `textarea` / `select` / `checkbox` 的 `field` 作为 `PluginUiResult.Values` 的键（checkbox 为 `"true"` / `"false"`）。
- `PluginUi.MenuItem(actionId, label, description, selected, icon)` 生成菜单项样式的按钮（标题 + 说明 + 选中勾选），适合放在 `popover` 内容里。
- `PluginUi.Popover(label, icon, children...)` 生成弹出层节点：`label` 为触发按钮文案，`icon` 为可选图标名（`shield-check` / `shield-alert` / `settings` / `sliders` / `lock` / `zap` / `check` / `blocks`，未知图标忽略），子节点在点击后弹出。
- `PluginUiView.Dismissible`（默认 `true`）控制卡片是否显示关闭按钮；关闭时 `ShowAsync` 返回 `null`。
- `PluginUiView.Slot`（可选）把一次性界面渲染到宿主插槽：`PluginUiSlots.ComposerPanel`（`"composer.panel"`）内联在对话输入卡上方（原提问面板位置）而不是插入消息流；不设时按消息流卡片展示。目前只接受 `composer.panel`，其他值会被宿主拒绝并返回 `null`。

#### 常驻插槽 UI

插件可以把 UI 注册到宿主界面的固定插槽，常驻显示并由操作回调更新。当前支持的插槽：

| 插槽常量 | 位置 |
| --- | --- |
| `PluginUiSlots.ComposerLeading`（`"composer.leading"`） | 对话输入框左下角操作区（附件按钮右侧，与旧版审批模式选择器相同的位置） |
| `PluginUiSlots.SidebarPage`（`"sidebar.page"`） | 左侧导航栏页面入口：`Title` 为导航文案（必填，≤ 80 字符）、`Icon` 为可选导航图标、`Description` 为页面说明、`Content` 为页面主体，点击进入 `#/plugin/<pluginId>/<pageId>` |
| `PluginUiSlots.ComposerPanel`（`"composer.panel"`） | 输入卡上方面板：由 `ShowAsync` 发起的一次性请求面板（内置 `ask-user` 插件即以此展示提问面板），标题栏可最小化为单行标题、再点展开；也可以注册为会话级常驻项，与一次性面板一起显示 |

```csharp
private const string SlotId = "mode-picker";

protected override async Task OnInitializedAsync(CancellationToken cancellationToken)
{
    await Context.Ui.RegisterSlotAsync(
        PluginUiSlots.ComposerLeading,
        SlotId,
        BuildSlotView(),
        OnSlotActionAsync,
        cancellationToken);
}

private PluginUiView BuildSlotView() => PluginUi.View(
    null,
    PluginUi.Popover(
        "手动审批",
        "shield-check",
        PluginUi.Stack(0,
            PluginUi.Text("审批模式", tone: "muted", weight: "semibold"),
            PluginUi.MenuItem("manual", "手动审批", "执行前询问", selected: true, icon: "shield-check"),
            PluginUi.MenuItem("full", "完全权限", "直接执行", selected: false, icon: "shield-alert"))),
    dismissible: false);

private async Task OnSlotActionAsync(PluginUiResult result)
{
    // 处理操作并刷新插槽界面
    await Context.Ui.UpdateSlotAsync(PluginUiSlots.ComposerLeading, SlotId, BuildSlotView());
}
```

- `RegisterSlotAsync(slot, id, view, onAction)`：同一插件同一 `id` 覆盖原插槽项；宿主收到操作后调用 `onAction`，回调内用 `UpdateSlotAsync` 刷新界面。
- 左侧导航栏页面示例（`PluginUi.Page` 会把 `Dismissible` 设为 `false`）：

```csharp
await Context.Ui.RegisterSlotAsync(
    PluginUiSlots.SidebarPage,
    "overview",
    PluginUi.Page(
        "状态面板",
        PluginUi.Stack(8,
            PluginUi.Text($"当前已处理 {count} 条消息", weight: "semibold"),
            PluginUi.Button("refresh", "刷新", "primary")),
        icon: "zap",
        description: "查看插件运行状态"),
    OnPageActionAsync,
    cancellationToken);
```

  页面操作同样经 `plugin.ui.action` 回传，回调里可用 `UpdateSlotAsync(PluginUiSlots.SidebarPage, "overview", ...)` 原地刷新页面；插件停用或卸载后宿主自动移除导航项，停留在旧路由时界面显示不可用占位。
- `UpdateSlotAsync(slot, id, view)`：只更新视图，保留原操作回调；`UnregisterSlotAsync(slot, id)` 注销插槽项。插件停用/卸载时宿主自动清理该插件的全部插槽项。
- 会话级常驻项：`RegisterSessionSlotAsync(sessionId, slot, id, view, onAction)`、`UpdateSessionSlotAsync(sessionId, slot, id, view)`、`UnregisterSessionSlotAsync(sessionId, slot, id)`。支持 `composer.panel` 与 `composer.leading`；`composer.panel` 的常驻项必须是会话级的，只在该会话的输入卡上方显示（与 `ShowAsync` 的一次性面板互不覆盖）；`composer.leading` 既有全局注册（`RegisterSlotAsync`）也可以按会话注册。`sidebar.page` 只支持全局注册。
- 插槽操作通过宿主通用 `plugin.ui.action` 回传，与 `ShowAsync` 的会话卡片互不干扰。
- 插件在操作回调里需要把状态写回自己的配置时，可调用 `Context.SaveConfigurationAsync(config)`：宿主合并写入 `plugin-configs` 并更新清单配置，**不重载当前插件实例**；插件应同时更新自身内存状态。

## 4. 响应后处理钩子（可选）

除了工具，插件还可以对模型正文做流式后处理，重写三个钩子即可：

```csharp
public sealed class MyPlugin : PluginBase
{
    private readonly MyFilter _filter = new();

    // 每轮回复开始：返回 false 表示本轮不参与；参与前重置状态
    protected override bool OnResponseStarting(string modelId)
    {
        if (!modelId.Contains("deepseek", StringComparison.OrdinalIgnoreCase)) return false;
        _filter.Reset();
        return true;
    }

    // 每收到一段正文增量
    protected override string OnResponseDelta(string text) => _filter.Process(text);

    // 本轮正文结束：返回仍暂存的内容
    protected override string OnResponseCompleted() => _filter.Flush();
}

internal sealed class MyFilter
{
    public void Reset() { }
    public string Process(string text) => text;   // 可返回空串暂存
    public string Flush() => string.Empty;
}
```

不提供工具的插件不需要重写任何工具钩子；初始化逻辑（读取配置、打日志等）放在 `OnInitializedAsync` 里即可。

- `OnResponseStarting(modelId)` 每轮调用一次，默认返回 `false`，必须重写并返回 `true` 才会参与。
- 插件实例跨轮复用，务必在 `OnResponseStarting` 里清空缓冲；`OnResponseDelta` 可能收到被拆开的半个标记，返回空串可暂存。
- 多个插件按启用顺序串联：`OnResponseDelta` 依次处理每个增量；收尾时某个插件的 `OnResponseCompleted` 返回值会继续经过后面的插件。
- 钩子抛异常时，宿主原样放行文本并把插件失败次数 +1，本轮后续不再调用该插件。
- 典型用途：清理模型泄漏的 DSML 工具调用标记，可按 `modelId` 只对特定模型生效。

内置的 `dsml-cleaner` 插件就是该机制的示例，`config.models` 为空表示全部模型：

```json
"config": {
  "models": ["deepseek-chat", "deepseek-reasoner"]
}
```

## 5. 消息平台插件（可选）

插件除了扩展工具与正文，还可以把外部聊天平台接进来。让入口类同时实现 `IMessagePlatform` 即可：插件启用时宿主自动把实例注册到 `PlatformService`，停用或卸载时自动注销并退订 `OnMentioned`，插件不需要自己向宿主登记。

### 接口

```csharp
public interface IMessagePlatform
{
    string Id { get; }
    string? PlatformPrompt { get; }
    Task<IReadOnlyList<PlatformConversation>> GetConversationsAsync();
    Task<string> GetMessagesAsync(string conversationId, int limit = 20);
    Task SendMessageAsync(string conversationId, string message);
    Task SendAttachmentAsync(string conversationId, PlatformAttachment attachment);
    event EventHandler<PlatformIncomingMessage>? OnMentioned;
}
```

| 成员 | 说明 |
| --- | --- |
| `Id` | 平台标识，模型工具里的 `platform` 参数用它；与 `plugin.json` 的 `id` 无关 |
| `PlatformPrompt` | 平台提示词，注入系统提示词（如「这是你自己的 QQ」「你正在托管主人的 QQ」，或引用/@ 等平台消息写法）；null 或空白时不注入 |
| `GetConversationsAsync` | 返回已知会话，按最近活跃排序；只返回本次运行期间收到过消息的会话也可以 |
| `GetMessagesAsync` | 返回该会话最近消息的文本，格式自定，但应带上发送者（如「发送者：正文」）；会话 id 由调用方给出，不必每行重复 |
| `SendMessageAsync` | 向指定会话发送文本 |
| `SendAttachmentAsync` | 向指定会话发送本地图片或文件 |
| `AllowsPlatformCommands` | 该发送者能否在平台消息里执行命令（`/model`、`/stop`、`/help`）；按插件自己的配置判断，接口默认返回 false（全部拒绝） |
| `OnMentioned` | 插件认为需要唤醒桌宠时触发，可能在任意后台线程 |

### 数据类型

| 类型 | 字段 | 用途 |
| --- | --- | --- |
| `PlatformConversation` | `ConversationId`、`DisplayName` | 会话；id 建议用 `kind:id` 形式，如 `group:12345`、`private:777` |
| `PlatformIncomingMessage` | `PlatformId`、`Content`、`Sender`、`MessageId`、`Context`、`SenderId`、`ConversationId`、`MentionsSelf`、`Quote` | 唤醒通知；宿主按 `MessageId` 去重，没有 id 时传 null。`Content` 是纯消息正文，**不要**再拼「[会话 id] 发送者：」前缀，也**不要**拼「@你」「引用消息」这类装饰——会话 / 发送者 / 「@ 了你」 / 「引用了某条消息」分别由 `ConversationId` / `Sender` / `MentionsSelf` / `Quote` 表达；`SenderId` 是平台内稳定用户 id（QQ 号、openid），宿主用它判定谁能执行平台命令 |
| `PlatformAttachment` | `FilePath`、`Kind`、`DisplayName` | 要发送的附件，只传本地绝对路径 |
| `PlatformAttachmentKind` | `Image`、`File` | 附件类型 |

### 约定

- 「是否新消息、是否值得提醒、是否是自己发的」都由插件判定，宿主不关心平台细节；只有确实需要桌宠处理时才抛 `OnMentioned`（例如被 @、被引用）。
- `Content` 只放正文：平台自己的展示前缀（会话 id、发送者昵称）由宿主按 `PlatformId` / `ConversationId` / `Sender` 组装。宿主凭「正文以 `/` 开头」识别平台命令，带前缀会让命令永远识别不到。
- 装饰同理走字段，不要拼进正文：@ 了桌宠用 `MentionsSelf = true`，引用了某条消息用 `Quote = "发送者：正文摘要"`（正文为空也可以上报，宿主照样会回应）。**把这些拼进正文是踩过的坑**：NapCat 群聊曾在正文前加「@你」，于是群里 @桌宠 发 `/model` 得到「@你 /model」，命令分支永远不命中、管理员判定也不触发，而私聊与唤醒词触发的消息却正常——这种「只有某个平台的某个场景坏掉」的问题很难靠肉眼看出来。
- 平台命令默认全部拒绝：需要在自己的插件设置里提供管理员名单（内置插件是 `commandAdmins` 配置项），并实现 `IMessagePlatform.AllowsPlatformCommands(senderId)` 按名单判定。接口默认返回 false，没实现的平台不能用命令触发任何操作；敏感命令（例如回滚）只能在桌面端执行。名单写进插件自己的配置（`plugin-configs/<id>.json`），不改 `SoufflePet.json`。
- 会话缓存要设上限，否则长时间挂机会持续增长（NapCat 插件按最近活跃淘汰，最多保留 200 个会话）。
- 附件只传路径，不要自己读成 base64 塞进模型上下文。宿主会先校验文件存在、不是目录、图片不超过 5 MB、其他文件不超过 50 MB，并按扩展名决定 `Kind`。
- `OnMentioned` 可能在后台线程触发，处理函数里不要长时间同步阻塞；耗时工作放到后台任务。

### 唤醒之后

宿主收到 `OnMentioned` 后，会把消息以「平台消息」气泡插入对话并生成一轮回复（不会自动弹出窗口）。模型看到的是
`<platform_message platform="…" conversation="…" sender="…" mentions_you="true" quote="…">` 提示块：会话 id 来自插件上报的 `ConversationId`，
正文（`<content>`）里不带任何前缀或装饰，`mentions_you` / `quote` 分别来自 `MentionsSelf` / `Quote`，
工具参数 `conversation` 也取自这个属性——所以插件务必把 `ConversationId` 传对，
否则模型只能自己 `list_platform_conversations` 猜会话。桌宠界面上的气泡会把标记拼在发送者后面
（如 `小明（@你 · 引用 小红：明天呢）：正文`），这部分由宿主负责，插件不需要关心。模型可用下列工具按会话操作：

| 工具 | 参数 | 作用 |
| --- | --- | --- |
| `get_platform_messages` | `platform`、`conversation`、`limit` | 读取该会话最近消息 |
| `send_platform_message` | `platform`、`conversation`、`message` | 向该会话发送文本 |
| `send_platform_attachment` | `platform`、`conversation`、`path`、`display_name` | 发送本地图片或文件 |

### 最小结构

```csharp
public sealed class DemoPlatformPlugin : PluginBase, IMessagePlatform
{
    public string Id => "demo";

    public string? PlatformPrompt => null;

    public event EventHandler<PlatformIncomingMessage>? OnMentioned;

    public Task<IReadOnlyList<PlatformConversation>> GetConversationsAsync() =>
        Task.FromResult<IReadOnlyList<PlatformConversation>>([]);

    public Task<string> GetMessagesAsync(string conversationId, int limit = 20) =>
        Task.FromResult(string.Empty);

    public Task SendMessageAsync(string conversationId, string message) => Task.CompletedTask;

    public Task SendAttachmentAsync(string conversationId, PlatformAttachment attachment) =>
        Task.CompletedTask;

    public override Task ShutdownAsync(CancellationToken cancellationToken)
    {
        // 断开 WebSocket / 停止轮询线程
        return Task.CompletedTask;
    }
}
```

参考实现见 `Plugins/SoufflePet.Plugin.NapCat`：OneBot 11 正向 WebSocket，含群聊 / 私聊、被 @ 或引用时唤醒、附件下载与发送。QQ 官方机器人插件 `Plugins/SoufflePet.Plugin.QqBot` 展示了另一套形态：OAuth access_token、WebSocket 网关鉴权/心跳/Resume，以及 `msg_id` / `msg_seq` 被动回复与主动消息回退。

## 6. 生命周期与线程约定

| 阶段 | 时机 | 约定 |
| --- | --- | --- |
| 构造 | 启用后首次加载时 | 构造函数应保持轻量，不要做耗时 I/O |
| `InitializeAsync` | 构造之后 | 宿主调用，不要重写；内部设置 `Context` 并触发 `OnInitializedAsync` |
| `OnInitializedAsync` | 初始化时 | 读取配置、准备资源；可用 `Context` 写日志 |
| `BuildTools` | 初始化之后 | 宿主调用，传入空集合并触发 `OnToolsBuilding` |
| `OnToolsBuilding` | 工具收集时 | 用 `tools.Add(...)` 添加工具；不提供工具时保持默认实现 |
| `BuildCommands` | 初始化之后 | 宿主调用，传入空集合并触发 `OnCommandsBuilding`；列出命令或执行前需要时宿主会按需加载已启用插件 |
| `OnCommandsBuilding` | 命令收集时 | 用 `commands.Add(...)` 注册斜杠命令；不提供命令时保持默认实现 |
| `IPromptContextContributor.BuildUserMessageReminder` | 每轮组装用户消息时 | 按会话返回追加在用户消息末尾的说明；不需要时返回 `null` |
| `ISessionLifecycle.OnSessionDeletedAsync` | 会话删除后 | 清理该会话的插件状态与持久化数据；宿主同时移除该会话的会话级插槽 |
| 调用 | 每轮对话中模型发起 | 可能在后台线程执行；参数里的 `CancellationToken` 会随对话取消或工具超时触发，内部等待必须传递它 |
| `IToolInterceptor.InvokeAsync` | 每次工具调用前（按 `Order` 再按插件发现顺序） | 不调用 `next` 即短路返回结果；抛出异常时终止后续工具 |
| `Context.Ui.ShowAsync` | 工具调用过程中需要展示插件 UI 时 | 等待用户操作；取消/关闭/无界面时返回 `null` |
| `Context.Ui.RegisterSlotAsync` / `UpdateSlotAsync` / `RegisterSessionSlotAsync` / `UpdateSessionSlotAsync` | 插件初始化或操作回调中 | 管理常驻插槽 UI；会话级项按 `sessionId` 隔离；操作回调中刷新界面 |
| `Context.SaveConfigurationAsync` | 插件 UI 操作需要持久化自身配置时 | 保存后不重载当前实例，需自行更新内存状态 |
| `BeginResponse` → `OnResponseStarting` | 每轮回复开始 | 返回 `true` 才参与本轮；参与前重置缓冲状态 |
| `ProcessResponse` → `OnResponseDelta` | 每收到一段正文 | 返回可展示文本，空串表示暂存 |
| `EndResponse` → `OnResponseCompleted` | 本轮正文结束 | 返回暂存文本；之后不会再收到增量 |
| `ShutdownAsync` | 禁用或应用退出 | 停止后台任务、释放文件/定时器/线程；异常只记日志 |

- 初始化耗时过长会拖慢当轮对话；确有耗时工作请放到工具调用内部或后台任务。
- 工具方法不要长时间占用同步阻塞；需要等待的操作使用 `async` + `await`。
- 应用退出时，宿主可能在 UI 线程上同步等待 `ShutdownAsync`；若清理逻辑需要切回 UI 线程（关闭窗口、销毁 WebView 等），先判断当前是否已在 UI 线程并直接执行，不要无条件 `InvokeAsync`，否则会「UI 线程等自己排队的任务」而死锁。

## 7. 配置与日志

插件窗口会为 `configSchema` 声明的字段生成可视化表单；保存时写回 `plugin.json` 的 `config` 段，并立即重新加载插件。

```json
"config": {
  "enabled": true,
  "retry": 3,
  "mode": "fast",
  "models": ["deepseek-chat"]
},
"configSchema": [
  { "key": "enabled", "label": "启用扩展", "type": "boolean" },
  { "key": "retry", "label": "重试次数", "type": "number" },
  { "key": "mode", "label": "模式", "type": "select", "options": ["fast", "safe"] },
  { "key": "models", "label": "适用模型", "type": "list", "description": "每行一个；留空表示全部" }
]
```

| type | 界面控件 | JSON 值 |
| --- | --- | --- |
| `text` | 单行输入框 | 字符串 |
| `password` | 密码输入框（界面掩码显示） | 字符串 |
| `multiline` | 多行输入框 | 字符串 |
| `number` | 单行输入框，保存时校验 | 数字 |
| `boolean` | 勾选框 | 布尔 |
| `select` | 下拉框 | `options` 中的字符串 |
| `list` | 多行输入框 | 字符串数组（每行一项） |

- `key` 必须在 `configSchema` 内唯一，且与 `config` 的属性名**完全一致（大小写敏感）**；`label` 省略时显示 `key`。写成 `Models` 而 `config` 里是 `models` 时，界面读不到当前值，保存还会新增一个插件不会读取的键，因此请逐字对齐。
- `config` 段是默认值；用户保存的配置写到 `~/.souffle/plugin-configs/<id>.json`，与 `plugin.json` 分开，重新构建插件不会丢配置。
- 保存只覆盖用户表单提交的键（未在 `configSchema` 中声明的键原样保留）；清单里的结构更新（新增配置项、调整默认值）仍会生效。
- 插件在 `OnInitializedAsync` 中读取 `Context.Configuration`；保存后宿主自动卸载并按新配置重新加载。

日志会带上插件 id 写入应用日志：

```csharp
context.Logger.LogInformation("初始化完成");
context.Logger.LogWarning("配置缺失，使用默认值");
context.Logger.LogError(exception, "请求失败");
```

## 8. 打包与导入

插件目录结构（zip 内可放在根目录或单层子目录）：

```
hello-kit/
├─ plugin.json
├─ HelloKit.dll
└─ 其它插件私有依赖（如有）
```

- 应用内入口：对话窗口「更多操作」→「插件…」→「导入」，选择 `.zip`。
- 安装位置：`~/.souffle/plugins/<id>`（Windows 为 `C:\Users\<用户名>\.souffle\plugins\<id>`）。
- 导入校验：必须有 `plugin.json` 且字段合法、`assembly` 指向的文件必须存在；解压路径限制在目标目录内。
- 导入成功后默认启用。若同 id 插件正在运行，新程序集在重启应用后生效。
- 随主程序发布的插件放在应用目录的 `plugins/<文件夹>/`，同 id 时内置版本优先。

### 独立构建与发布（以 computer-use 为例）

插件工程不在 `SoufflePet.sln` 中，与宿主分开构建、分开发布：

```powershell
# 本地调试：Debug 构建后自动部署到 SoufflePet/bin/Debug/net10.0/plugins/computer-use/
dotnet build Plugins\SoufflePet.Plugin.ComputerUse

# 不需要自动部署时关闭
dotnet build Plugins\SoufflePet.Plugin.ComputerUse -p:DeployToHost=false

# 发行：生成可导入的插件包
# 产物：Plugins\SoufflePet.Plugin.ComputerUse\artifacts\computer-use-2.0.0.zip
dotnet publish Plugins\SoufflePet.Plugin.ComputerUse -c Release
```

插件包通过「插件…」→「导入」安装到 `~/.souffle/plugins/<id>`；也可以解压到应用目录的 `plugins/<id>/` 作为内置插件随应用分发。宿主发布不再自动构建或打包插件。

## 9. 隔离与限制

宿主为每个插件提供独立的 `AssemblyLoadContext`，并做以下兜底：

- `InitializeAsync` 或 `OnToolsBuilding` 抛异常 → 该插件标记「加载失败」，其它插件与对话不受影响。
- 工具抛异常 → 返回错误文本给模型，插件失败次数 +1，主程序不崩溃。
- 工具超时 → 宿主取消传给插件的 `CancellationToken`，再返回超时文本（默认 30 秒）。
- 工具拦截器异常 → 返回「工具拦截器处理失败」文本，不执行后续拦截器与实际工具。
- 插件 UI 视图非法 → 请求被拒绝并返回 `null`；节点白名单以外的内容不会被渲染。
- 禁用插件 → `ShutdownAsync` → 卸载程序集 → 尽力回收内存。

进程内隔离无法防御以下进程级致命错误，插件必须自行避免：

- 调用 `Environment.Exit` / `Process.GetCurrentProcess().Kill` 等结束进程的操作。
- 栈溢出、访问违例（如错误的 P/Invoke 指针）、`OutOfMemoryException`。
- 阻塞宿主 UI 线程的长时间同步操作。

## 10. 兼容性与命名规则

- 工具名建议使用小写字母、数字与下划线，长度不超过 64 个字符。
- 插件工具与本地工具或其它插件重名时，宿主自动改为 `{插件id}__{工具名}`；仍冲突则追加 `_2`、`_3` 等后缀。
- 插件只能依赖宿主已加载的程序集版本；需要额外私有依赖时，把对应 dll 放进插件目录一起分发（`plugin.json` 的 `assembly` 指向入口 dll）。
- 插件可扩展对话工具、斜杠命令、本轮消息提醒、模型回复后处理、消息平台接入、工具调用拦截器与声明式插件 UI，不需要修改主程序。
