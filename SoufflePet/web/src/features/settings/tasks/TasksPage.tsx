// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { navigate, TASKS_TABS, tasksRoute, type TasksTab } from '@/app/router'
import { PageTabs } from '@/ui/PageTabs'
import { TasksSettings } from './TasksSettings'

/** 自动化任务的独立页面（不再作为设置子页），用页内标签区分任务配置与执行记录。 */
export function TasksPage({ tab }: { tab: TasksTab }) {
  return (
    <div className="min-w-0 flex-1 overflow-y-auto p-6 @max-[719px]:p-4">
      <div className="mx-auto max-w-[760px]">
        <div className="mb-[18px]">
          <div className="text-[20px] font-[680] tracking-[-0.01em]">自动化</div>
          <div className="mt-1 text-[13px] leading-[1.6] text-text-3">
            配置定时任务，到点后由桌宠按任务内容发起一轮对话，并在执行历史里留下结果。
          </div>
        </div>

        <PageTabs
          label="自动化视图"
          tabs={TASKS_TABS}
          value={tab}
          onChange={(next) => navigate(tasksRoute(next))}
        >
          {/* 始终复用同一个 TasksSettings，切换标签时保留正在编辑的任务草稿 */}
          <TasksSettings view={tab} />
        </PageTabs>
      </div>
    </div>
  )
}
