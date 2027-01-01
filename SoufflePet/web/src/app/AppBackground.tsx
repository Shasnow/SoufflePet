// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { useEffect, useRef } from 'react'
import { useThemeStore } from '@/stores/themeStore'

/**
 * 窗口壁纸层：铺在 .app-shell 内容之下的媒体（静态图片或动态视频）+ 主题遮罩。
 * 由 AppShell 在背景激活时挂载；媒体层用不透明度控制显示强度，遮罩保证文字可读。
 * 视频在页面隐藏（最小化/切后台）时暂停，恢复可见时继续，避免后台空耗。
 */
export function AppBackground() {
  const type = useThemeStore((state) => state.theme.backgroundType)
  const url = useThemeStore((state) => state.theme.backgroundUrl)
  const opacity = useThemeStore((state) => state.theme.backgroundOpacity)
  const videoRef = useRef<HTMLVideoElement | null>(null)

  useEffect(() => {
    if (type !== 'video' || !url) return
    const video = videoRef.current
    if (!video) return
    const sync = () => {
      if (document.hidden) video.pause()
      else void video.play().catch(() => {})
    }
    document.addEventListener('visibilitychange', sync)
    sync()
    return () => document.removeEventListener('visibilitychange', sync)
  }, [type, url])

  if (!url || type === 'none') return null

  return (
    <div className="app-background" aria-hidden="true">
      <div className="app-background-media" style={{ opacity }}>
        {type === 'video' ? (
          <video ref={videoRef} src={url} autoPlay muted loop playsInline />
        ) : (
          <img src={url} alt="" />
        )}
      </div>
      <div className="app-background-scrim" />
    </div>
  )
}
