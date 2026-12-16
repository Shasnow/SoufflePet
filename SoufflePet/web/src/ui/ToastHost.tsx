// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { AlertCircle, CheckCircle2, Info, X } from 'lucide-react'
import { useToastStore } from '@/stores/toastStore'

export function ToastHost() {
  const toasts = useToastStore((state) => state.toasts)
  const dismiss = useToastStore((state) => state.dismiss)

  if (toasts.length === 0) return null

  return (
    <div
      className="toast-stack pointer-events-none fixed right-4 bottom-4 z-[100] flex flex-col gap-2"
      role="status"
      aria-live="polite"
    >
      {toasts.map((toast) => {
        const Icon = toast.level === 'error' ? AlertCircle : toast.level === 'success' ? CheckCircle2 : Info
        return (
          <div
            key={toast.id}
            className={`toast pointer-events-auto flex min-w-[220px] max-w-[min(380px,calc(100vw-32px))] items-center gap-2 rounded-md border bg-surface-2 px-3 py-2.5 text-[13px] text-text-1 shadow-2 ${
              toast.leaving
                ? 'pointer-events-none animate-[toast-out_140ms_ease_both]'
                : 'animate-[slide-up_160ms_ease]'
            } ${
              toast.level === 'error'
                ? 'border-danger'
                : toast.level === 'success'
                  ? 'border-success'
                  : 'border-line-strong'
            }`}
            data-level={toast.level}
          >
            <Icon size={16} className="flex-none" />
            <span className="flex-1">{toast.text}</span>
            <button className="icon-btn" aria-label="关闭提示" onClick={() => dismiss(toast.id)}>
              <X size={14} />
            </button>
          </div>
        )
      })}
    </div>
  )
}