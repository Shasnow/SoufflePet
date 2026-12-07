// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { Check, Monitor, Moon, Palette, RotateCcw, Sun } from 'lucide-react'
import { useState } from 'react'
import { invoke } from '@/bridge/client'
import type { ThemeModePreference } from '@/bridge/contracts'
import { useThemeStore } from '@/stores/themeStore'
import { ACCENT_PRESETS } from '@/theme/presets'
import { hexToOklch, harmonizeAccent, oklchToHex } from '@/theme/oklch'
import { previewAccent } from '@/theme/apply'
import { useToastStore } from '@/stores/toastStore'
import { errorMessage, SettingsCard, SettingsError, Toggle } from '../shared/SettingsShared'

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
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)

  const parsed = hexToOklch(accent) ?? { l: theme.accentL, c: theme.accentC, h: theme.accentH }
  const harmonized = harmonizeAccent(parsed)
  const activePreset = ACCENT_PRESETS.find((preset) => oklchToHex(preset.oklch) === accent)?.id

  const preview = (hex: string) => {
    setAccent(hex)
    const applied = previewAccent(hex, theme.mode, theme.modePreference)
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

  const apply = async () => {
    setBusy(true)
    setError(null)
    try {
      const updated = await invoke<typeof theme>('settings.appearance.setAccent', { accent })
      setTheme(updated)
      pushToast({ level: 'success', text: '强调色已保存' })
    } catch (applyError) {
      setError(`保存强调色失败：${errorMessage(applyError)}`)
    } finally {
      setBusy(false)
    }
  }

  const setFollow = async (enabled: boolean) => {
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
        title="强调色"
        desc="只存一个强调色，其余表面、描边、悬停色由 OKLCH 派生；修改后即时生效。"
        actions={
          <>
            <button type="button" className="btn btn-sm btn-ghost" disabled={busy} onClick={() => void reset()}>
              <RotateCcw size={13} /> 恢复默认
            </button>
            <button type="button" className="btn btn-sm btn-primary" disabled={busy} onClick={() => void apply()}>
              {busy ? '保存中…' : '应用强调色'}
            </button>
          </>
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
                  preview(hex)
                  try {
                    const updated = await invoke<typeof theme>('settings.appearance.setAccent', { accent: hex })
                    setTheme(updated)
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
        </div>

        <div className="settings-color-row flex flex-wrap items-center gap-2.5 border-t border-line py-[9px]">
          <label className="settings-color-label inline-flex items-center gap-[7px] text-[12.5px] text-text-2">
            <Palette size={15} />
            <span>自定义颜色</span>
            <input
              type="color"
              value={accent}
              aria-label="自定义强调色"
              onChange={(event) => preview(event.target.value)}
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
                preview(oklchToHex({ l: Number(event.target.value), c: parsed.c, h: parsed.h }))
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
                preview(oklchToHex({ l: parsed.l, c: Number(event.target.value), h: parsed.h }))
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
                preview(oklchToHex({ l: parsed.l, c: parsed.c, h: Number(event.target.value) }))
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

      <SettingsCard title="跟随系统" desc="开启后使用 Windows 系统强调色，忽略上面的自定义颜色。">
        <Toggle
          checked={theme.followSystem}
          disabled={busy}
          onChange={(enabled) => void setFollow(enabled)}
          label="跟随系统强调色"
        />
        <div className="field-hint">
          当前使用：{theme.followSystem ? 'Windows 系统强调色' : '自定义强调色'}。
        </div>
      </SettingsCard>
    </div>
  )
}