// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { act, render, screen, waitFor } from '@testing-library/react'
import { beforeEach, describe, expect, it, vi } from 'vitest'
import type { SlashCommandDto } from '@/bridge/contracts'
import { invalidateSlashCommands, loadSlashCommands, useSlashCommands } from './slashCommands'

vi.mock('@/bridge/client', () => ({
  invoke: vi.fn(),
}))

import { invoke } from '@/bridge/client'

function command(name: string): SlashCommandDto {
  return {
    name,
    usage: `/${name}`,
    summary: name,
    description: name,
    argumentKind: 'none',
    aliases: [],
  }
}

function Probe() {
  const commands = useSlashCommands()
  return <div data-testid="names">{commands.map((item) => item.name).join(',')}</div>
}

describe('slash command catalog cache', () => {
  beforeEach(() => {
    vi.mocked(invoke).mockReset()
    invalidateSlashCommands()
  })

  it('reloads from host after invalidation', async () => {
    vi.mocked(invoke).mockResolvedValueOnce({ commands: [command('model')] })
    expect((await loadSlashCommands()).map((item) => item.name)).toEqual(['model'])

    vi.mocked(invoke).mockResolvedValueOnce({ commands: [command('model'), command('plan')] })
    expect((await loadSlashCommands()).map((item) => item.name)).toEqual(['model'])
    expect(invoke).toHaveBeenCalledTimes(1)

    invalidateSlashCommands()
    expect((await loadSlashCommands()).map((item) => item.name)).toEqual(['model', 'plan'])
    expect(invoke).toHaveBeenCalledTimes(2)
  })

  it('refreshes mounted hooks when plugins are enabled or disabled', async () => {
    vi.mocked(invoke).mockResolvedValueOnce({ commands: [command('model')] })
    render(<Probe />)
    await waitFor(() => expect(screen.getByTestId('names').textContent).toBe('model'))

    vi.mocked(invoke).mockResolvedValueOnce({ commands: [command('model'), command('plan')] })
    act(() => invalidateSlashCommands())
    await waitFor(() => expect(screen.getByTestId('names').textContent).toBe('model,plan'))
  })
})
