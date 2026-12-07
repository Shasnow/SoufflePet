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
}

/** 模态对话框：遮罩、焦点陷阱、Esc 关闭由 Radix 负责。 */
export function Dialog({
  open,
  onOpenChange,
  title,
  description,
  children,
  className = '',
}: DialogProps) {
  return (
    <DialogPrimitive.Root open={open} onOpenChange={onOpenChange}>
      <DialogPrimitive.Portal>
        <DialogPrimitive.Overlay className="dialog-overlay fixed inset-0 z-[80] animate-[fade-in_120ms_ease] bg-[var(--scrim)]" />
        <DialogPrimitive.Content
          className={`dialog fixed top-1/2 left-1/2 z-[90] max-h-[calc(100vh-48px)] w-[min(480px,calc(100vw-32px))] -translate-x-1/2 -translate-y-1/2 animate-[dialog-pop-in_140ms_ease] overflow-auto rounded-lg border border-line bg-surface-2 p-[18px] shadow-3 ${className}`}
          aria-describedby={undefined}
        >
          <DialogPrimitive.Title className="dialog-title text-[15px] font-[650] text-text-1">{title}</DialogPrimitive.Title>
          {description ? (
            <DialogPrimitive.Description className="dialog-desc mt-1 text-[12.5px] leading-[1.6] text-text-3">
              {description}
            </DialogPrimitive.Description>
          ) : null}
          {children}
        </DialogPrimitive.Content>
      </DialogPrimitive.Portal>
    </DialogPrimitive.Root>
  )
}

export const DialogClose = DialogPrimitive.Close