// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

/*
 * 五档宽度截图验收（mock 宿主，无需 .NET 进程）。
 * 用法：pnpm --dir SoufflePet/web screenshots
 * 输出：仓库根 .verifybuild/ui/<场景>-<宽度>.png
 */

import { mkdir } from 'node:fs/promises'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'
import { chromium } from 'playwright'

const here = dirname(fileURLToPath(import.meta.url))
const root = join(here, '..', '..', '..')
// 基线对比时把当前产物写到别的目录，避免覆盖原始代码那一轮的截图
const outDir = process.env.SOULLE_UI_OUT ?? join(root, '.verifybuild', 'ui')
const base = process.env.SOULLE_UI_URL ?? 'http://127.0.0.1:5173/app/'

const viewports = [
  { width: 1416, height: 900, label: '1416' },
  { width: 1024, height: 900, label: '1024' },
  { width: 800, height: 900, label: '800' },
  { width: 652, height: 1002, label: '652' },
  { width: 420, height: 800, label: '420' },
]

const scenarios = [
  { name: 'welcome', query: '?mock=1&scenario=empty', hash: '#/chat/s-welcome' },
  { name: 'rich', query: '?mock=1&scenario=rich', hash: '#/chat/s-rich' },
  { name: 'rich-top', query: '?mock=1&scenario=rich', hash: '#/chat/s-rich', scrollTop: true },
  { name: 'ask', query: '?mock=1&scenario=ask', hash: '#/chat/s-rich' },
  { name: 'settings', query: '?mock=1', hash: '#/settings/appearance' },
  { name: 'light', query: '?mock=1&scenario=rich&mode=light&modePreference=light', hash: '#/chat/s-rich' },
  {
    name: 'light-settings',
    query: '?mock=1&mode=light&modePreference=light',
    hash: '#/settings/appearance',
  },
  // 设置子页与独立页：样式迁移时逐页比对，避免只覆盖外观页
  { name: 'persona', query: '?mock=1', hash: '#/settings/personalization/persona' },
  { name: 'memory', query: '?mock=1', hash: '#/settings/personalization/memory' },
  { name: 'llm', query: '?mock=1', hash: '#/settings/llm' },
  { name: 'models', query: '?mock=1', hash: '#/settings/models' },
  { name: 'plugins', query: '?mock=1', hash: '#/extensions/plugins' },
  { name: 'mcp', query: '?mock=1', hash: '#/extensions/mcp' },
  { name: 'tasks', query: '?mock=1', hash: '#/tasks' },
  { name: 'tasks-history', query: '?mock=1', hash: '#/tasks/history' },
  // 输入联想浮层：/ 命令面板、@ 引用面板、命令参数预览。靠 type 键入触发，
  // 面板是绝对定位的浮层，只有真的敲出触发字符才会渲染。
  { name: 'slash', query: '?mock=1&scenario=rich', hash: '#/chat/s-rich', type: '/' },
  { name: 'slash-args', query: '?mock=1&scenario=rich', hash: '#/chat/s-rich', type: '/model ' },
  { name: 'mention', query: '?mock=1&scenario=rich', hash: '#/chat/s-rich', type: '@' },
]

await mkdir(outDir, { recursive: true })

const browser = await chromium.launch({ headless: true })
const errors = []

for (const scenario of scenarios) {
  for (const viewport of viewports) {
    const context = await browser.newContext({
      viewport: { width: viewport.width, height: viewport.height },
      deviceScaleFactor: 1,
      locale: 'zh-CN',
    })
    const page = await context.newPage()
    // 固定时钟：mock 数据与「几分钟前」这类相对时间都取自 Date，否则每次截图的时间文案都会变
    await page.clock.setFixedTime(new Date('2026-11-06T09:00:00+08:00'))
    page.on('pageerror', (error) => errors.push(`${scenario.name}-${viewport.label}: ${error.message}`))
    page.on('console', (message) => {
      if (message.type() === 'error') errors.push(`${scenario.name}-${viewport.label}: ${message.text()}`)
    })

    const url = `${base}${scenario.query}${scenario.hash}`
    await page.goto(url, { waitUntil: 'networkidle' })
    await page.waitForSelector('.app-shell', { timeout: 15_000 })
    await page.evaluate(() => document.fonts.ready)
    await page.waitForTimeout(700)
    // 场景需要键入时：点中输入框再逐字输入，等联想面板的 120ms 防抖与一次 RPC 回来
    if (scenario.type) {
      await page.locator('textarea[aria-label="输入消息"]').first().click()
      await page.keyboard.type(scenario.type)
      await page.waitForTimeout(500)
    }
    if (scenario.scrollTop) {
      await page.evaluate(() => {
        const list = document.querySelector('.message-list')
        if (list) list.scrollTop = 0
      })
      await page.waitForTimeout(250)
    }

    const file = join(outDir, `${scenario.name}-${viewport.label}.png`)
    // 关闭动画：无限动画回到初始帧、有限动画快进到结束，避免逐帧比对出现假差异
    await page.screenshot({ path: file, animations: 'disabled' })
    console.log(`captured ${file}`)
    await context.close()
  }
}

await browser.close()

if (errors.length > 0) {
  console.error('page errors:')
  for (const error of errors) console.error(`  ${error}`)
  process.exitCode = 1
}