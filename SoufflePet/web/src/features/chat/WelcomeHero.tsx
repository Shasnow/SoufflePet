// SPDX-License-Identifier: GPL-3.0-or-later
// Copyright (C) 2026 Shasnow

import { Sparkles } from 'lucide-react'
import type { ChatSnapshotDto } from '@/bridge/contracts'
import { useAppStore } from '@/stores/appStore'
import { Composer } from './Composer'

export function WelcomeHero({ chat }: { chat: ChatSnapshotDto }) {
  const pet = useAppStore((state) => state.pet)

  return (
    <div className="flex min-h-0 flex-1 flex-col items-center justify-center overflow-y-auto px-4 pb-10 pt-6">
      <div className="welcome-mark">
        <Sparkles size={24} />
      </div>
      <div className="text-[26px] font-[680] tracking-[-0.01em] text-text-1">SoufflePet</div>
      <div className="mt-1 text-[14px] text-text-3">和{pet.name}说点什么</div>
      <div className="mt-6.5 w-full max-w-(--composer-max)">
        <Composer key={`composer-${chat.sessionId}`} chat={chat} hero />
        <div className="mt-2.5 text-center text-[11.5px] text-text-3">
          Enter 发送 · Shift + Enter 换行 · / 唤起命令与技能
        </div>
      </div>
    </div>
  )
}