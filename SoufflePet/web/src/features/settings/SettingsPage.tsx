// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import {
  ArrowLeft,
  Bot,
  Boxes,
  HardDriveDownload,
  Palette,
  SlidersHorizontal,
  Sparkles,
  UserRound,
} from 'lucide-react'
import { AppBackground } from '@/app/AppBackground'
import {
  chatRoute,
  navigate,
  SETTINGS_PANELS,
  settingsRoute,
  type PersonalizationTab,
  type SettingsPanel,
} from '@/app/router'
import { WindowControls, WindowDragRegion } from '@/app/WindowControls'
import { WindowEdges } from '@/app/WindowEdges'
import { useSessionStore } from '@/stores/sessionStore'
import { useThemeStore } from '@/stores/themeStore'
import { AppearanceSettings } from './appearance/AppearanceSettings'
import { GeneralSettings } from './general/GeneralSettings'
import { LlmSettings } from './llm/LlmSettings'
import { ModelsSettings } from './models/ModelsSettings'
import { PersonalizationSettings } from './personalization/PersonalizationSettings'
import { DataTransferSettings } from './transfer/DataTransferSettings'

const DESCRIPTIONS: Record<SettingsPanel, string> = {
  personalization: '桌宠的称呼、人设提示词与长期记忆：名称会同步到侧栏、窗口标题与输入提示。',
  llm: '按提供商配置接口与密钥，勾选要启用的模型。',
  models: '导入、切换或移除 Live2D 桌宠模型。',
  appearance: '强调色、预设与“跟随系统”由 OKLCH token 驱动。',
  general: '调整未在其他面板或托盘菜单提供的对话与 AI 参数；修改后即时生效。',
  transfer: '将全部数据打包带走，或从另一台电脑导出的备份完整恢复。',
}

/** 对话模型页的模型表格需要更宽的内容区，其余面板维持原宽度。 */
const CONTENT_WIDTH: Record<SettingsPanel, string> = {
  personalization: 'max-w-[760px]',
  llm: 'max-w-[1080px]',
  models: 'max-w-[760px]',
  appearance: 'max-w-[760px]',
  general: 'max-w-[760px]',
  transfer: 'max-w-[760px]',
}

const PANEL_ICONS: Record<SettingsPanel, typeof Sparkles> = {
  personalization: UserRound,
  llm: Bot,
  models: Boxes,
  appearance: Palette,
  general: SlidersHorizontal,
  transfer: HardDriveDownload,
}

function PanelBody({ panel }: { panel: Exclude<SettingsPanel, 'personalization'> }) {
  switch (panel) {
    case 'llm':
      return <LlmSettings />
    case 'models':
      return <ModelsSettings />
    case 'appearance':
      return <AppearanceSettings />
    case 'general':
      return <GeneralSettings />
    case 'transfer':
      return <DataTransferSettings />
    default:
      return null
  }
}

/**
 * 设置是独立的二级页面：不套主界面外壳，自带顶栏（左上角返回主页面）与分类导航，
 * 页面外壳继续复用 .app-shell，让容器查询断点与壁纸透明规则和主界面保持一致。
 */
export function SettingsPage({ panel, tab }: { panel: SettingsPanel; tab?: PersonalizationTab }) {
  const meta = SETTINGS_PANELS.find((item) => item.id === panel)
  const activeId = useSessionStore((state) => state.activeId)
  const wallpaperActive = useThemeStore(
    (state) => state.theme.backgroundType !== 'none' && Boolean(state.theme.backgroundUrl),
  )

  return (
    <div className="app-shell" data-wallpaper={wallpaperActive ? 'true' : 'false'}>
      <AppBackground />
      <header
        className={`flex h-(--topbar-h) flex-none items-center gap-2 border-b border-line pl-2.5 pr-1.5 select-none ${wallpaperActive ? 'app-topbar-wallpaper' : 'bg-surface-0'}`}
      >
        <button
          type="button"
          className="inline-flex h-8 flex-none items-center gap-1.5 rounded-sm border-0 bg-transparent px-2 text-[13px] text-text-2 transition-colors duration-[120ms] ease-[ease] hover:bg-surface-2 hover:text-text-1"
          aria-label="返回主页面"
          title="返回主页面"
          data-no-drag
          onClick={() => navigate(chatRoute(activeId ?? undefined))}
        >
          <ArrowLeft size={17} />
          <span>返回</span>
        </button>
        <WindowDragRegion className="flex h-full min-w-0 flex-1 items-center gap-2">
          <span className="text-[14px] font-[650] tracking-[0.01em] text-text-1">设置</span>
        </WindowDragRegion>
        <WindowControls />
      </header>
      <div
        className={`relative flex min-h-0 flex-1 @max-[719px]:flex-col ${wallpaperActive ? 'app-main-wallpaper' : 'bg-surface-1'}`}
      >
        <nav
          className="w-47.5 flex-none overflow-y-auto border-r border-line px-3 py-5 @max-[719px]:flex @max-[719px]:w-full @max-[719px]:gap-1.5 @max-[719px]:overflow-x-auto @max-[719px]:border-r-0 @max-[719px]:border-b @max-[719px]:px-3 @max-[719px]:py-2.5"
          aria-label="设置分类"
        >
          {SETTINGS_PANELS.map((item) => {
            const Icon = PANEL_ICONS[item.id]
            return (
              <button
                key={item.id}
                type="button"
                className="nav-item @max-[719px]:w-auto @max-[719px]:flex-none"
                data-active={item.id === panel ? 'true' : 'false'}
                onClick={() => navigate(settingsRoute(item.id))}
              >
                <Icon size={17} className="h-4.5 w-4.5 flex-none" />
                <span className="nav-label">{item.label}</span>
              </button>
            )
          })}
        </nav>
        {/* 仅右侧内容区按分类重挂载并播放入场过渡，顶栏、分类导航与壁纸保持稳定 */}
        <div key={panel} className="page-frame min-w-0 flex-1 overflow-y-auto p-6 @max-[719px]:p-4">
          <div className={`mx-auto ${CONTENT_WIDTH[panel]}`}>
            <div className="mb-4.5">
              <div className="text-[20px] font-[680] tracking-[-0.01em]">{meta?.label ?? '设置'}</div>
              <div className="mt-1 text-[13px] leading-[1.6] text-text-3">{DESCRIPTIONS[panel]}</div>
            </div>
            {panel === 'personalization' ? (
              <PersonalizationSettings tab={tab ?? 'persona'} />
            ) : (
              <PanelBody panel={panel} />
            )}
          </div>
        </div>
      </div>
      <WindowEdges />
    </div>
  )
}
