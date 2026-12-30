// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import {
  Blocks,
  Check,
  Lock,
  Settings,
  ShieldAlert,
  ShieldCheck,
  SlidersHorizontal,
  Zap,
} from 'lucide-react'
import type { ReactNode } from 'react'

export const PLUGIN_ICONS: Record<string, typeof Check> = {
  'shield-check': ShieldCheck,
  'shield-alert': ShieldAlert,
  settings: Settings,
  sliders: SlidersHorizontal,
  lock: Lock,
  zap: Zap,
  check: Check,
  blocks: Blocks,
}

/** 按名称渲染插件声明的图标；未知名称渲染 fallback（默认不渲染）。 */
export function PluginIcon({
  name,
  size = 15,
  className,
  fallback = null,
}: {
  name?: string | null
  size?: number
  className?: string
  fallback?: ReactNode
}) {
  const Icon = name ? PLUGIN_ICONS[name] : undefined
  if (!Icon) return <>{fallback}</>
  return <Icon size={size} className={className ?? 'flex-none'} />
}
