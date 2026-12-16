// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { create } from 'zustand'
import type { ToastDto } from '@/bridge/contracts'

interface ToastState {
  toasts: (ToastDto & { id: number; leaving?: boolean })[]
  push: (toast: ToastDto) => void
  dismiss: (id: number) => void
}

let nextId = 1
/** 退场动画时长：与 ToastHost 的 toast-out 动画保持一致 */
const TOAST_LEAVE_MS = 140

export const useToastStore = create<ToastState>()((set, get) => ({
  toasts: [],
  push: (toast) => {
    const id = nextId++
    set((state) => ({ toasts: [...state.toasts, { ...toast, id }] }))
    window.setTimeout(() => get().dismiss(id), toast.level === 'error' ? 6000 : 3600)
  },
  dismiss: (id) => {
    const target = get().toasts.find((toast) => toast.id === id)
    if (!target || target.leaving) return
    // 先标记 leaving 播放退场动画，再整条移除
    set((state) => ({
      toasts: state.toasts.map((toast) => (toast.id === id ? { ...toast, leaving: true } : toast)),
    }))
    window.setTimeout(() => {
      set((state) => ({ toasts: state.toasts.filter((toast) => toast.id !== id) }))
    }, TOAST_LEAVE_MS)
  },
}))
