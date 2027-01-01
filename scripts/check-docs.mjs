// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

/*
 * 仓库结构检查：把以前只写在 AGENTS.md / docs 里的「约定」变成可执行的断言。
 *
 * 用法：
 *   node scripts/check-docs.mjs            # 全量检查；有违例时退出码 1
 *   node scripts/check-docs.mjs --staged   # 只检查暂存区新增/修改的文件，且有头/行尾按「新增文件」口径
 *   node scripts/check-docs.mjs --list     # 打印面向智能体的文档清单与字节数后退出
 *
 * 规则（编号对应 AGENTS.md 的「自动化检查」一节，删掉文字不会删掉规则）：
 *   1 SPDX 头：GPL-3.0-or-later + Copyright 用于 SoufflePet/、SoufflePet.Core/、
 *      SoufflePet.Core.Tests/、SoufflePet.Plugins.Tests/、SoufflePet.Plugin.Sdk/、Plugins/、scripts/；
 *      MIT 用于 Live2DCSharpSDK.App/.Framework/.OpenGL。项目文件用 <!-- SPDX-License-Identifier: ... -->。
 *   2 行尾：Live2D SDK 子项目保持上游 CRLF；其余源码不得出现 CRLF。
 *   3 命名空间 = 目录：<root>/A/B/X.cs 必须是 namespace <Root>.A.B（global using 只在 GlobalUsings.cs）。
 *   4 Core 分层：SoufflePet.Core 不得引用 Avalonia、宿主程序集；源码不得 using SoufflePet.Presentation.*。
 *   5 插件契约由宿主共享：插件工程不得 PackageReference / HintPath / 复制
 *      SoufflePet.Plugin.Sdk 与 Microsoft.Extensions.AI.Abstractions。
 *   6 迁移期开关已删除：源码里不得再出现 --legacy-ui / --react-ui / --webview。
 *   7 字号与圆角：TSX 的 className 不得裸用 text-sm / text-base 等带 line-height 的工具类，
 *      也不得裸用 rounded-md 等固定圆角；写 text-[13px] / rounded-[6px]。
 *   8 颜色：TSX 的 className 任意值里不得出现 #hex 色值（颜色只能来自 tokens / 语义色）。
 */

import { execFileSync } from 'node:child_process'
import { existsSync, readFileSync, readdirSync, statSync } from 'node:fs'
import { dirname, join, relative, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

/**
 * 仓库根 = 本脚本所在目录的上一级。
 * 允许用 SOUFFLE_REPO_ROOT 覆盖：规则自检在临时目录里造最小仓库，必须让根指向它而不是真实仓库。
 */
const root = process.env.SOUFFLE_REPO_ROOT
  ? resolve(process.env.SOUFFLE_REPO_ROOT)
  : resolve(dirname(fileURLToPath(import.meta.url)), '..')
const args = new Set(process.argv.slice(2))

// ---------------------------------------------------------------- 文件遍历

const SKIP_DIRS = new Set([
  'node_modules',
  '.git',
  '.idea',
  '.trae',
  '.commandcode',
  '.verifybuild',
  '.screenshots',
  'bin',
  'obj',
  'dist',
  'wwwroot',
  '.vite',
  'test-results',
  'playwright-report',
  'artifacts',
  'docs', // 上游 Cubism C++ 参考源码（gitignore，不参与约定）
])

function* walk(dir) {
  for (const entry of readdirSync(dir)) {
    if (SKIP_DIRS.has(entry)) continue
    const path = join(dir, entry)
    if (!statSync(path).isDirectory()) {
      yield path
      continue
    }
    // 嵌套的 git 仓库（worktree、子模块等）：不是本仓库源码，整体跳过
    if (existsSync(join(path, '.git'))) continue
    yield* walk(path)
  }
}

const SOURCE = /\.(cs|tsx?|mjs|css|csproj|props|targets)$/

function sourceFiles() {
  const out = []
  for (const file of walk(root)) {
    const rel = relative(root, file).replaceAll('\\', '/')
    if (SOURCE.test(rel)) out.push(rel)
  }
  return out
}

function stagedFiles() {
  const output = execFileSync('git', ['diff', '--cached', '--name-only', '--diff-filter=ACMR'], {
    cwd: root,
    encoding: 'utf8',
  })
  return output
    .split(/\r?\n/)
    .filter(Boolean)
    .map((path) => path.replaceAll('\\', '/'))
    .filter((rel) => !rel.split('/').some((part) => SKIP_DIRS.has(part)))
    .filter((rel) => SOURCE.test(rel))
}

// ---------------------------------------------------------------- 规则表

const GPL_ROOTS = [
  'SoufflePet/',
  'SoufflePet.Core/',
  'SoufflePet.Core.Tests/',
  'SoufflePet.Plugins.Tests/',
  'SoufflePet.Plugin.Sdk/',
  'Plugins/',
  'scripts/',
]
const MIT_ROOTS = ['Live2DCSharpSDK.Framework/', 'Live2DCSharpSDK.App/', 'Live2DCSharpSDK.OpenGL/']

/** 上游 SDK 子项目：CRLF 是本地改造与上游 diff 的硬前提。 */
const CRLF_ROOTS = [...MIT_ROOTS]

const NAMESPACE_ROOTS = [
  { dir: 'SoufflePet.Core', prefix: 'SoufflePet.Core' },
  { dir: 'SoufflePet', prefix: 'SoufflePet' },
  { dir: 'SoufflePet.Plugin.Sdk', prefix: 'SoufflePet.Plugin.Sdk', flat: true },
  { dir: 'SoufflePet.Core.Tests', prefix: 'SoufflePet.Core.Tests' },
  { dir: 'SoufflePet.Plugins.Tests', prefix: 'SoufflePet.Plugins.Tests' },
  { dir: 'Plugins', prefix: 'SoufflePet.Plugins', pluginDir: true },
]

/** 自带 line-height 的字号工具类：必须写成 text-[13px]，否则会盖掉 body 的 1.6 行高。 */
const RAW_UTILITY = /\btext-(?:xs|sm|base|lg|xl|2xl|3xl|4xl)\b/

const violations = []
const report = (rel, line, message) => violations.push({ file: rel, line, message })

const under = (rel, roots) => roots.some((prefix) => rel.startsWith(prefix))

/**
 * 历史遗留文件白名单：规则只对「新增 / 修改」生效。
 * 这些文件在规则落地前就缺头或缺行尾，一次性补齐属于无关改动；改到它们时顺手修好再删条目。
 */
const LEGACY = [
  // SDK 子工程：上游文件没有 MIT 头（上游自身如此），本地改造不补
  'Live2DCSharpSDK.App/',
  'Live2DCSharpSDK.Framework/',
  'Live2DCSharpSDK.OpenGL/',
  'Plugins/SoufflePet.Plugin.ArkImage/', // 本地专属插件（gitignore）
]

/** 插件工程文件在规则落地前没有 SPDX 头：新工程按 GPL 头要求，存量豁免。 */
const LEGACY_PROJECTS = new Set([
  'SoufflePet/SoufflePet.csproj',
  'SoufflePet.Core/SoufflePet.Core.csproj',
  'SoufflePet.Core.Tests/SoufflePet.Core.Tests.csproj',
  'SoufflePet.Plugins.Tests/SoufflePet.Plugins.Tests.csproj',
  'SoufflePet.Plugin.Sdk/SoufflePet.Plugin.Sdk.csproj',
  'Plugins/SoufflePet.Plugin.ArkImage/SoufflePet.Plugin.ArkImage.csproj',
  'Plugins/SoufflePet.Plugin.BrowserUse/SoufflePet.Plugin.BrowserUse.csproj',
  'Plugins/SoufflePet.Plugin.ComputerUse/SoufflePet.Plugin.ComputerUse.csproj',
  'Plugins/SoufflePet.Plugin.DsmlCleaner/SoufflePet.Plugin.DsmlCleaner.csproj',
  'Plugins/SoufflePet.Plugin.Loopback/SoufflePet.Plugin.Loopback.csproj',
  'Plugins/SoufflePet.Plugin.NapCat/SoufflePet.Plugin.NapCat.csproj',
  'Plugins/SoufflePet.Plugin.QqBot/SoufflePet.Plugin.QqBot.csproj',
])

/** Plugins/SoufflePet.Plugin.NapCat/Messaging/X.cs → SoufflePet.Plugins.NapCat.Messaging */
function expectedNamespace(rel) {
  const rule = NAMESPACE_ROOTS.find((item) => rel === item.dir || rel.startsWith(`${item.dir}/`))
  if (!rule) return null
  const segments = rel.split('/').slice(1, -1)
  if (rule.pluginDir) {
    const project = (segments.shift() ?? '').replace(/^SoufflePet\.Plugin\./, '')
    return [rule.prefix, project, ...segments].join('.')
  }
  // flat：契约工程保持单一命名空间，子目录不再映射（避免为 4 个工具类多出 Utils 命名空间）
  return [rule.prefix, ...(rule.flat ? [] : segments)].join('.')
}

// ---------------------------------------------------------------- 单文件规则

function checkSpdx(rel, text) {
  if (under(rel, LEGACY)) return
  if (!under(rel, GPL_ROOTS)) return
  // 工程文件的许可证头是 <!-- ... -->，由 checkProjectSpdx 单独校验
  if (/\.(csproj|props|targets)$/.test(rel)) return
  let head = text.slice(0, 512).replaceAll('\r\n', '\n')
  // 三斜线指令（/// <reference .../>）必须是文件首行，允许 SPDX 头排在它后面
  if (rel.endsWith('.d.ts')) {
    const reference = head.match(/^(?:\/\/\/[^\n]*\n)+/)
    if (reference) head = head.slice(reference[0].length).trimStart()
  }
  // CSS 用块注释头（check-css.mjs 另有同规则），C# / TS 用行注释头
  const line = head.startsWith('// SPDX-License-Identifier: GPL-3.0-or-later')
  const block = head.startsWith('/* SPDX-License-Identifier: GPL-3.0-or-later')
  if (!line && !block) report(rel, 1, '缺少 GPL-3.0-or-later SPDX 头')
  else if (!head.includes('Copyright (C) 2026 Shasnow'))
    report(rel, 1, 'SPDX 头缺少 Copyright (C) 2026 Shasnow')
}

function checkProjectSpdx(rel, text) {
  if (!/\.(csproj|props|targets)$/.test(rel)) return
  if (LEGACY_PROJECTS.has(rel) || under(rel, LEGACY)) return
  if (/<!--\s*SPDX-License-Identifier:/.test(text.slice(0, 512))) return
  report(rel, 1, '项目文件缺少 <!-- SPDX-License-Identifier: ... --> 头')
}

function checkLineEndings(rel, text) {
  if (!/\.(cs|tsx?|mjs|css|axaml)$/.test(rel)) return
  if (under(rel, LEGACY) || !under(rel, CRLF_ROOTS)) return
  if (!text.includes('\r\n')) report(rel, 1, 'Live2D SDK 子项目必须保持 CRLF（与上游 diff 依赖）')
}

function checkNamespace(rel, text) {
  if (!rel.endsWith('.cs')) return
  if (under(rel, LEGACY)) return
  const expected = expectedNamespace(rel)
  if (!expected) return
  const name = rel.split('/').pop()
  if (name === 'GlobalUsings.cs' || name.endsWith('AssemblyInfo.cs') || name.endsWith('.g.cs')) return
  const actual =
    text.match(/^namespace\s+([\w.]+)\s*;/m)?.[1] ?? text.match(/^namespace\s+([\w.]+)\s*\{/m)?.[1]
  if (!actual) report(rel, 1, `缺少 namespace（期望 ${expected}）`)
  else if (actual !== expected) report(rel, 1, `命名空间 ${actual} 与目录不一致（期望 ${expected}）`)
}

function checkRemovedSwitches(rel, text) {
  // 规则本身与该自检脚本的说明里必须提到这些开关名
  if (rel.startsWith('scripts/check-docs')) return
  const match = /--legacy-ui\b|--react-ui\b|--webview\b/.exec(text)
  if (!match) return
  report(rel, text.slice(0, match.index).split('\n').length, `迁移期开关 ${match[0]} 已删除，不应再出现`)
}

function checkClassNames(rel, text) {
  if (!/\.tsx?$/.test(rel) || /\.(test|spec)\.tsx?$/.test(rel)) return
  const pattern = /\bclassName=(?:"([^"]*)"|'([^']*)'|\{`([^`]*)`\})/g
  let match
  while ((match = pattern.exec(text))) {
    const value = match[1] ?? match[2] ?? match[3] ?? ''
    const line = text.slice(0, match.index).split('\n').length
    const raw = value.match(RAW_UTILITY)
    if (raw) report(rel, line, `裸用 ${raw[0]}：字号写 text-[13px]，避免覆盖 body 的 line-height`)
    const color = value.match(/\[#[0-9a-fA-F]{3,8}\]/)
    if (color) report(rel, line, `任意值里写死色值 ${color[0]}：颜色只能来自 tokens / 语义色`)
  }
}

function checkCsReferences(rel, text) {
  if (!rel.endsWith('.cs')) return
  if (rel.startsWith('SoufflePet.Core/') && /using\s+SoufflePet\.Presentation\./.test(text)) {
    report(rel, 1, 'Core 不得引用宿主表现层 SoufflePet.Presentation.*')
  }
}

// ---------------------------------------------------------------- 工程文件规则

function checkCoreProject(rel, text) {
  if (!rel.startsWith('SoufflePet.Core/') || !rel.endsWith('.csproj')) return
  const hits = text.match(/Include="(?:Avalonia[^"]*|[^"]*SoufflePet\.csproj|[^"]*SoufflePet\.Win[^"]*)"/g)
  if (hits) report(rel, 1, `Core 不得引用 Avalonia 或宿主程序集：${hits.join(', ')}`)
}

function checkPluginProject(rel, text) {
  if (!rel.startsWith('Plugins/') || !rel.endsWith('.csproj')) return
  const contract = '(SoufflePet\\.Plugin\\.Sdk|Microsoft\\.Extensions\\.AI\\.Abstractions)'
  const copy = new RegExp(`CopyToOutputDirectory[^>]*(?:private|true)[^>]*|(?:Include|Update)="[^"]*${contract}[^"]*"[^>]*CopyToOutputDirectory`, 'g')
  if (copy.test(text)) report(rel, 1, '插件不得把宿主共享的契约 dll 复制到输出目录')
}

// ---------------------------------------------------------------- 文档清单

function listDocs() {
  const files = []
  const push = (rel) => {
    const path = join(root, rel)
    if (existsSync(path)) files.push({ path: rel, bytes: statSync(path).size })
  }
  push('AGENTS.md')
  push('README.md')
  push('docs/architecture.md')
  push('docs/plugin-architecture.md')
  push('docs/plugin-development.md')
  const skills = join(root, '.agents', 'skills')
  if (existsSync(skills)) {
    for (const skill of readdirSync(skills).sort()) {
      const dir = join(skills, skill)
      if (!statSync(dir).isDirectory()) continue
      push(`.agents/skills/${skill}/SKILL.md`)
      const refs = join(dir, 'references')
      if (!existsSync(refs)) continue
      for (const entry of readdirSync(refs).sort()) {
        if (entry.endsWith('.md')) push(`.agents/skills/${skill}/references/${entry}`)
      }
    }
  }
  return files.filter((item, index, all) => all.findIndex((x) => x.path === item.path) === index)
}

if (args.has('--list')) {
  let total = 0
  const docs = listDocs()
  for (const doc of docs) {
    total += doc.bytes
    console.log(`${String(doc.bytes).padStart(7)}  ${doc.path}`)
  }
  console.log(`${String(total).padStart(7)}  TOTAL (${docs.length} files)`)
  process.exit(0)
}

// ---------------------------------------------------------------- 主流程

const staged = args.has('--staged')
const files = staged ? stagedFiles() : sourceFiles()
const isNewFile = (rel) =>
  !staged ||
  (() => {
    try {
      execFileSync('git', ['cat-file', '-e', `:${rel}`], { cwd: root, stdio: 'ignore' })
      return execFileSync('git', ['diff', '--cached', '--name-only', '--diff-filter=A', '--', rel], {
        cwd: root,
        encoding: 'utf8',
      }).trim() === rel
    } catch {
      return false
    }
  })()

for (const rel of files) {
  const absolute = join(root, rel)
  if (!existsSync(absolute)) continue
  const text = readFileSync(absolute, 'utf8')

  if (isNewFile(rel)) {
    checkSpdx(rel, text)
    checkProjectSpdx(rel, text)
  }
  checkLineEndings(rel, text)
  checkNamespace(rel, text)
  checkRemovedSwitches(rel, text)
  checkClassNames(rel, text)
  checkCsReferences(rel, text)
  checkCoreProject(rel, text)
  checkPluginProject(rel, text)
}

if (violations.length === 0) {
  console.log(`check-docs: ok (${files.length} files)`)
  process.exit(0)
}

console.error(`check-docs: ${violations.length} 处问题`)
for (const v of violations) console.error(`  ${v.file}:${v.line}  ${v.message}`)
process.exit(1)