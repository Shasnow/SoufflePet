// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

/*
 * 样式结构检查（与 check-colors.mjs 同一套手写风格，不引第三方依赖）。
 *
 * 规则：
 * 1. 每个 .css 必须有 SPDX 头。
 * 2. 分层固定：reset.css → @layer base；components/**.css → @layer components；
 *    animations.css 例外（关键帧与 reduced-motion 需要压过一切，不进层）。
 * 3. 同一 (at-rule 上下文, 单个选择器) 只允许出现一次。
 *    容器查询里的覆盖是不同上下文，合法；逗号列表里的分组基础样式也合法（另有单独覆盖）。
 *    这里专门拦「文件末尾再写一遍同名规则」。
 * 4. !important 只允许出现在 animations.css（reduced-motion 覆盖）。
 * 5. 单个文件超过 800 行即报错（tokens/reset/base/animations 豁免），防止再长回单文件 4000 行。
 *
 * 用法：pnpm --dir SoufflePet/web check:css
 */

import { readFileSync, readdirSync, statSync } from 'node:fs'
import { extname, join, relative } from 'node:path'
import { fileURLToPath } from 'node:url'

const root = fileURLToPath(new URL('..', import.meta.url))
const styleRoot = join(root, 'src', 'styles')
const MAX_LINES = 800
const LINE_LIMIT_EXEMPT = new Set(['base.css', 'tokens.css', 'reset.css', 'animations.css'])

const files = []
;(function walk(dir) {
  for (const entry of readdirSync(dir)) {
    const path = join(dir, entry)
    if (statSync(path).isDirectory()) walk(path)
    else if (extname(path) === '.css') files.push(path)
  }
})(styleRoot)

const violations = []
const report = (file, line, message) => {
  violations.push({ file: relative(root, file).replaceAll('\\', '/'), line, message })
}

/**
 * 极简解析：只关心选择器、行号与 at-rule 上下文。
 * 上下文用于区分「同一选择器在不同断点里的覆盖」。
 */
function parse(src, file) {
  const rules = []
  const ctxStack = []
  const blockStack = [] // 'at' | 'layer' | 'rule'
  let buffer = ''
  let line = 1
  let bufferLine = 1

  for (let i = 0; i < src.length; i++) {
    if (src[i] === '/' && src[i + 1] === '*') {
      const end = src.indexOf('*/', i + 2)
      if (end === -1) {
        report(file, line, '注释没有闭合')
        return rules
      }
      for (let k = i; k < end; k++) if (src[k] === '\n') line++
      i = end + 1
      // 注释后面紧跟的选择器起始行就是当前行
      if (!buffer.trim()) { buffer = ''; bufferLine = line }
      continue
    }

    const ch = src[i]
    if (ch === '\n') {
      line++
      if (!buffer.trim()) { buffer = ''; bufferLine = line }
      continue
    }
    if (ch === '}') {
      const kind = blockStack.pop()
      if (kind === 'at') ctxStack.pop()
      buffer = ''
      bufferLine = line
      continue
    }
    if (ch === '{') {
      const head = buffer.trim().replace(/\s+/g, ' ')
      const headLine = bufferLine
      buffer = ''
      bufferLine = line
      if (head.startsWith('@')) {
        if (head.startsWith('@layer')) blockStack.push('layer')
        else { blockStack.push('at'); ctxStack.push(head) }
        continue
      }
      rules.push({ ctx: [...ctxStack], selector: head, line: headLine })
      blockStack.push('rule')
      continue
    }
    if (!buffer.trim() && ch.trim()) bufferLine = line
    buffer += ch
  }
  return rules
}

const splitSelectors = (selector) =>
  selector
    .split(',')
    .map((s) => s.trim().replace(/\s+/g, ' '))
    .filter(Boolean)

const seen = new Map()

for (const file of files) {
  const name = relative(styleRoot, file).replaceAll('\\', '/')
  const src = readFileSync(file, 'utf8')
  const lines = src.split('\n').length

  if (!src.startsWith('/* SPDX-License-Identifier:')) report(file, 1, '缺少 SPDX 头')
  if (lines > MAX_LINES && !LINE_LIMIT_EXEMPT.has(name)) {
    report(file, MAX_LINES + 1, `文件 ${lines} 行，超过 ${MAX_LINES} 行上限；按域拆到 components/ 下`)
  }

  if (name === 'reset.css') {
    if (!src.includes('@layer base {')) report(file, 1, 'reset.css 必须包在 @layer base 中')
  } else if (name.startsWith('components/') && name !== 'components/animations.css') {
    if (!src.includes('@layer components {')) report(file, 1, '模块样式必须包在 @layer components 中')
  }

  for (const rule of parse(src, file)) {
    const selectors = splitSelectors(rule.selector)
    const grouped = selectors.length > 1
    for (const selector of selectors) {
      const key = `${rule.ctx.join(' >> ')}|${selector}`
      const previous = seen.get(key)
      if (previous) {
        // 逗号分组的基础规则与单独覆盖并存是正常写法，只在两条都是单选择器规则时报错
        if (!previous.grouped && !grouped) {
          report(file, rule.line, `选择器重复：${selector}（已在 ${previous.file}:${previous.line} 出现）`)
        }
        continue
      }
      seen.set(key, { file: name, line: rule.line, grouped })
    }
  }

  if (name !== 'components/animations.css') {
    src.split('\n').forEach((text, index) => {
      if (text.includes('!important')) {
        report(file, index + 1, '!important 只允许出现在 animations.css 的 reduced-motion 块里')
      }
    })
  }
}

if (violations.length === 0) {
  console.log('check-css: ok')
  process.exit(0)
}

console.error(`check-css: ${violations.length} 处问题`)
for (const v of violations) console.error(`  ${v.file}:${v.line}  ${v.message}`)
process.exit(1)
