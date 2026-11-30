// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { memo, useMemo, isValidElement, type ReactNode } from 'react'
import Markdown from 'react-markdown'
import type { Components, Options } from 'react-markdown'
import remarkGfm from 'remark-gfm'
import remarkMath from 'remark-math'
import rehypeKatex from 'rehype-katex'
import rehypeSanitize from 'rehype-sanitize'
import { defaultSchema } from 'hast-util-sanitize'
import type { Schema } from 'hast-util-sanitize'
import 'katex/dist/katex.min.css'
import { invoke } from '@/bridge/client'
import { useToastStore } from '@/stores/toastStore'
import { CodeBlock } from './CodeBlock'

const remarkPlugins: NonNullable<Options['remarkPlugins']> = [remarkGfm, remarkMath]

// 默认 schema 的 href 协议白名单不含 file:，这里追加以保留本地文件链接；
// 真正打开时仍走宿主的 chat.file.open（只允许会话附件或工作区内的文件）。
const sanitizeSchema: Schema = {
  ...defaultSchema,
  protocols: {
    ...defaultSchema.protocols,
    href: [...(defaultSchema.protocols?.href ?? []), 'file'],
  },
}

const rehypePlugins: NonNullable<Options['rehypePlugins']> = [
  [rehypeSanitize, sanitizeSchema],
  [rehypeKatex, { throwOnError: false, strict: false }],
]

function isSafeLink(url: string): boolean {
  return /^(https?:|mailto:|#|file:)/i.test(url)
}

/** file:///C:/dir/a.md → C:/dir/a.md；UNC（file://server/share）保留 //server 前缀。 */
export function fileUrlToPath(url: string): string | null {
  try {
    const parsed = new URL(url)
    if (parsed.protocol !== 'file:') return null
    let path = decodeURIComponent(parsed.pathname)
    if (/^\/[a-zA-Z]:/.test(path)) path = path.slice(1)
    if (parsed.host) path = `//${parsed.host}${path}`
    // file: / file:/// 只有根斜杠，没有实际路径：不当成可打开的文件
    return path.length > 0 && path !== '/' ? path : null
  } catch {
    return null
  }
}

function describeError(error: unknown): string {
  return error instanceof Error && error.message ? error.message : String(error)
}

function reportOpenFailure(error: unknown): void {
  useToastStore.getState().push({ level: 'error', text: `无法打开：${describeError(error)}` })
}

function extractLanguage(className: unknown): string | undefined {
  if (typeof className !== 'string') return undefined
  return /language-([\w-]+)/.exec(className)?.[1]
}

function createComponents(sessionId?: string): Components {
  return {
    a({ href, children }) {
      const url = href ?? ''
      return (
        <a
          href={url}
          title={url}
          onClick={(event) => {
            if (!url || url.startsWith('#')) return
            event.preventDefault()
            if (!isSafeLink(url)) return

            if (/^file:/i.test(url)) {
              const path = fileUrlToPath(url)
              if (!path) {
                useToastStore.getState().push({ level: 'error', text: '无法解析这个本地文件链接' })
                return
              }
              if (!sessionId) {
                useToastStore.getState().push({ level: 'error', text: '缺少会话信息，无法打开本地文件' })
                return
              }
              void invoke('chat.file.open', { sessionId, path }).catch(reportOpenFailure)
              return
            }

            void invoke('chat.link.open', { url }).catch(reportOpenFailure)
          }}
        >
          {children}
        </a>
      )
    },
    img({ alt }) {
      return <span className="md-image-blocked">[图片{alt ? `：${alt}` : ''}]</span>
    },
    table({ children }) {
      return (
        <div className="md-table-scroll">
          <table>{children}</table>
        </div>
      )
    },
    pre({ children }) {
      const child = Array.isArray(children) ? children[0] : children
      if (isValidElement<{ className?: string; children?: ReactNode }>(child)) {
        const code = String(child.props.children ?? '').replace(/\n$/, '')
        return <CodeBlock code={code} language={extractLanguage(child.props.className)} />
      }
      return <pre>{children}</pre>
    },
    code({ className, children }) {
      return <code className={className}>{children}</code>
    },
  }
}

export const RenderMarkdown = memo(function RenderMarkdown({
  text,
  sessionId,
}: {
  text: string
  /** 用于打开消息里的本地文件链接（宿主只允许会话附件与工作区内的文件） */
  sessionId?: string
}) {
  // 稳定 components 引用：react-markdown 直接拿 components[name] 当元素 type，
  // 每次新建会让 a/img/table/pre/code 反复 remount（流式输出时尤其明显）。
  const components = useMemo(() => createComponents(sessionId), [sessionId])
  return (
    <div className="md">
      <Markdown
        remarkPlugins={remarkPlugins}
        rehypePlugins={rehypePlugins}
        components={components}
        urlTransform={(url, key) => {
          if (key === 'src') return undefined
          return isSafeLink(url) ? url : undefined
        }}
      >
        {text}
      </Markdown>
    </div>
  )
})
