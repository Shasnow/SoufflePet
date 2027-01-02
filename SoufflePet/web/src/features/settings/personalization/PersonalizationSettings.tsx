// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { navigate, PERSONALIZATION_TABS, settingsRoute, type PersonalizationTab } from '@/app/router'
import { PageTabs } from '@/ui/PageTabs'
import { MemorySettings } from '../memory/MemorySettings'
import { PersonaSettings } from '../persona/PersonaSettings'

/** 人设与记忆合并后的个性化页面：用页内标签切换，标签写进路由以便刷新/后退保留。 */
export function PersonalizationSettings({ tab }: { tab: PersonalizationTab }) {
  return (
    <PageTabs
      label="个性化设置"
      tabs={PERSONALIZATION_TABS}
      value={tab}
      onChange={(next) => navigate(settingsRoute('personalization', next))}
    >
      {tab === 'persona' ? <PersonaSettings /> : null}
      {tab === 'memory' ? <MemorySettings /> : null}
    </PageTabs>
  )
}
