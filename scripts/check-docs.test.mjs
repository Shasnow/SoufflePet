// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

/*
 * 规则自检：确认 scripts/check-docs.mjs 里的「机械规则」真的会拦住违规写法。
 * 每条用例在临时目录里造一个最小仓库，改一行代码就跑一遍检查，断言触发/不触发。
 *
 * 用法：node scripts/check-docs.test.mjs
 */

import { execFileSync } from 'node:child_process'
import { mkdirSync, mkdtempSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { dirname, join } from 'node:path'
import { fileURLToPath } from 'node:url'

const script = join(dirname(fileURLToPath(import.meta.url)), 'check-docs.mjs')
const GPL = '// SPDX-License-Identifier: GPL-3.0-or-later\n// Copyright (C) 2026 Shasnow\n\n'

const cases = [
  {
    name: '新增源码缺 SPDX 头',
    files: { 'SoufflePet.Core/Chat/Bad.cs': 'namespace SoufflePet.Core.Chat;\n\ninternal sealed class Bad;\n' },
    expect: '缺少 GPL-3.0-or-later SPDX 头',
  },
  {
    name: 'SPDX 头正常',
    files: {
      'SoufflePet.Core/Chat/Ok.cs': `${GPL}namespace SoufflePet.Core.Chat;\n\ninternal sealed class Ok;\n`,
    },
    expect: null,
  },
  {
    name: '命名空间与目录不一致',
    files: {
      'SoufflePet.Core/Chat/Drift.cs': `${GPL}namespace SoufflePet.Core.Services.Llm;\n\ninternal sealed class Drift;\n`,
    },
    expect: '命名空间 SoufflePet.Core.Services.Llm 与目录不一致（期望 SoufflePet.Core.Chat）',
  },
  {
    name: '插件子目录映射到 SoufflePet.Plugins.<短名>',
    files: {
      'Plugins/SoufflePet.Plugin.Demo/Features/DemoTool.cs':
        `${GPL}namespace SoufflePet.Plugins.Demo.Features;\n\ninternal sealed class DemoTool;\n`,
    },
    expect: null,
  },
  {
    name: 'Core 引用宿主表现层',
    files: {
      'SoufflePet.Core/Chat/Leak.cs':
        `${GPL}using SoufflePet.Presentation.Web.Dto;\n\nnamespace SoufflePet.Core.Chat;\n\ninternal sealed class Leak;\n`,
    },
    expect: 'Core 不得引用宿主表现层',
  },
  {
    name: '迁移期开关复活',
    files: {
      'SoufflePet/Program.cs': `${GPL}namespace SoufflePet;\n\n// 旧参数 --legacy-ui 已删除\ninternal static class Program;\n`,
    },
    expect: '迁移期开关 --legacy-ui 已删除',
  },
  {
    name: '裸用 text-sm',
    files: {
      'SoufflePet/web/src/ui/Badge.tsx': `${GPL}export const Badge = () => <span className="text-sm px-2" />\n`,
    },
    expect: '裸用 text-sm',
  },
  {
    name: '字号用任意值',
    files: {
      'SoufflePet/web/src/ui/Badge.tsx': `${GPL}export const Badge = () => <span className="text-[13px] px-2" />\n`,
    },
    expect: null,
  },
  {
    name: 'classNames 里写死色值',
    files: {
      'SoufflePet/web/src/ui/Dot.tsx': `${GPL}export const Dot = () => <i className="bg-[#ff0000]" />\n`,
    },
    expect: '任意值里写死色值',
  },
  {
    name: '插件工程自带契约副本',
    files: {
      'Plugins/SoufflePet.Plugin.Demo/SoufflePet.Plugin.Demo.csproj':
        `${GPL}<!-- SPDX-License-Identifier: GPL-3.0-or-later -->\n<Project Sdk="Microsoft.NET.Sdk">\n  <ItemGroup>\n    <None Update="SoufflePet.Plugin.Sdk.dll" CopyToOutputDirectory="Always" />\n  </ItemGroup>\n</Project>\n`,
    },
    expect: '插件不得把宿主共享的契约 dll 复制到输出目录',
  },
  {
    name: '嵌套 git 仓库（worktree）不参与检查',
    files: {
      '.cindy-worktrees/old/.git': 'gitdir: D:/repo/.git/worktrees/old\n',
      '.cindy-worktrees/old/SoufflePet.Core/Chat/Bad.cs': 'namespace Wrong;\n',
    },
    expect: null,
  },
]

function run(files) {
  const parent = mkdtempSync(join(tmpdir(), 'souffle-docs-'))
  // 仓库根目录名必须以 "SoufflePet" 开头，脚本按 new URL('..') 定位根目录
  const root = join(parent, 'SoufflePet')
  try {
    mkdirSync(root)
    for (const [rel, content] of Object.entries(files)) {
      const path = join(root, rel)
      mkdirSync(dirname(path), { recursive: true })
      writeFileSync(path, content.replaceAll('\n', '\r\n'), 'utf8')
    }
    try {
      execFileSync(process.execPath, [script], {
        cwd: root,
        encoding: 'utf8',
        stdio: 'pipe',
        env: { ...process.env, SOUFFLE_REPO_ROOT: root },
      })
      return { ok: true, output: '' }
    } catch (error) {
      return { ok: false, output: `${error.stdout ?? ''}${error.stderr ?? ''}` }
    }
  } finally {
    rmSync(parent, { recursive: true, force: true })
  }
}

let failed = 0
for (const testcase of cases) {
  const result = run(testcase.files)
  if (testcase.expect === null) {
    if (result.ok) {
      console.log(`ok    ${testcase.name}`)
    } else {
      failed++
      console.error(`FAIL  ${testcase.name}\n${result.output}`)
    }
    continue
  }
  if (!result.ok && result.output.includes(testcase.expect)) {
    console.log(`ok    ${testcase.name}`)
  } else {
    failed++
    console.error(`FAIL  ${testcase.name}：期望命中「${testcase.expect}」\n${result.output}`)
  }
}

if (failed > 0) {
  console.error(`check-docs.test: ${failed} 条未通过`)
  process.exit(1)
}
console.log(`check-docs.test: ok (${cases.length} cases)`)