// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { Ban, Check, Film, Monitor, Moon, Palette, Plus, RotateCcw, Sun, Trash2 } from 'lucide-react'
import { useEffect, useRef, useState } from 'react'
import { invoke } from '@/bridge/client'
import type { BackgroundEntryDto, ThemeModePreference } from '@/bridge/contracts'
import { useThemeStore } from '@/stores/themeStore'
import { ACCENT_PRESETS } from '@/theme/presets'
import { hexToOklch, harmonizeAccent, oklchToHex } from '@/theme/oklch'
import { previewAccent } from '@/theme/apply'
import { useToastStore } from '@/stores/toastStore'
import { errorMessage, SettingsCard, SettingsError } from '../shared/SettingsShared'

const MODE_OPTIONS: { id: ThemeModePreference; label: string; icon: typeof Moon }[] = [
  { id: 'dark', label: '深色', icon: Moon },
  { id: 'light', label: '浅色', icon: Sun },
  { id: 'system', label: '跟随系统', icon: Monitor },
]

export function AppearanceSettings() {
  const theme = useThemeStore((state) => state.theme)
  const setTheme = useThemeStore((state) => state.setTheme)
  const pushToast = useToastStore((state) => state.push)
  const [accent, setAccent] = useState(theme.accent)
  const accentTimer = useRef<number | null>(null)
  const [opacity, setOpacity] = useState(theme.backgroundOpacity)
  const opacityTimer = useRef<number | null>(null)
  const [blur, setBlur] = useState(theme.backgroundBlur)
  const blurTimer = useRef<number | null>(null)
  const [backgrounds, setBackgrounds] = useState<BackgroundEntryDto[]>([])
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const parsed = hexToOklch(accent) ?? { l: theme.accentL, c: theme.accentC, h: theme.accentH }
  const harmonized = harmonizeAccent(parsed)
  const activePreset = theme.followSystem
    ? undefined
    : ACCENT_PRESETS.find((preset) => oklchToHex(preset.oklch) === accent)?.id

  const preview = (hex: string) => {
    setAccent(hex)
    const applied = previewAccent(theme, hex)
    if (applied) setTheme(applied)
  }

  const setMode = async (mode: ThemeModePreference) => {
    setBusy(true)
    setError(null)
    try {
      const updated = await invoke<typeof theme>('settings.appearance.setMode', { mode })
      setTheme(updated)
    } catch (modeError) {
      setError(`切换外观模式失败：${errorMessage(modeError)}`)
    } finally {
      setBusy(false)
    }
  }

  const commitAccent = async (hex: string) => {
    setError(null)
    try {
      const updated = await invoke<typeof theme>('settings.appearance.setAccent', { accent: hex })
      setTheme(updated)
      setAccent(updated.accent)
    } catch (applyError) {
      setError(`保存强调色失败：${errorMessage(applyError)}`)
    }
  }

  const clearAccentTimer = () => {
    if (accentTimer.current !== null) {
      window.clearTimeout(accentTimer.current)
      accentTimer.current = null
    }
  }

  /** 自定义颜色与 L/C/H 滑杆：先即时预览，停顿后自动落盘（无需手动点应用）。 */
  const changeAccent = (hex: string) => {
    preview(hex)
    clearAccentTimer()
    accentTimer.current = window.setTimeout(() => {
      accentTimer.current = null
      void commitAccent(hex)
    }, 180)
  }

  const setFollow = async (enabled: boolean) => {
    clearAccentTimer()
    setBusy(true)
    setError(null)
    try {
      const updated = await invoke<typeof theme>('settings.appearance.setFollowSystem', { enabled })
      setTheme(updated)
      setAccent(updated.accent)
    } catch (followError) {
      setError(`切换跟随系统失败：${errorMessage(followError)}`)
    } finally {
      setBusy(false)
    }
  }

  const reset = async () => {
    clearAccentTimer()
    setBusy(true)
    setError(null)
    try {
      const updated = await invoke<typeof theme>('settings.appearance.reset')
      setTheme(updated)
      setAccent(updated.accent)
      pushToast({ level: 'success', text: '已恢复默认强调色' })
    } catch (resetError) {
      setError(`恢复默认失败：${errorMessage(resetError)}`)
    } finally {
      setBusy(false)
    }
  }

  const loadBackgrounds = async () => {
    try {
      const data = await invoke<{ backgrounds: BackgroundEntryDto[] }>('settings.appearance.listBackgrounds')
      setBackgrounds(data.backgrounds)
    } catch (listError) {
      setError(`读取壁纸库失败：${errorMessage(listError)}`)
    }
  }

  // 当前壁纸地址变化（新增/切换/取消选用，或宿主推送 host.theme）时刷新壁纸库：
  // 即使选择文件的 RPC 超时或由宿主侧异步完成，列表也能立刻跟上。
  useEffect(() => {
    void loadBackgrounds()
  }, [theme.backgroundUrl])

  const pickBackground = async (kind: 'image' | 'video') => {
    setBusy(true)
    setError(null)
    try {
      // 文件选择框是模态的，用户可能浏览很久，不能套用默认 30 秒超时
      const updated = await invoke<typeof theme>('settings.appearance.pickBackground', { kind }, 0)
      setTheme(updated)
      setOpacity(updated.backgroundOpacity)
      setBlur(updated.backgroundBlur)
      await loadBackgrounds()
    } catch (pickError) {
      setError(`添加背景失败：${errorMessage(pickError)}`)
    } finally {
      setBusy(false)
    }
  }

  const selectBackground = async (fileName: string) => {
    setBusy(true)
    setError(null)
    try {
      const updated = await invoke<typeof theme>('settings.appearance.setBackground', { fileName })
      setTheme(updated)
      setOpacity(updated.backgroundOpacity)
      setBlur(updated.backgroundBlur)
      await loadBackgrounds()
    } catch (selectError) {
      setError(`切换背景失败：${errorMessage(selectError)}`)
    } finally {
      setBusy(false)
    }
  }

  const removeBackground = async (fileName: string) => {
    setBusy(true)
    setError(null)
    try {
      const updated = await invoke<typeof theme>('settings.appearance.removeBackground', { fileName })
      setTheme(updated)
      await loadBackgrounds()
    } catch (removeError) {
      setError(`删除背景失败：${errorMessage(removeError)}`)
    } finally {
      setBusy(false)
    }
  }

  const clearBackground = async () => {
    setBusy(true)
    setError(null)
    try {
      const updated = await invoke<typeof theme>('settings.appearance.clearBackground')
      setTheme(updated)
      await loadBackgrounds()
    } catch (clearError) {
      setError(`清除背景失败：${errorMessage(clearError)}`)
    } finally {
      setBusy(false)
    }
  }

  const commitOpacity = async (value: number) => {
    try {
      const updated = await invoke<typeof theme>('settings.appearance.setBackgroundOpacity', { opacity: value })
      setTheme(updated)
    } catch (opacityError) {
      setError(`调整壁纸不透明度失败：${errorMessage(opacityError)}`)
    }
  }

  const changeOpacity = (value: number) => {
    setOpacity(value)
    // 先即时写 CSS 变量，拖动时就能看到壁纸强度变化；随后 debounce 落盘并由 host.theme 确认
    document.documentElement.style.setProperty('--wallpaper-opacity', String(Math.min(1, Math.max(0, value))))
    if (opacityTimer.current !== null) window.clearTimeout(opacityTimer.current)
    opacityTimer.current = window.setTimeout(() => void commitOpacity(value), 180)
  }

  const commitBlur = async (value: number) => {
    try {
      const updated = await invoke<typeof theme>('settings.appearance.setBackgroundBlur', { blur: value })
      setTheme(updated)
    } catch (blurError) {
      setError(`调整背景模糊失败：${errorMessage(blurError)}`)
    }
  }

  const changeBlur = (value: number) => {
    setBlur(value)
    // 先即时写 CSS 变量，拖动时就能看到模糊变化；随后 debounce 落盘并由 host.theme 确认
    document.documentElement.style.setProperty('--wallpaper-blur', `${Math.min(40, Math.max(0, value))}px`)
    if (blurTimer.current !== null) window.clearTimeout(blurTimer.current)
    blurTimer.current = window.setTimeout(() => void commitBlur(value), 180)
  }

  return (
    <div className="settings-stack">
      <SettingsError message={error} />

      <SettingsCard
        title="外观模式"
        desc="浅色与深色共用同一套 OKLCH 色阶，只反转表面与文字的明度。跟随系统会读取 Windows 的应用主题。"
      >
        <div className="settings-mode-group mb-3 grid grid-cols-3 gap-[7px]" role="group" aria-label="外观模式">
          {MODE_OPTIONS.map(({ id, label, icon: Icon }) => (
            <button
              key={id}
              type="button"
              className={`settings-mode-option inline-flex h-[34px] items-center justify-center gap-1.5 rounded-sm border px-2.5 text-[12px] disabled:text-text-disabled ${
                theme.modePreference === id
                  ? 'border-accent bg-accent-soft text-text-1'
                  : 'border-line bg-surface-1 text-text-2 enabled:hover:border-line-strong enabled:hover:text-text-1'
              }`}
              data-active={(theme.modePreference === id).toString()}
              aria-pressed={theme.modePreference === id}
              disabled={busy}
              onClick={() => void setMode(id)}
            >
              <Icon size={14} />
              <span>{label}</span>
            </button>
          ))}
        </div>
        <div className="field-hint">
          当前实际外观：{theme.mode === 'light' ? '浅色' : '深色'}
          {theme.modePreference === 'system' ? '（跟随 Windows 应用主题）' : ''}。
        </div>
      </SettingsCard>

      <SettingsCard
        title="背景"
        desc="给主窗口加一张壁纸：静态图片或动态视频（mp4/webm，循环静音）。添加后的壁纸会保存在壁纸库中，可随时点击切换或删除；壁纸直接铺在界面底层、不叠加遮罩，强度 100% 时显示原图。"
      >
        <div className="mb-3 flex flex-wrap items-center gap-[7px]">
          <button
            type="button"
            className={`inline-flex h-[34px] items-center justify-center gap-1.5 rounded-sm border px-2.5 text-[12px] disabled:text-text-disabled ${
              theme.backgroundType === 'none'
                ? 'border-accent bg-accent-soft text-text-1'
                : 'border-line bg-surface-1 text-text-2 enabled:hover:border-line-strong enabled:hover:text-text-1'
            }`}
            data-active={(theme.backgroundType === 'none').toString()}
            aria-pressed={theme.backgroundType === 'none'}
            disabled={busy}
            onClick={() => void clearBackground()}
          >
            <Ban size={14} />
            <span>无背景</span>
          </button>
          <button
            type="button"
            className="btn btn-sm"
            disabled={busy}
            onClick={() => void pickBackground('image')}
          >
            <Plus size={13} /> 添加图片
          </button>
          <button
            type="button"
            className="btn btn-sm"
            disabled={busy}
            onClick={() => void pickBackground('video')}
          >
            <Plus size={13} /> 添加视频
          </button>
        </div>

        {backgrounds.length > 0 ? (
          <div className="settings-presets mb-3 grid grid-cols-4 gap-[7px] @max-[899px]:grid-cols-2">
            {backgrounds.map((entry) => (
              <div
                key={entry.fileName}
                className={`group relative h-[78px] overflow-hidden rounded-sm border ${
                  entry.active ? 'border-accent' : 'border-line'
                }`}
              >
                <button
                  type="button"
                  className="block h-full w-full disabled:cursor-default"
                  title={entry.active ? '当前使用的背景' : '切换到此背景'}
                  aria-label={entry.active ? '当前使用的背景' : '切换到此背景'}
                  aria-pressed={entry.active}
                  disabled={busy || entry.active}
                  onClick={() => void selectBackground(entry.fileName)}
                >
                  {entry.type === 'video' ? (
                    <span className="flex h-full w-full items-center justify-center gap-1 bg-surface-2 text-[11.5px] text-text-2">
                      <Film size={15} /> 动态视频
                    </span>
                  ) : (
                    <img src={entry.url} alt="" className="block h-full w-full object-cover" />
                  )}
                </button>
                {entry.active ? (
                  <span className="pointer-events-none absolute top-1 left-1 rounded-full bg-accent px-1.5 py-0.5 text-[10px] text-on-accent">
                    使用中
                  </span>
                ) : null}
                <button
                  type="button"
                  className="absolute top-1 right-1 grid h-5 w-5 place-items-center rounded-full border border-line bg-surface-2 text-text-2 opacity-0 transition-opacity duration-[120ms] ease-[ease] group-hover:opacity-100 hover:text-danger focus-visible:opacity-100"
                  aria-label="从壁纸库删除"
                  title="从壁纸库删除"
                  disabled={busy}
                  onClick={() => void removeBackground(entry.fileName)}
                >
                  <Trash2 size={12} />
                </button>
              </div>
            ))}
          </div>
        ) : (
          <div className="field-hint mb-3">
            还没有添加壁纸，点击上方「添加图片」或「添加视频」把文件加入壁纸库。
          </div>
        )}

        <label className="settings-slider-row grid grid-cols-[62px_minmax(0,1fr)_52px] items-center gap-2.5 text-[12px] text-text-2">
          <span>壁纸强度</span>
          <input
            type="range"
            min={0}
            max={1}
            step={0.01}
            value={opacity}
            disabled={busy || theme.backgroundType === 'none'}
            aria-label="壁纸不透明度"
            onChange={(event) => changeOpacity(Number(event.target.value))}
          />
          <span className="settings-slider-value text-right text-[11.5px] text-text-3 tabular-nums">
            {Math.round(opacity * 100)}%
          </span>
        </label>

        <label className="settings-slider-row grid grid-cols-[62px_minmax(0,1fr)_52px] items-center gap-2.5 text-[12px] text-text-2">
          <span>背景模糊</span>
          <input
            type="range"
            min={0}
            max={40}
            step={1}
            value={blur}
            disabled={busy || theme.backgroundType === 'none'}
            aria-label="背景模糊半径"
            onChange={(event) => changeBlur(Number(event.target.value))}
          />
          <span className="settings-slider-value text-right text-[11.5px] text-text-3 tabular-nums">
            {Math.round(blur)}px
          </span>
        </label>

        <div className="field-hint">
          支持 PNG / JPG / WebP / GIF / BMP 与 MP4 / WebM；窗口最小化或切到后台时视频会自动暂停。
        </div>
      </SettingsCard>

      <SettingsCard
        title="强调色"
        desc="只存一个强调色，其余表面、描边、悬停色由 OKLCH 派生；开启跟随系统时使用 Windows 系统强调色，修改后即时生效。"
        actions={
          <button type="button" className="btn btn-sm btn-ghost" disabled={busy} onClick={() => void reset()}>
            <RotateCcw size={13} /> 恢复默认
          </button>
        }
      >
        <div className="settings-presets mb-3.5 grid grid-cols-4 gap-[7px] @max-[899px]:grid-cols-2">
          {ACCENT_PRESETS.map((preset) => {
            const hex = oklchToHex(preset.oklch)
            return (
              <button
                key={preset.id}
                type="button"
                className="settings-preset flex items-center gap-1.5 rounded-sm border border-line bg-surface-1 px-2 py-[7px] text-[11.5px] text-text-2 hover:border-accent hover:text-text-1 data-[active=true]:border-accent data-[active=true]:text-text-1"
                data-active={(activePreset === preset.id).toString()}
                title={preset.name}
                aria-label={`使用${preset.name}强调色`}
                onClick={() => void (async () => {
                  clearAccentTimer()
                  preview(hex)
                  try {
                    const updated = await invoke<typeof theme>('settings.appearance.setAccent', { accent: hex })
                    setTheme(updated)
                    setAccent(updated.accent)
                  } catch (presetError) {
                    setError(`切换强调色失败：${errorMessage(presetError)}`)
                  }
                })()}
              >
                <span className="settings-swatch h-[18px] w-[18px] flex-none rounded-full border border-line-strong" style={{ background: hex }} />
                <span>{preset.name}</span>
                {activePreset === preset.id ? <Check size={12} /> : null}
              </button>
            )
          })}
          <button
            type="button"
            className="settings-preset flex items-center gap-1.5 rounded-sm border border-line bg-surface-1 px-2 py-[7px] text-[11.5px] text-text-2 hover:border-accent hover:text-text-1 data-[active=true]:border-accent data-[active=true]:text-text-1"
            data-active={theme.followSystem ? 'true' : 'false'}
            title={theme.followSystem ? '正在跟随系统强调色，点击改用自定义强调色' : '跟随 Windows 系统强调色'}
            aria-label="跟随系统强调色"
            aria-pressed={theme.followSystem}
            disabled={busy}
            onClick={() => void setFollow(!theme.followSystem)}
          >
            <span className="settings-swatch grid h-[18px] w-[18px] flex-none place-items-center rounded-full border border-line-strong bg-surface-2 text-text-2">
              <Monitor size={11} />
            </span>
            <span>跟随系统</span>
            {theme.followSystem ? <Check size={12} /> : null}
          </button>
        </div>

        <div className="settings-color-row flex flex-wrap items-center gap-2.5 border-t border-line py-[9px]">
          <label className="settings-color-label inline-flex items-center gap-[7px] text-[12.5px] text-text-2">
            <Palette size={15} />
            <span>自定义颜色</span>
            <input
              type="color"
              value={accent}
              aria-label="自定义强调色"
              onChange={(event) => changeAccent(event.target.value)}
            />
          </label>
          <span className="settings-color-value font-mono text-[11.5px] text-text-3">{accent.toUpperCase()}</span>
          <span className="settings-badge" data-state={harmonized.contrast >= 4.5 ? 'enabled' : 'failed'}>
            对比度 {harmonized.contrast.toFixed(1)}:1
          </span>
        </div>

        <div className="settings-sliders flex flex-col gap-2 py-2">
          <label className="settings-slider-row grid grid-cols-[62px_minmax(0,1fr)_52px] items-center gap-2.5 text-[12px] text-text-2">
            <span>明度 L</span>
            <input
              type="range"
              min={0.2}
              max={0.95}
              step={0.005}
              value={parsed.l}
              onChange={(event) =>
                changeAccent(oklchToHex({ l: Number(event.target.value), c: parsed.c, h: parsed.h }))
              }
            />
            <span className="settings-slider-value text-right text-[11.5px] text-text-3 tabular-nums">{parsed.l.toFixed(3)}</span>
          </label>
          <label className="settings-slider-row grid grid-cols-[62px_minmax(0,1fr)_52px] items-center gap-2.5 text-[12px] text-text-2">
            <span>彩度 C</span>
            <input
              type="range"
              min={0}
              max={0.37}
              step={0.002}
              value={parsed.c}
              onChange={(event) =>
                changeAccent(oklchToHex({ l: parsed.l, c: Number(event.target.value), h: parsed.h }))
              }
            />
            <span className="settings-slider-value text-right text-[11.5px] text-text-3 tabular-nums">{parsed.c.toFixed(3)}</span>
          </label>
          <label className="settings-slider-row grid grid-cols-[62px_minmax(0,1fr)_52px] items-center gap-2.5 text-[12px] text-text-2">
            <span>色相 H</span>
            <input
              type="range"
              min={0}
              max={359}
              step={1}
              value={parsed.h}
              onChange={(event) =>
                changeAccent(oklchToHex({ l: parsed.l, c: parsed.c, h: Number(event.target.value) }))
              }
            />
            <span className="settings-slider-value text-right text-[11.5px] text-text-3 tabular-nums">{parsed.h.toFixed(0)}°</span>
          </label>
        </div>

        <div className="field-hint">
          {harmonized.gamutClamped ? '颜色超出 sRGB 色域，已自动夹回。' : '颜色在 sRGB 色域内。'}
          {harmonized.contrastAdjusted ? ' 为保证可读性，明度已微调。' : ''}
        </div>
      </SettingsCard>
    </div>
  )
}