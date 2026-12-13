// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { useEffect, useMemo, useState } from 'react'
import { invoke } from '@/bridge/client'
import type { ConfigFieldDto, GeneralSettingsPayload } from '@/bridge/contracts'
import { useToastStore } from '@/stores/toastStore'
import { ConfigFields } from '../shared/ConfigFields'
import { errorMessage, SettingsCard, SettingsError } from '../shared/SettingsShared'

/** 把 fields[].value 抽成受控表单的初值。 */
function toValues(fields: ConfigFieldDto[]): Record<string, unknown> {
  const next: Record<string, unknown> = {}
  for (const field of fields) next[field.key] = field.value
  return next
}

export function GeneralSettings() {
  const pushToast = useToastStore((state) => state.push)
  const [payload, setPayload] = useState<GeneralSettingsPayload | null>(null)
  const [values, setValues] = useState<Record<string, unknown>>({})
  const [error, setError] = useState<string | null>(null)
  const [busy, setBusy] = useState(false)
  // 保存成功后递增，作为 ConfigFields 的 key 前缀强制重挂，清掉密码框的「显示明文」状态。
  const [formVersion, setFormVersion] = useState(0)

  useEffect(() => {
    let alive = true
    invoke<GeneralSettingsPayload>('settings.general.get')
      .then((data) => {
        if (!alive) return
        setPayload(data)
        setValues(toValues(data.fields))
      })
      .catch((loadError) => {
        if (alive) setError(`读取通用设置失败：${errorMessage(loadError)}`)
      })
    return () => {
      alive = false
    }
  }, [])

  const fieldMap = useMemo(
    () => new Map((payload?.fields ?? []).map((field) => [field.key, field])),
    [payload],
  )

  const update = (key: string, value: unknown) => {
    setValues((prev) => ({ ...prev, [key]: value }))
  }

  const save = async () => {
    setBusy(true)
    setError(null)
    try {
      const data = await invoke<GeneralSettingsPayload>('settings.general.save', { values })
      setPayload(data)
      setValues(toValues(data.fields))
      setFormVersion((version) => version + 1)
      pushToast({ level: 'success', text: '通用设置已保存' })
    } catch (saveError) {
      setError(`保存失败：${errorMessage(saveError)}`)
    } finally {
      setBusy(false)
    }
  }

  if (!payload) return <SettingsError message={error} />

  return (
    <div className="settings-stack">
      <SettingsError message={error} />

      {payload.groups.map((group, index) => {
        const fields = group.keys
          .map((key) => fieldMap.get(key))
          .filter((field): field is ConfigFieldDto => Boolean(field))
        return (
          <SettingsCard key={group.title} title={group.title}>
            <ConfigFields
              key={formVersion}
              fields={fields}
              values={values}
              onChange={update}
              idPrefix={`general-${formVersion}-${index}`}
            />
          </SettingsCard>
        )
      })}

      <div className="settings-actions">
        <button type="button" className="btn btn-primary" disabled={busy} onClick={() => void save()}>
          {busy ? '保存中…' : '保存通用设置'}
        </button>
      </div>
    </div>
  )
}
