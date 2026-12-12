// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { useCallback, useEffect, useRef, useState } from 'react'
import { invoke } from '@/bridge/client'
import { useToastStore } from '@/stores/toastStore'
import { errorMessage } from './SettingsShared'

/** 「名称列表 + 草稿编辑器」面板之间的差异点；读取、同步、保存、删除流程由 hook 统一。 */
interface NamedListEditorOptions<P, T> {
  listMethod: string
  items: (payload: P) => T[]
  nameOf: (item: T) => string
  /** 选中项 → 草稿；null 表示清空编辑器。 */
  sync: (item: T | null) => T | null
  create: (name: string) => T
  newNameBase: string
  newNameSeparator?: string
  saveMethod: string
  saveExtra?: (draft: T) => Record<string, unknown>
  /** 返回非空字符串表示输入有误：直接提示，不提交。 */
  validate?: () => string | null
  deleteMethod: string
  savedToast: string
  deletedToast: (name: string) => string
  loadError: string
  /** 草稿重建后的副作用：重置面板内的临时状态（多行文本、密钥可见性等）。 */
  onSync?: (item: T | null) => void
  /** 选中项不在列表里时保留当前草稿（新建 / 重命名后列表尚未刷新）。 */
  keepDraftOnMissing?: boolean
}

/**
 * 设置面板「左侧名称列表 + 右侧草稿编辑器」的通用状态机：列表读取与选中项回填、
 * 新建唯一名称、保存（带 previousName 用于改名）、删除与删除确认。
 */
export function useNamedListEditor<P, T>(options: NamedListEditorOptions<P, T>) {
  const pushToast = useToastStore((state) => state.push)
  const [data, setData] = useState<P | null>(null)
  const [selected, setSelected] = useState<string | null>(null)
  const [draft, setDraft] = useState<T | null>(null)
  const [originalName, setOriginalName] = useState<string | null>(null)
  const [creating, setCreating] = useState(false)
  const [busy, setBusy] = useState(false)
  const [error, setError] = useState<string | null>(null)
  const [confirmDelete, setConfirmDelete] = useState(false)

  // 选项对象每次渲染都是新的：放进 ref，让回调只依赖真正会变的 selected
  const config = useRef(options)
  config.current = options

  const load = useCallback(async (selectName?: string) => {
    const { listMethod, items, nameOf, loadError } = config.current
    try {
      const payload = await invoke<P>(listMethod)
      setData(payload)
      const list = items(payload)
      const exists = (name: string | null) => Boolean(name && list.some((item) => nameOf(item) === name))
      const next = exists(selectName ?? null)
        ? selectName!
        : exists(selected)
          ? selected
          : list.length > 0
            ? nameOf(list[0])
            : null
      setSelected(next)
      setError(null)
    } catch (loadErrorValue) {
      setError(`${loadError}：${errorMessage(loadErrorValue)}`)
    }
  }, [selected])

  useEffect(() => {
    void load()
    // 只在首次进入面板时加载；切换/保存后会显式刷新
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [])

  useEffect(() => {
    if (!data || creating) return
    const { items, nameOf, sync, onSync, keepDraftOnMissing } = config.current
    const item = selected ? items(data).find((entry) => nameOf(entry) === selected) ?? null : null
    if (!item && selected && keepDraftOnMissing) return

    setDraft(sync(item))
    setOriginalName(item ? nameOf(item) : null)
    onSync?.(item)
    // creating 是新建态：此时 selected 为 null，不能把刚填的草稿清掉
    // eslint-disable-next-line react-hooks/exhaustive-deps
  }, [data, selected, creating])

  const startNew = () => {
    const { items, nameOf, create, newNameBase, newNameSeparator = ' ', onSync } = config.current
    const list = data ? items(data) : []
    let name = newNameBase
    for (let index = 2; list.some((item) => nameOf(item) === name); index++) {
      name = `${newNameBase}${newNameSeparator}${index}`
    }

    setSelected(null)
    setOriginalName(null)
    setCreating(true)
    setDraft(create(name))
    setError(null)
    onSync?.(null)
  }

  const save = async () => {
    if (!draft) return
    const { saveMethod, saveExtra, validate, savedToast, nameOf } = config.current
    const invalid = validate?.()
    if (invalid) return setError(invalid)

    setBusy(true)
    setError(null)
    try {
      await invoke(saveMethod, { ...draft, ...(saveExtra?.(draft) ?? {}), previousName: originalName })
      setCreating(false)
      await load(nameOf(draft).trim())
      pushToast({ level: 'success', text: savedToast })
    } catch (saveError) {
      setError(`保存失败：${errorMessage(saveError)}`)
    } finally {
      setBusy(false)
    }
  }

  const remove = async () => {
    if (!selected) return
    const { deleteMethod, deletedToast } = config.current
    setBusy(true)
    try {
      await invoke(deleteMethod, { name: selected })
      setConfirmDelete(false)
      await load()
      pushToast({ level: 'success', text: deletedToast(selected) })
    } catch (deleteError) {
      setError(`删除失败：${errorMessage(deleteError)}`)
    } finally {
      setBusy(false)
    }
  }

  return {
    data,
    selected,
    setSelected,
    draft,
    setDraft,
    originalName,
    creating,
    setCreating,
    busy,
    error,
    setError,
    confirmDelete,
    setConfirmDelete,
    load,
    startNew,
    save,
    remove,
  }
}
