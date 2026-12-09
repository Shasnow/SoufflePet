// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { ChevronDown, FileDiff } from 'lucide-react'
import { useState } from 'react'
import type { FileDiffDto } from '@/bridge/contracts'

function fileName(path: string): string {
  const index = Math.max(path.lastIndexOf('\\'), path.lastIndexOf('/'))
  return index >= 0 ? path.slice(index + 1) : path
}

/** 一个文件的编辑差异卡片：默认只显示文件头与增删统计，展开后才渲染行。 */
export function DiffCard({ diff }: { diff: FileDiffDto }) {
  const [expanded, setExpanded] = useState(false)
  const hasLines = diff.hunks.length > 0

  const summary = (
    <>
      {hasLines ? (
        <ChevronDown
          size={12}
          className="diff-chevron flex-none text-text-3 transition-transform duration-[120ms] ease-[ease]"
          style={{ transform: expanded ? 'rotate(0deg)' : 'rotate(-90deg)' }}
        />
      ) : null}
      <FileDiff size={13} />
      <span className="diff-path min-w-0 flex-1 overflow-hidden font-mono text-ellipsis whitespace-nowrap" title={diff.path}>
        {fileName(diff.path) || diff.path}
      </span>
      {hasLines || !diff.truncated ? (
        <>
          <span className="diff-count diff-added flex-none text-[11px] text-success tabular-nums" aria-label={`新增 ${diff.added} 行`}>
            +{diff.added}
          </span>
          <span className="diff-count diff-removed flex-none text-[11px] text-danger tabular-nums" aria-label={`删除 ${diff.removed} 行`}>
            −{diff.removed}
          </span>
        </>
      ) : null}
    </>
  )

  return (
    <div className="diff-card overflow-hidden rounded-xs border border-line bg-surface-0">
      {hasLines ? (
        <button
          type="button"
          className="diff-head diff-head-button flex w-full items-center gap-1.5 border-0 bg-surface-1 px-[9px] py-[5px] text-left text-[12px] text-text-2 hover:bg-surface-hover"
          onClick={() => setExpanded((value) => !value)}
          aria-expanded={expanded}
          aria-label={expanded ? '收起差异' : '展开差异'}
          title={diff.path}
        >
          {summary}
        </button>
      ) : (
        <div className="diff-head flex items-center gap-1.5 bg-surface-1 px-[9px] py-[5px] text-[12px] text-text-2" title={diff.path}>
          {summary}
        </div>
      )}

      {hasLines && expanded ? (
        <div className="diff-body max-h-[320px] overflow-auto font-mono text-[12px] leading-[1.55]">
          {diff.hunks.map((hunk, hunkIndex) => (
            <div className="diff-hunk" key={hunkIndex}>
              <div className="diff-hunk-head bg-surface-2 px-[9px] py-0.5 text-text-3 whitespace-pre">
                @@ -{hunk.oldStart},{hunk.oldLines} +{hunk.newStart},{hunk.newLines} @@
              </div>
              {hunk.lines.map((line, lineIndex) => (
                <div
                  className={`diff-line diff-${line.kind} flex items-baseline whitespace-pre-wrap wrap-anywhere [&>code]:min-w-0 [&>code]:flex-1 [&>code]:pr-[9px] ${
                    line.kind === 'add' ? 'bg-success-soft' : line.kind === 'del' ? 'bg-danger-soft' : ''
                  }`}
                  key={lineIndex}
                >
                  <span
                    className={`diff-sign w-[18px] flex-none text-center select-none ${
                      line.kind === 'add' ? 'text-success' : line.kind === 'del' ? 'text-danger' : 'text-text-3'
                    }`}
                  >
                    {line.kind === 'add' ? '+' : line.kind === 'del' ? '−' : ' '}
                  </span>
                  <code>{line.text || ' '}</code>
                </div>
              ))}
            </div>
          ))}
        </div>
      ) : null}

      {diff.truncated && (!hasLines || expanded) ? (
        <div className="diff-note px-[9px] py-1 text-[11px] text-text-3">
          {hasLines ? '差异过长，已截断' : '文件过大，未生成 diff'}
        </div>
      ) : null}
    </div>
  )
}