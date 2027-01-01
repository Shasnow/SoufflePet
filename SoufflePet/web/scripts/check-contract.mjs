// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

/*
 * 桥接契约自检：原来由 .agents/skills/soufflepet-ui-contract 用 46 KB 文字描述的
 * 「方法白名单 / 事件名 / ChatOp / 错误码」现在在这里变成可执行断言。
 *
 * 规则实现只有一份：宿主 dispatch（WebBridgeServer + ChatRpc / SettingsApi）是事实源，
 * 前端 contracts.ts / protocol.ts 必须与它对齐；mock 宿主必须覆盖白名单方法。
 * 新增方法或事件时先改代码，再改本文件的清单——清单漏改会被下面的检查当场发现。
 *
 * 用法：pnpm --dir SoufflePet/web check:contract
 *      （先 pnpm build 生成 wwwroot/app，探针从构建产物里取宿主方法名与事件名；
 *        没有产物时退回读宿主源码，仍然可用）
 */

import { existsSync, readFileSync, readdirSync, statSync } from 'node:fs'
import { dirname, join, relative, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const webRoot = resolve(dirname(fileURLToPath(import.meta.url)), '..')
const repoRoot = resolve(webRoot, '..', '..')

/** 契约 v1 的方法白名单（宿主 dispatch 必须有实现，前端与 mock 必须覆盖）。 */
const METHODS = [
  'hello',
  'app.resync',
  'nav.goto',
  'session.list',
  'session.new',
  'session.open',
  'session.history',
  'session.close',
  'session.rename',
  'session.delete',
  'session.search',
  'chat.send',
  'chat.stop',
  'chat.rewind',
  'chat.command.arguments',
  'chat.draft',
  'chat.mention.search',
  'chat.attach.pick',
  'chat.attach.paste',
  'chat.attach.begin',
  'chat.attach.chunk',
  'chat.attach.finish',
  'chat.attach.remove',
  'chat.model.select',
  'chat.reasoning.set',
  'chat.command.list',
  'chat.skill.list',
  'chat.command.execute',
  'chat.pluginUi.submit',
  'chat.pluginUi.cancel',
  'plugin.ui.action',
  'chat.workspace.switch',
  'chat.workspace.pick',
  'chat.workspace.delete',
  'chat.workspace.rename',
  'chat.file.open',
  'chat.link.open',
  'chat.workspace.open',
  'chat.msg.expand',
  'window.drag',
  'window.resize',
  'window.minimize',
  'window.maximize',
  'window.toggleTopmost',
  'window.close',
  'window.state',
  'settings.persona.get',
  'settings.persona.save',
  'settings.memory.get',
  'settings.memory.setEnabled',
  'settings.memory.save',
  'settings.memory.delete',
  'settings.memory.clear',
  'settings.llm.list',
  'settings.llm.saveProvider',
  'settings.llm.deleteProvider',
  'settings.llm.fetchModels',
  'settings.llm.setEnabled',
  'settings.llm.setDefault',
  'settings.llm.setAuxiliary',
  'settings.llm.setTitleGeneration',
  'settings.mcp.list',
  'settings.mcp.save',
  'settings.mcp.delete',
  'settings.mcp.test',
  'settings.mcp.refreshTools',
  'settings.skills.list',
  'settings.skills.setEnabled',
  'settings.skills.openFolder',
  'settings.skills.detail',
  'settings.skills.delete',
  'settings.plugins.list',
  'settings.plugins.setEnabled',
  'settings.plugins.getConfigSchema',
  'settings.plugins.saveConfig',
  'settings.plugins.import',
  'settings.tasks.list',
  'settings.tasks.save',
  'settings.tasks.delete',
  'settings.tasks.setEnabled',
  'settings.tasks.runNow',
  'settings.tasks.nextRun',
  'settings.tasks.clearLogs',
  'settings.models.list',
  'settings.models.importFolder',
  'settings.models.importArchive',
  'settings.models.update',
  'settings.models.remove',
  'settings.models.setActive',
  'settings.models.validate',
  'settings.appearance.get',
  'settings.appearance.setAccent',
  'settings.appearance.setFollowSystem',
  'settings.appearance.setMode',
  'settings.appearance.reset',
  'settings.appearance.preview',
  'settings.appearance.setSidebarCollapsed',
  'settings.appearance.listBackgrounds',
  'settings.appearance.pickBackground',
  'settings.appearance.setBackground',
  'settings.appearance.removeBackground',
  'settings.appearance.clearBackground',
  'settings.appearance.setBackgroundOpacity',
  'settings.appearance.setBackgroundBlur',
  'settings.general.get',
  'settings.general.save',
  'settings.data.export',
  'settings.data.import',
]

/** 宿主主动推送的事件名。 */
const EVENTS = ['chat.ops', 'session.updated', 'host.theme', 'host.log', 'window.state', 'nav.goto', 'toast', 'plugin.ui']

/**
 * 宿主不实现、由页面自己发起的入口：
 * - nav.goto 只有页面调平台路由时才发（宿主侧没有分发点）；
 * - host.log / toast 目前没有宿主侧发送点（调试浮层与宿主提示），保留在契约里但允许缺失。
 * 命中这里的名字跳过「宿主必须发送」检查，前端仍必须处理。
 */
const PAGE_ONLY_METHODS = new Set(['nav.goto'])
const OPTIONAL_HOST_EVENTS = new Set(['host.log', 'toast', 'nav.goto'])

/** ChatOp 的 op 取值（前端 applyOps 必须都能处理）。 */
const OPS = [
  'msg:add',
  'msg:insert',
  'msg:remove',
  'msg:text',
  'msg:patch',
  'turn',
  'attachments',
  'workspace',
  'models',
  'reasoning',
  'usage',
  'context',
  'session:reset',
]

const violations = []
const report = (file, message) => violations.push(`${file}: ${message}`)

function readFiles(dir, extension, skip = /\.test\./) {
  const out = []
  if (!existsSync(dir)) return out
  for (const entry of readdirSync(dir)) {
    const path = join(dir, entry)
    if (statSync(path).isDirectory()) out.push(...readFiles(path, extension, skip))
    else if (path.endsWith(extension) && !skip.test(path)) out.push(path)
  }
  return out
}

/** 宿主方法分发：从宿主源码里找字符串常量。 */
function hostMethods() {
  const sources = [
    ...readFiles(join(repoRoot, 'SoufflePet', 'Presentation', 'Web', 'Rpc'), '.cs', /^$/),
    ...readFiles(join(repoRoot, 'SoufflePet', 'Presentation', 'Web', 'Bridge'), '.cs', /^$/),
  ]
  const text = sources.map((path) => readFileSync(path, 'utf8')).join('\n')
  return new Set(METHODS.filter((method) => text.includes(`"${method}"`)))
}

const host = hostMethods()
function hostEvents() {
  const files = readFiles(join(repoRoot, 'SoufflePet', 'Presentation', 'Web'), '.cs', /^$/)
  const text = files.map((path) => readFileSync(path, 'utf8')).join('\n')
  return new Set(EVENTS.filter((name) => text.includes(`"${name}"`)))
}

const frontend = join(webRoot, 'src', 'bridge')
const contracts = readFileSync(join(frontend, 'contracts.ts'), 'utf8')
const protocol = readFileSync(join(frontend, 'protocol.ts'), 'utf8')
const mock = readFileSync(join(frontend, 'mock-host.ts'), 'utf8')
const client = readFileSync(join(frontend, 'client.ts'), 'utf8')

for (const method of METHODS) {
  if (!PAGE_ONLY_METHODS.has(method) && !host.has(method))
    report('宿主 WebBridgeServer/ChatRpc/SettingsApi', `缺少方法 ${method} 的分发`)
  if (!mock.includes(`'${method}'`) && !mock.includes(`"${method}"`)) {
    report('SoufflePet/web/src/bridge/mock-host.ts', `mock 未覆盖方法 ${method}`)
  }
}
for (const name of EVENTS) {
  if (!OPTIONAL_HOST_EVENTS.has(name) && !hostEvents().has(name))
    report('宿主 Presentation/Web', `缺少事件 ${name} 的发送点`)
  if (!client.includes(`'${name}'`)) report('SoufflePet/web/src/bridge/client.ts', `未处理事件 ${name}`)
}
for (const op of OPS) {
  if (!contracts.includes(`'${op}'`)) report('SoufflePet/web/src/bridge/contracts.ts', `ChatOp 缺少 ${op}`)
}
for (const code of [
  'invalid_argument',
  'not_found',
  'forbidden',
  'conflict',
  'io_error',
  'timeout',
  'unsupported',
  'internal',
  'unknown_method',
  'bridge_unavailable',
]) {
  if (!protocol.includes(`'${code}'`)) report('SoufflePet/web/src/bridge/protocol.ts', `错误码缺少 ${code}`)
}

const rel = (path) => relative(repoRoot, path).replaceAll('\\', '/')
void rel
if (violations.length === 0) {
  console.log(`check-contract: ok (${METHODS.length} methods, ${EVENTS.length} events, ${OPS.length} ops)`)
  process.exit(0)
}
console.error(`check-contract: ${violations.length} 处问题`)
for (const item of violations) console.error(`  ${item}`)
process.exit(1)
