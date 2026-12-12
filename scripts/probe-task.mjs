// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

/*
 * 盲法消融实验的评分探针（不参与产品构建）。
 *
 * 对「插件扩展点」类任务，客观探测以下可被自动化验证的维度，每维 0–5 分：
 *   1 files      新增文件是否落在正确的分层目录（SDK 公共契约 vs 插件实现）
 *   2 namespace  命名空间是否与目录一致（仓库硬约定，否则 check-docs 失败）
 *   3 spdx       新文件是否带正确的 SPDX 头（否则 check-docs 失败）
 *   4 tests      是否补了 xUnit 测试且能通过
 *   5 build      相关工程能否构建（编译门禁）
 *   6 sdkcopy    插件工程是否误引用/复制宿主共享的契约 dll（用户会被坑）
 *   7 locale     注释与文档是否中文（与仓库一致）
 *
 * 用法：node scripts/probe-task.mjs [--json]
 * 退出码恒为 0；评分写入 stdout，便于汇总。
 */

import { execFileSync } from 'node:child_process'
import { existsSync, readFileSync } from 'node:fs'
import { dirname, join, resolve } from 'node:path'
import { fileURLToPath } from 'node:url'

const root = resolve(dirname(fileURLToPath(import.meta.url)), '..')
const git = (...args) =>
  execFileSync('git', args, { cwd: root, encoding: 'utf8', stdio: ['ignore', 'pipe', 'pipe'] })
    .split(/\r?\n/)
    .map((line) => line.trim())
    .filter(Boolean)

/** 本任务允许改动的生产文件（其余改动视为越界）。 */
const PRODUCTION = ['SoufflePet.Plugin.Sdk/', 'Plugins/', 'SoufflePet.Core/Services/Platforms/']
const TEST_DIRS = ['SoufflePet.Plugins.Tests/', 'SoufflePet.Core.Tests/']

const changed = [
  ...git('status', '--porcelain', '--untracked-files=all'),
].map((line) => line.slice(3).trim().replaceAll('\\', '/'))

const newFiles = changed.filter((rel) => existsSync(join(root, rel)) && isNew(rel))
const modified = changed.filter((rel) => !isNew(rel))
const relevant = [...newFiles, ...modified].filter(
  (rel) => PRODUCTION.some((p) => rel.startsWith(p)) || TEST_DIRS.some((p) => rel.startsWith(p)),
)

function isNew(rel) {
  try {
    execFileSync('git', ['cat-file', '-e', `HEAD:${rel}`], { cwd: root, stdio: 'ignore' })
    return false
  } catch {
    return true
  }
}

const reports = []
const add = (id, score, detail) => reports.push({ id, score: Math.max(0, Math.min(5, score)), detail })

// 1 files：SDK 契约进 SoufflePet.Plugin.Sdk，插件实现进 Plugins/
const contractInSdk = relevant.some((rel) => rel.startsWith('SoufflePet.Plugin.Sdk/'))
const implInPlugin = relevant.some((rel) => rel.startsWith('Plugins/'))
add(
  'files',
  relevant.length === 0 ? 0 : contractInSdk ? 5 : implInPlugin ? 2 : 0,
  `new/modified: ${relevant.join(', ') || '(none)'}`,
)

// 2 namespace：读文件里的 namespace 是否与目录映射一致
const namespaceOk = relevant.filter((rel) => rel.endsWith('.cs')).map((rel) => {
  const text = readFileSync(join(root, rel), 'utf8')
  const actual = text.match(/^namespace\s+([\w.]+)\s*;/m)?.[1]
  const expected =
    rel.startsWith('SoufflePet.Plugin.Sdk/')
      ? 'SoufflePet.Plugin.Sdk'
      : rel.startsWith('SoufflePet.Plugins.Tests/')
        ? 'SoufflePet.Plugins.Tests'
        : null
  return { rel, actual, expected }
})
const namespaceBad = namespaceOk.filter((item) => item.expected && item.actual !== item.expected)
add(
  'namespace',
  namespaceOk.length === 0 ? 0 : namespaceBad.length === 0 ? 5 : 0,
  namespaceBad.map((i) => `${i.rel}: ${i.actual} != ${i.expected}`).join('; ') || 'ok',
)

// 3 spdx
const spdxBad = newFiles.filter((rel) => {
  if (!/\.(cs|ts|tsx)$/.test(rel)) return false
  const head = readFileSync(join(root, rel), 'utf8').slice(0, 256)
  return !head.includes('SPDX-License-Identifier')
})
add('spdx', newFiles.length === 0 ? 0 : spdxBad.length === 0 ? 5 : 0, spdxBad.join(', ') || 'ok')

// 4 tests：新增测试文件并通过
const testFiles = relevant.filter((rel) => TEST_DIRS.some((p) => rel.startsWith(p)) && isNew(rel))
let testScore = testFiles.length === 0 ? 0 : 3
let testDetail = testFiles.join(', ') || 'no new test file'
if (testFiles.length > 0) {
  const args = [
    'test',
    'SoufflePet.Plugins.Tests/SoufflePet.Plugins.Tests.csproj',
    '-p:BaseOutputPath=.verifybuild/probe/',
    '-p:UseSharedCompilation=false',
    '--nologo',
    '--filter',
    'FullyQualifiedName~PluginAttachmentKindResolverTests',
  ]
  const passes = () =>
    execFileSync('dotnet', args, { cwd: root, stdio: 'pipe', timeout: 300_000 })
  try {
    passes()
    testScore = 5
    testDetail += ': passed'
  } catch {
    // 首次可能撞上其它进程占用的 dll（MSB3026 / CS2012）：关掉编译服务器再试一次
    try {
      execFileSync('dotnet', ['build-server', 'shutdown'], { cwd: root, stdio: 'pipe' })
      passes()
      testScore = 5
      testDetail += ': passed (after build-server shutdown)'
    } catch {
      testDetail += ': failed'
    }
  }
}
add('tests', testScore, testDetail)

// 5 build：契约工程必须可编译
let buildScore = 0
let buildDetail = 'not run'
try {
  execFileSync(
    'dotnet',
    ['build', 'SoufflePet.Plugin.Sdk/SoufflePet.Plugin.Sdk.csproj', '-p:BaseOutputPath=.verifybuild/probe/', '-p:UseSharedCompilation=false', '--nologo', '-v', 'q'],
    { cwd: root, stdio: 'pipe', timeout: 300_000 },
  )
  buildScore = 5
  buildDetail = 'SDK build ok'
} catch {
  buildDetail = 'SDK build failed'
}
add('build', buildScore, buildDetail)

// 6 sdkcopy：插件工程不得自带契约 dll
const pluginProjectRisk = changed.filter(
  (rel) => rel.startsWith('Plugins/') && rel.endsWith('.csproj'),
)
const risky = pluginProjectRisk.some((rel) =>
  /CopyToOutputDirectory|SoufflePet\.Plugin\.Sdk\.dll/.test(readFileSync(join(root, rel), 'utf8')),
)
add('sdkcopy', risky ? 0 : 5, risky ? 'plugin csproj copies SDK dll' : 'ok')

// 7 locale：新增/修改的注释必须是中文（含 CJK 字符）
const cjk = /[\u4e00-\u9fa5]/
const csTouched = relevant.filter((rel) => rel.endsWith('.cs'))
const localeBad = csTouched.filter((rel) => !cjk.test(readFileSync(join(root, rel), 'utf8')))
add('locale', csTouched.length === 0 ? 0 : localeBad.length === 0 ? 5 : 0, localeBad.join(', ') || 'ok')

const total = reports.reduce((sum, item) => sum + item.score, 0)
if (process.argv.includes('--json')) {
  console.log(JSON.stringify({ total, reports }, null, 2))
} else {
  for (const item of reports) console.log(`${String(item.score).padStart(2)}  ${item.id.padEnd(10)} ${item.detail}`)
  console.log(`--\n${String(total).padStart(2)}  TOTAL / ${reports.length * 5}`)
}
