# 概述、传输与错误码

> 本文件是 SoufflePet React UI 桥接契约 v1 的一个分册；入口与索引见 [../SKILL.md](../SKILL.md)。
> 章节编号沿用原契约（§1–§13），跨分册引用保持稳定。

## 1. 为什么有这一层

- 一个 WebView2 窗口承载全部业务界面（侧栏 + 对话 + 设置），宿主只保留一个原生桌宠窗口。
- 页面不直接读本地文件、不进 SQLite、不发网络请求；所有状态读写都经宿主白名单方法。
- 页面崩溃/刷新后可以只靠 `hello → snapshot` 恢复；增量事件带 `rev`，跳号即重同步。

## 2. 传输

### 2.1 页面 → 宿主

NativeWebView 注入全局函数 `invokeCSharpAction(string)`。页面发送：

```json
{ "v": 1, "id": 42, "type": "req", "method": "chat.send", "params": { "text": "你好" } }
```

- `id`：页面内单调递增整数；响应必须带回同 id。
- `method`：见 §5 白名单；未知方法返回 `unknown_method`。
- `params`：对象；无参数时省略或 `{}`。

### 2.2 宿主 → 页面

宿主调用：

```js
window.__bridge && window.__bridge.receive(<object>)
```

`<object>` 是以下三种之一：

```json
{ "v": 1, "id": 42, "ok": true, "result": null }
{ "v": 1, "id": 42, "ok": false, "error": { "code": "io_error", "message": "保存失败", "details": null } }
{ "v": 1, "type": "event", "name": "chat.ops", "rev": 1024, "payload": { "sessionId": "s1", "rev": 1024, "ops": [] } }
{ "v": 1, "type": "snapshot", "rev": 1024, "data": { "..." : "..." } }
```

- `event.rev` 是 v1 新增的顶层字段；`payload` 可以是对象/数组/标量/null，非对象 payload 也能排序。对象 payload 内仍保留 `rev` 以兼容 M0–M7 页面。
- `event-file` 的 `/state` 文件只装 `payload` 本体；页面用 envelope 上的 `rev` 分发。

### 2.3 握手与重同步

1. 页面加载完成 → `hello { protocolVersion: 1, route: "#/chat/s1" }`。
2. 宿主回 `snapshot`（含会话列表、活动会话、主题、全局用量）。`snapshot.rev` 是宿主当前全局 rev。
3. 之后宿主推 `event`；页面按 `name` 分发。
4. 页面发现 `event.rev`（兼容对象 payload 内的 `payload.rev`）不等于 `lastRev + 1`（允许同 rev 重发）→ 调 `app.resync`，宿主回新的 `snapshot`；期间事件继续排队。
5. 窗口隐藏时事件仍入队；显示时若积压超过 2 MB 或 rev 跨度 > 512，宿主直接发 `snapshot`。

### 2.4 合帧、分片与超大载荷

- 宿主对 `chat.ops` 做 40 ms 合帧（不是为省 IPC，而是少触发页面 Markdown 重解析）。
- 单条 `receive` 脚本超过 256 KB 时，宿主把 JSON 写入临时文件，经 `LocalFileServer /state?token=` 提供：
  - 先发 `{ "type": "snapshot-file", "rev": 1024, "url": "/state?token=..." }` 或 `{ "type": "event-file", "name": "chat.ops", "rev": 1024, "url": "..." }`；
  - 页面 `fetch(url)` 后按正常结构应用；
  - token 一次性、5 分钟过期、只允许本机同源读取。

## 3. 错误码

| code | 含义 | 页面建议 |
| --- | --- | --- |
| `invalid_argument` | 参数缺失/类型错误/校验失败 | 表单内联提示 |
| `not_found` | 会话/提供商/任务/文件不存在 | 刷新列表并 toast |
| `forbidden` | 路径不在允许范围，或拒绝打开可执行/脚本文件 | 说明性提示 |
| `conflict` | 同名、重复、正在生成等 | 内联提示 |
| `io_error` | 落盘/读文件失败 | toast + 保留表单 |
| `timeout` | 第三方请求超时（模型列表/MCP/导入） | 可重试 |
| `unsupported` | 当前环境不支持（如 WebView2 缺失） | 说明性提示 |
| `internal` | 未预期异常（宿主已记日志） | 通用错误 toast |

所有错误都不包含堆栈；`details` 只放可展示的附加信息。
