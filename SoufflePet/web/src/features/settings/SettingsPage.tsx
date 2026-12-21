// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { SETTINGS_PANELS, navigate, type SettingsPanel } from '@/app/router'
import { AppearanceSettings } from './appearance/AppearanceSettings'
import { GeneralSettings } from './general/GeneralSettings'
import { LlmSettings } from './llm/LlmSettings'
import { MemorySettings } from './memory/MemorySettings'
import { ModelsSettings } from './models/ModelsSettings'
import { PersonaSettings } from './persona/PersonaSettings'
import { DataTransferSettings } from './transfer/DataTransferSettings'

const DESCRIPTIONS: Record<SettingsPanel, string> = {
  persona: '桌宠的称呼与对话人设：名称会同步到侧栏、窗口标题与输入提示。',
  memory: '查看并编辑桌宠记住的事实，可增删改或清空；关闭后不再注入对话。',
  llm: '按提供商配置接口与密钥，勾选要启用的模型。',
  models: '导入、切换或移除 Live2D 桌宠模型。',
  appearance: '强调色、预设与“跟随系统”由 OKLCH token 驱动。',
  general: '调整未在其他面板或托盘菜单提供的对话与 AI 参数；修改后即时生效。',
  transfer: '将全部数据打包带走，或从另一台电脑导出的备份完整恢复。',
}

/** 对话模型页的模型表格需要更宽的内容区，其余面板维持原宽度。 */
const CONTENT_WIDTH: Record<SettingsPanel, string> = {
  persona: 'max-w-[760px]',
  memory: 'max-w-[760px]',
  llm: 'max-w-[1080px]',
  models: 'max-w-[760px]',
  appearance: 'max-w-[760px]',
  general: 'max-w-[760px]',
  transfer: 'max-w-[760px]',
}

function PanelBody({ panel }: { panel: SettingsPanel }) {
  switch (panel) {
    case 'persona':
      return <PersonaSettings />
    case 'memory':
      return <MemorySettings />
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

export function SettingsPage({ panel }: { panel: SettingsPanel }) {
  const meta = SETTINGS_PANELS.find((item) => item.id === panel)

  return (
    <div className="flex min-h-0 flex-1 @max-[719px]:flex-col">
      <nav
        className="w-47.5 flex-none overflow-y-auto border-r border-line px-3 py-5 @max-[719px]:flex @max-[719px]:w-full @max-[719px]:gap-1.5 @max-[719px]:overflow-x-auto @max-[719px]:border-r-0 @max-[719px]:border-b @max-[719px]:px-3 @max-[719px]:py-2.5"
        aria-label="设置分类"
      >
        <div className="px-2.5 pb-2.5 text-[11px] uppercase tracking-[0.08em] text-text-3 @max-[719px]:hidden">
          设置
        </div>
        {SETTINGS_PANELS.map((item) => (
          <button
            key={item.id}
            type="button"
            className="nav-item @max-[719px]:w-auto @max-[719px]:flex-none"
            data-active={item.id === panel ? 'true' : 'false'}
            onClick={() => navigate({ kind: 'settings', panel: item.id })}
          >
            <span className="nav-label">{item.label}</span>
          </button>
        ))}
      </nav>
      <div className="min-w-0 flex-1 overflow-y-auto p-6 @max-[719px]:p-4">
        <div className={`mx-auto ${CONTENT_WIDTH[panel]}`}>
          <div className="mb-4.5">
            <div className="text-[20px] font-[680] tracking-[-0.01em]">{meta?.label ?? '设置'}</div>
            <div className="mt-1 text-[13px] leading-[1.6] text-text-3">{DESCRIPTIONS[panel]}</div>
          </div>
          <PanelBody panel={panel} />
        </div>
      </div>
    </div>
  )
}
