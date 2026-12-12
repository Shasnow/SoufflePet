// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

/*
 * 仓库结构检查的入口包装：给 vite 构建插件用。
 * 规则实现只有一份（仓库根的 scripts/check-docs.mjs），这里只负责调用与取输出。
 */

import { execFileSync } from 'node:child_process'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'

const repoRoot = join(dirname(fileURLToPath(import.meta.url)), '..', '..', '..')

export interface RepoCheckResult {
  ok: boolean
  output: string
}

export function runRepoChecks(): RepoCheckResult {
  try {
    execFileSync(process.execPath, [join(repoRoot, 'scripts', 'check-docs.mjs')], {
      cwd: repoRoot,
      encoding: 'utf8',
      stdio: 'pipe',
    })
    return { ok: true, output: '' }
  } catch (error) {
    const failure = error as { stdout?: string; stderr?: string }
    return { ok: false, output: `${failure.stdout ?? ''}${failure.stderr ?? ''}` }
  }
}