// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { Clock, Play, Plus, Trash2 } from 'lucide-react'
import type { ReactNode } from 'react'
import { useCallback, useEffect, useMemo, useState } from 'react'
import { invoke } from '@/bridge/client'
import type { ChatModelDto, ScheduledTaskLogDto, TaskDto, TaskInputDto } from '@/bridge/contracts'
import { useAppStore } from '@/stores/appStore'
import { useSessionStore } from '@/stores/sessionStore'
import { useToastStore } from '@/stores/toastStore'
import { Dialog } from '@/ui/Dialog'
import { errorMessage, ConfirmDeleteDialog, SettingsCard, SettingsEmpty, SettingsError, Toggle } from '../shared/SettingsShared'

interface TasksListPayload {
  tasks: TaskDto[]
  logs: ScheduledTaskLogDto[]
}

interface LlmListPayload {
  enabledModels: ChatModelDto[]
}

const WEEKDAYS = ['日', '一', '二', '三', '四', '五', '六']

function toInput(task: TaskDto | null): TaskInputDto {
  if (task) {
    return {
      id: task.id,
      name: task.name,
      content: task.content,
      enabled: task.enabled,
      kind: task.kind,
      onceDate: task.onceDate,
      timeOfDay: task.timeOfDay,
      weekdays: [...task.weekdays],
      dayOfMonth: task.dayOfMonth,
      intervalMinutes: task.intervalMinutes,
      sessionId: task.sessionId,
      workspacePath: task.workspacePath,
      modelKey: task.modelKey,
    }
  }

  return {
    name: '新任务',
    content: '',
    enabled: true,
    kind: 'daily',
    timeOfDay: '09:00',
    weekdays: [],
    dayOfMonth: 1,
    intervalMinutes: 60,
  }
}

/** 卡片底部左侧的调度方式摘要。 */
function scheduleText(task: TaskDto): string {
  switch (task.kind) {
    case 'once':
      return `单次 ${task.onceDate ?? ''} ${task.timeOfDay ?? '09:00'}`.trim()
    case 'daily':
      return `每天 ${task.timeOfDay ?? '09:00'}`
    case 'weekly': {
      const days = task.weekdays.length
        ? task.weekdays.map((day) => `周${WEEKDAYS[day] ?? ''}`).join('、')
        : '未选星期'
      return `${days} ${task.timeOfDay ?? '09:00'}`
    }
    case 'monthly':
      return `每月 ${task.dayOfMonth ?? 1} 日 ${task.timeOfDay ?? '09:00'}`
    case 'interval':
      return `每 ${task.intervalMinutes} 分钟`
    default:
      return task.kind
  }
}

/** 弹窗内的分组标题：把任务、调度、投递分开，避免字段从头到尾挤成一列。 */
function FormSection({ title, children }: { title: string; children: ReactNode }) {
  return (
    <section className="flex flex-col gap-3">
      <h3 className="m-0 text-[11.5px] font-[650] tracking-[0.1em] text-text-3">{title}</h3>
      {children}
    </section>
  )
}

/** 卡片底部右侧的下次执行时间。 */
function nextRunText(task: TaskDto): string {
  if (!task.enabled) return '已停用'
  if (!task.nextRunAt) return '待调度'
  const next = new Date(task.nextRunAt)
  if (Number.isNaN(next.getTime())) return '待调度'
  return `下次 ${next.toLocaleString('zh-CN', {
    month: 'numeric',
    day: 'numeric',
    hour: '2-digit',
    minute: '2-digit',
  })}`
}

export function TasksSettings({ view = 'tasks' }: { view?: 'tasks' | 'history' }) {
  const pushToast = useToastStore((state) => state.push)
  const workspaces = useAppStore((state) => state.workspaces)
  const allSessions = useSessionStore((state) => state.sessions)
  const [data, setData] = useState<TasksListPayload | null>(null)
  const [models, setModels] = useState<ChatModelDto[]>([])
  const [editing, setEditing] = useState<TaskInputDto | null>(null)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [confirmDelete, setConfirmDelete] = useState(false)

  const load = useCallback(async () => {
    try {
      const payload = await invoke<TasksListPayload>('settings.tasks.list')
      setData(payload)
      setError(null)
    } catch (loadError) {
      setError(`读取定时任务失败：${errorMessage(loadError)}`)
    }
  }, [])

  const loadModels = useCallback(async () => {
    try {
      const payload = await invoke<LlmListPayload>('settings.llm.list')
      setModels(payload.enabledModels)
    } catch {
      setModels([])
    }
  }, [])

  useEffect(() => {
    void load()
    void loadModels()
  }, [load, loadModels])

  const workspaceName = (path: string) =>
    workspaces.find((item) => item.path === path)?.name ?? path

  // 子代理会话属于父会话的内部执行细节，不作为任务的投递目标
  const targetSessions = useMemo(
    () => allSessions.filter((session) => !session.parentSessionId),
    [allSessions],
  )
  const sessionName = (id: string) => targetSessions.find((item) => item.id === id)?.title ?? id

  const modelName = (key: string) => {
    const model = models.find((item) => item.key === key)
    return model ? model.name || model.modelId : key
  }

  const openNew = () => {
    setEditing(toInput(null))
    setError(null)
  }

  const openEdit = (task: TaskDto) => {
    setEditing(toInput(task))
    setError(null)
  }

  const closeEditor = () => {
    setEditing(null)
    setConfirmDelete(false)
  }

  const save = async () => {
    if (!editing) return
    // 间隔输入允许清空后再输入，保存时才校验，避免输入过程被强行填回 60
    if (editing.kind === 'interval' && editing.intervalMinutes < 1) {
      setError('间隔至少要 1 分钟')
      return
    }
    setBusy(true)
    setError(null)
    try {
      await invoke<TaskDto>('settings.tasks.save', editing)
      await load()
      closeEditor()
      pushToast({ level: 'success', text: '已保存定时任务' })
    } catch (saveError) {
      setError(`保存失败：${errorMessage(saveError)}`)
    } finally {
      setBusy(false)
    }
  }

  const remove = async () => {
    if (!editing?.id) return
    setBusy(true)
    try {
      await invoke('settings.tasks.delete', { id: editing.id })
      await load()
      closeEditor()
      pushToast({ level: 'success', text: '已删除定时任务' })
    } catch (deleteError) {
      setError(`删除失败：${errorMessage(deleteError)}`)
    } finally {
      setBusy(false)
    }
  }

  const runNow = async () => {
    if (!editing?.id) return
    try {
      await invoke('settings.tasks.runNow', { id: editing.id })
      pushToast({ level: 'info', text: '已触发一次任务' })
      await load()
    } catch (runError) {
      setError(`执行失败：${errorMessage(runError)}`)
    }
  }

  const toggleEnabled = async (task: TaskDto) => {
    try {
      const updated = await invoke<TaskDto>('settings.tasks.setEnabled', {
        id: task.id,
        enabled: !task.enabled,
      })
      if (!updated) {
        await load()
        return
      }
      setData((current) =>
        current
          ? { ...current, tasks: current.tasks.map((item) => (item.id === updated.id ? updated : item)) }
          : current,
      )
    } catch (toggleError) {
      setError(`切换任务状态失败：${errorMessage(toggleError)}`)
    }
  }

  const clearLogs = async () => {
    try {
      await invoke('settings.tasks.clearLogs')
      setData((current) => (current ? { ...current, logs: [] } : current))
    } catch (clearError) {
      setError(`清空日志失败：${errorMessage(clearError)}`)
    }
  }

  const update = (patch: Partial<TaskInputDto>) => {
    if (editing) setEditing({ ...editing, ...patch })
  }

  return (
    <div className="settings-stack">
      <SettingsError message={error} />

      {view === 'tasks' ? (
        <>
          <div className="settings-toolbar flex items-center justify-between gap-3">
            <span className="settings-toolbar-info text-[12.5px] text-text-3">共 {data?.tasks.length ?? 0} 个任务</span>
            <button type="button" className="btn btn-sm btn-primary" onClick={openNew}>
              <Plus size={13} /> 新增任务
            </button>
          </div>

          {!data ? (
            <SettingsEmpty>正在读取定时任务…</SettingsEmpty>
          ) : data.tasks.length === 0 ? (
            <SettingsEmpty>还没有定时任务；点击右上角「新增任务」，到点后桌宠会按内容发起一轮对话。</SettingsEmpty>
          ) : (
            <div className="task-list flex flex-col gap-2.5">
              {data.tasks.map((task) => (
                <article
                  className="task-card group/card relative rounded-md border border-line bg-surface-2 transition-[background-color,border-color] duration-[120ms] ease-[ease] hover:border-line-strong hover:bg-surface-hover"
                  data-enabled={task.enabled.toString()}
                  key={task.id}
                >
                  <button
                    type="button"
                    className="task-card-main flex w-full flex-col gap-2 rounded-[inherit] border-0 bg-transparent p-3.5 text-left text-inherit group-data-[enabled=false]/card:opacity-[0.62] focus-visible:outline-2 focus-visible:-outline-offset-2 focus-visible:outline-accent"
                    onClick={() => openEdit(task)}
                  >
                    <span className="task-card-title overflow-hidden pr-11 text-[13.5px] font-[650] text-ellipsis whitespace-nowrap text-text-1">
                      {task.name}
                    </span>
                    <span className="task-card-content line-clamp-2 text-[12.5px] leading-[1.6] text-text-2">
                      {task.content || '没有填写任务内容'}
                    </span>
                    {task.sessionId || task.workspacePath || task.modelKey ? (
                      <span className="task-card-meta flex flex-wrap gap-x-3 gap-y-1 text-[11.5px] text-text-3">
                        {task.sessionId ? <span>会话 · {sessionName(task.sessionId)}</span> : null}
                        {task.workspacePath ? <span>工作区 · {workspaceName(task.workspacePath)}</span> : null}
                        {task.modelKey ? <span>模型 · {modelName(task.modelKey)}</span> : null}
                      </span>
                    ) : null}
                    <span className="task-card-foot flex items-center justify-between gap-2.5 border-t border-line pt-[9px] text-[11.5px] text-text-3">
                      <span className="task-card-schedule inline-flex min-w-0 items-center gap-[5px] overflow-hidden text-ellipsis whitespace-nowrap">
                        <Clock size={12} />
                        {scheduleText(task)}
                      </span>
                      <span className="task-card-next flex-none">{nextRunText(task)}</span>
                    </span>
                  </button>
                  <label className="task-card-switch absolute top-3 right-3 inline-flex cursor-pointer" title={task.enabled ? '停用任务' : '启用任务'}>
                    <input
                      className="peer absolute h-0 w-0 opacity-0"
                      type="checkbox"
                      checked={task.enabled}
                      aria-label={task.enabled ? '停用任务' : '启用任务'}
                      onChange={() => void toggleEnabled(task)}
                    />
                    <span
                      className="task-card-switch-track relative h-[18px] w-8 rounded-full border border-line bg-surface-3 transition-[background-color,border-color] duration-[120ms] ease-[ease] after:absolute after:top-[2px] after:left-[2px] after:h-3 after:w-3 after:rounded-full after:bg-text-2 after:transition-[transform,background-color] after:duration-[120ms] after:ease-[ease] after:content-[''] peer-checked:border-accent peer-checked:bg-accent-soft peer-checked:after:translate-x-[14px] peer-checked:after:bg-accent peer-focus-visible:outline-2 peer-focus-visible:outline-offset-2 peer-focus-visible:outline-accent"
                      aria-hidden="true"
                    />
                  </label>
                </article>
              ))}
            </div>
          )}
        </>
      ) : (
        <SettingsCard
          title="执行日志"
          desc="最近的任务触发与执行结果。"
          actions={
            <button type="button" className="btn btn-sm btn-ghost" onClick={() => void clearLogs()}>
              清空日志
            </button>
          }
        >
          {data?.logs.length === 0 ? (
            <SettingsEmpty>还没有日志。</SettingsEmpty>
          ) : (
            <div className="settings-log flex max-h-[220px] flex-col gap-[3px] overflow-y-auto text-[11.5px]">
              {data?.logs.map((log, index) => (
                <div
                  className="settings-log-line flex items-start gap-1.5 px-0.5 py-[3px] leading-[1.5] text-text-2 [word-break:break-word] data-[error=true]:text-danger"
                  data-error={log.isError.toString()}
                  key={`${index}-${log.text}`}
                >
                  <Clock size={12} />
                  <span>{log.text}</span>
                </div>
              ))}
            </div>
          )}
        </SettingsCard>
      )}

      <Dialog
        open={editing !== null}
        onOpenChange={(open) => {
          if (!open) closeEditor()
        }}
        title={editing?.id ? '编辑定时任务' : '新建定时任务'}
        description="任务内容会作为提示词交给桌宠；启用后由调度器到点触发。"
        size="wide"
        footer={
          editing ? (
            <div className="flex w-full flex-col gap-2">
              <SettingsError message={error} />
              <div className="flex flex-wrap items-center justify-between gap-2">
                {editing.id ? (
                  <div className="flex items-center gap-2">
                    <button type="button" className="btn btn-sm btn-ghost" onClick={() => void runNow()}>
                      <Play size={13} /> 立即执行
                    </button>
                    <button type="button" className="btn btn-sm btn-danger" onClick={() => setConfirmDelete(true)}>
                      <Trash2 size={13} /> 删除
                    </button>
                  </div>
                ) : (
                  <span className="field-hint">保存后会按所选计划自动触发。</span>
                )}
                <div className="flex items-center gap-2">
                  <button type="button" className="btn btn-ghost" onClick={closeEditor}>
                    取消
                  </button>
                  <button type="button" className="btn btn-primary" disabled={busy} onClick={() => void save()}>
                    {busy ? '保存中…' : '保存'}
                  </button>
                </div>
              </div>
            </div>
          ) : null
        }
      >
        {editing ? (
          <div className="grid items-stretch gap-5 min-[900px]:grid-cols-[minmax(0,1fr)_340px]">
            <section className="flex min-h-[360px] flex-col gap-3">
              <h3 className="m-0 text-[11.5px] font-[650] tracking-[0.1em] text-text-3">任务内容</h3>
              <textarea
                id="task-content"
                className="textarea min-h-[300px] flex-1"
                placeholder="例如：提醒我起来喝水，并关心一下我的状态"
                value={editing.content}
                onChange={(event) => update({ content: event.target.value })}
              />
              <p className="field-hint">到点后作为提示词发给桌宠；写清目标、范围和期望结果，执行会更稳定。</p>
            </section>

            <div className="flex min-w-0 flex-col gap-4">
              <div className="field">
                <label className="field-label" htmlFor="task-name">名称</label>
                <input
                  id="task-name"
                  className="input"
                  value={editing.name}
                  onChange={(event) => update({ name: event.target.value })}
                />
              </div>

              <FormSection title="调度">
                <div className="field">
                  <label className="field-label" htmlFor="task-kind">调度方式</label>
                  <select
                    id="task-kind"
                    className="select"
                    value={editing.kind}
                    onChange={(event) => {
                      const kind = event.target.value as TaskInputDto['kind']
                      const today = new Date()
                      const onceDate =
                        kind === 'once' && !editing.onceDate
                          ? `${today.getFullYear()}-${String(today.getMonth() + 1).padStart(2, '0')}-${String(today.getDate()).padStart(2, '0')}`
                          : editing.onceDate
                      update({
                        kind,
                        onceDate,
                        timeOfDay: editing.timeOfDay ?? '09:00',
                        intervalMinutes:
                          kind === 'interval' && !editing.intervalMinutes ? 60 : editing.intervalMinutes,
                      })
                    }}
                  >
                    <option value="once">单次</option>
                    <option value="daily">每日</option>
                    <option value="weekly">每周</option>
                    <option value="monthly">每月</option>
                    <option value="interval">固定间隔</option>
                  </select>
                </div>

                {editing.kind === 'once' ? (
                  <div className="grid grid-cols-2 gap-3">
                    <div className="field">
                      <label className="field-label" htmlFor="task-once-date">日期</label>
                      <input
                        id="task-once-date"
                        className="input"
                        type="date"
                        value={editing.onceDate ?? ''}
                        onChange={(event) => update({ onceDate: event.target.value })}
                      />
                    </div>
                    <div className="field">
                      <label className="field-label" htmlFor="task-once-time">时间</label>
                      <input
                        id="task-once-time"
                        className="input"
                        type="time"
                        value={editing.timeOfDay ?? '09:00'}
                        onChange={(event) => update({ timeOfDay: event.target.value })}
                      />
                    </div>
                  </div>
                ) : editing.kind === 'interval' ? (
                  <div className="field">
                    <label className="field-label" htmlFor="task-interval">间隔（分钟）</label>
                    <input
                      id="task-interval"
                      className="input"
                      type="number"
                      min={1}
                      max={43200}
                      value={editing.intervalMinutes || ''}
                      onChange={(event) =>
                        update({
                          intervalMinutes: event.target.value === '' ? 0 : Number(event.target.value),
                        })
                      }
                    />
                    <p className="field-hint">最小 1 分钟，最大 43200 分钟（30 天）。</p>
                  </div>
                ) : editing.kind === 'weekly' ? (
                  <>
                    <div className="field">
                      <label className="field-label" htmlFor="task-time">触发时间</label>
                      <input
                        id="task-time"
                        className="input"
                        type="time"
                        value={editing.timeOfDay ?? '09:00'}
                        onChange={(event) => update({ timeOfDay: event.target.value })}
                      />
                    </div>
                    <div className="field">
                      <div className="field-label">星期</div>
                      <div className="settings-weekdays flex flex-wrap gap-[5px]">
                        {WEEKDAYS.map((label, day) => (
                          <label
                            className="settings-weekday inline-flex items-center gap-1 rounded-xs border border-line bg-surface-1 px-2 py-1 text-[11.5px] text-text-2 has-[input:checked]:border-accent has-[input:checked]:text-text-1 [&>input]:[accent-color:var(--accent)]"
                            key={label}
                          >
                            <input
                              type="checkbox"
                              checked={editing.weekdays.includes(day)}
                              onChange={(event) =>
                                update({
                                  weekdays: event.target.checked
                                    ? [...editing.weekdays, day].sort()
                                    : editing.weekdays.filter((item) => item !== day),
                                })
                              }
                            />
                            <span>{label}</span>
                          </label>
                        ))}
                      </div>
                    </div>
                  </>
                ) : editing.kind === 'monthly' ? (
                  <>
                    <div className="grid grid-cols-2 gap-3">
                      <div className="field">
                        <label className="field-label" htmlFor="task-month-day">每月日期</label>
                        <input
                          id="task-month-day"
                          className="input"
                          type="number"
                          min={1}
                          max={31}
                          value={editing.dayOfMonth}
                          onChange={(event) =>
                            update({ dayOfMonth: Math.min(31, Math.max(1, Number(event.target.value) || 1)) })
                          }
                        />
                      </div>
                      <div className="field">
                        <label className="field-label" htmlFor="task-time">触发时间</label>
                        <input
                          id="task-time"
                          className="input"
                          type="time"
                          value={editing.timeOfDay ?? '09:00'}
                          onChange={(event) => update({ timeOfDay: event.target.value })}
                        />
                      </div>
                    </div>
                    <p className="field-hint">当月没有该日期时按当月最后一天执行。</p>
                  </>
                ) : (
                  <div className="field">
                    <label className="field-label" htmlFor="task-time">触发时间</label>
                    <input
                      id="task-time"
                      className="input"
                      type="time"
                      value={editing.timeOfDay ?? '09:00'}
                      onChange={(event) => update({ timeOfDay: event.target.value })}
                    />
                  </div>
                )}
              </FormSection>

              <FormSection title="投递">
                <div className="field">
                  <label className="field-label" htmlFor="task-session">投递会话</label>
                  <select
                    id="task-session"
                    className="select"
                    value={editing.sessionId ?? ''}
                    onChange={(event) =>
                      // 空字符串表示显式清空，宿主据此改回任务独立会话；
                      // 不能用 undefined（序列化时会被省略，宿主会当成“保持原值”）
                      update({ sessionId: event.target.value })
                    }
                  >
                    <option value="">不指定（使用任务独立会话）</option>
                    {editing.sessionId && !targetSessions.some((item) => item.id === editing.sessionId) ? (
                      <option value={editing.sessionId}>{editing.sessionId}（已失效）</option>
                    ) : null}
                    {targetSessions.map((item) => (
                      <option value={item.id} key={item.id}>
                        {item.title}{item.workspaceName ? ` · ${item.workspaceName}` : ''}
                      </option>
                    ))}
                  </select>
                </div>

                <div className="grid grid-cols-2 gap-3">
                  <div className="field">
                    <label className="field-label" htmlFor="task-workspace">投递工作区</label>
                    <select
                      id="task-workspace"
                      className="select"
                      value={editing.workspacePath ?? ''}
                      disabled={Boolean(editing.sessionId)}
                      onChange={(event) => update({ workspacePath: event.target.value || undefined })}
                    >
                      <option value="">不指定（默认分组）</option>
                      {editing.workspacePath && !workspaces.some((item) => item.path === editing.workspacePath) ? (
                        <option value={editing.workspacePath}>{editing.workspacePath}（已失效）</option>
                      ) : null}
                      {workspaces.map((item) => (
                        <option value={item.path} key={item.path}>{item.name}</option>
                      ))}
                    </select>
                  </div>
                  <div className="field">
                    <label className="field-label" htmlFor="task-model">对话模型</label>
                    <select
                      id="task-model"
                      className="select"
                      value={editing.modelKey ?? ''}
                      onChange={(event) =>
                        // 空字符串表示显式清空、沿用会话当前模型；不能用 undefined（序列化时会被省略，宿主会当成“保持原值”）
                        update({ modelKey: event.target.value })
                      }
                    >
                      <option value="">沿用会话当前模型</option>
                      {editing.modelKey && !models.some((item) => item.key === editing.modelKey) ? (
                        <option value={editing.modelKey}>{editing.modelKey}（已停用）</option>
                      ) : null}
                      {models.map((item) => (
                        <option value={item.key} key={item.key}>
                          {item.provider} · {item.name || item.modelId}
                        </option>
                      ))}
                    </select>
                  </div>
                </div>

                <p className="field-hint">
                  指定会话后任务结果直接写入该会话；留空则在所选工作区下创建同名独立会话。指定模型只作用于该任务，不改动全局默认模型。
                </p>
              </FormSection>

              <Toggle
                checked={editing.enabled}
                onChange={(enabled) => update({ enabled })}
                label="启用该任务"
              />
            </div>
          </div>
        ) : null}
      </Dialog>

      <ConfirmDeleteDialog
        open={confirmDelete}
        onOpenChange={setConfirmDelete}
        title="删除定时任务"
        description={`「${editing?.name ?? ''}」将从任务列表移除。`}
        busy={busy}
        onConfirm={() => void remove()}
      />
    </div>
  )
}
