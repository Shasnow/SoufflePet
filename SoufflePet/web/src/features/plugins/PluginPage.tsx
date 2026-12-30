// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { useAppStore } from '@/stores/appStore'
import { chatRoute, navigate } from '@/app/router'
import { PluginUiSlot } from '@/features/chat/PluginUi'

function MissingPluginPage() {
  return (
    <div className="min-w-0 flex-1 overflow-y-auto p-6 @max-[719px]:p-4">
      <div className="mx-auto max-w-[760px]">
        <div className="rounded-md border border-line bg-surface-2 p-5">
          <div className="text-[15px] font-semibold text-text-1">插件页面不可用</div>
          <div className="mt-1 text-[13px] leading-[1.6] text-text-3">
            提供该页面的插件已停用、卸载或未加载。
          </div>
          <button type="button" className="btn btn-sm mt-3" onClick={() => navigate(chatRoute())}>
            返回对话
          </button>
        </div>
      </div>
    </div>
  )
}

/** 插件注册到左侧导航栏的页面：标题与说明来自插槽视图，主体复用插件 UI 声明式渲染。 */
export function PluginPage({ pluginId, pageId }: { pluginId: string; pageId: string }) {
  const entry = useAppStore((state) =>
    state.pluginUiSlots.find(
      (slot) => slot.slot === 'sidebar.page' && slot.pluginId === pluginId && slot.id === pageId,
    ),
  )

  if (!entry) return <MissingPluginPage />

  return (
    <div className="min-w-0 flex-1 overflow-y-auto p-6 @max-[719px]:p-4">
      <div className="mx-auto max-w-[760px]">
        <div className="mb-[18px]">
          <div className="text-[20px] font-[680] tracking-[-0.01em]">{entry.view.title ?? '插件页面'}</div>
          {entry.view.description ? (
            <div className="mt-1 text-[13px] leading-[1.6] text-text-3">{entry.view.description}</div>
          ) : null}
        </div>
        <PluginUiSlot entry={entry} variant="page" />
      </div>
    </div>
  )
}
