// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import * as DialogPrimitive from '@radix-ui/react-dialog'
import type { ReactNode } from 'react'

interface DialogProps {
  open: boolean
  onOpenChange: (open: boolean) => void
  title: string
  description?: string
  children: ReactNode
  className?: string
  /** 宽弹窗用于表单类内容；默认宽度保持不变。 */
  size?: 'default' | 'wide'
  /** 传了 footer 时正文独立滚动，底部操作区固定可见。 */
  footer?: ReactNode
}

/** 模态对话框：遮罩、焦点陷阱、Esc 关闭由 Radix 负责。 */
export function Dialog({
  open,
  onOpenChange,
  title,
  description,
  children,
  className = '',
  size = 'default',
  footer,
}: DialogProps) {
  const widthClass =
    size === 'wide' ? 'w-[min(920px,calc(100vw-32px))]' : 'w-[min(480px,calc(100vw-32px))]'

  return (
    <DialogPrimitive.Root open={open} onOpenChange={onOpenChange}>
      <DialogPrimitive.Portal>
        <DialogPrimitive.Overlay className="dialog-overlay fixed inset-0 z-[80] animate-[fade-in_120ms_ease] bg-[var(--scrim)]" />
        <DialogPrimitive.Content
          className={`dialog fixed top-1/2 left-1/2 z-[90] max-h-[calc(100vh-48px)] ${widthClass} -translate-x-1/2 -translate-y-1/2 animate-[pop-in_140ms_ease] rounded-lg border border-line bg-surface-2 p-[18px] shadow-3 ${
            footer ? 'flex flex-col overflow-hidden' : 'overflow-auto'
          } ${className}`}
          aria-describedby={undefined}
        >
          <DialogPrimitive.Title className="dialog-title text-[15px] font-[650] text-text-1">{title}</DialogPrimitive.Title>
          {description ? (
            <DialogPrimitive.Description className="dialog-desc mt-1 text-[12.5px] leading-[1.6] text-text-3">
              {description}
            </DialogPrimitive.Description>
          ) : null}
          {footer ? (
            <>
              <div className="dialog-body mt-3 min-h-0 flex-1 overflow-y-auto">{children}</div>
              <div className="dialog-footer mt-3 shrink-0 border-t border-line pt-3">{footer}</div>
            </>
          ) : (
            children
          )}
        </DialogPrimitive.Content>
      </DialogPrimitive.Portal>
    </DialogPrimitive.Root>
  )
}

export const DialogClose = DialogPrimitive.Close