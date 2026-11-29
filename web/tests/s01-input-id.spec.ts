/**
 * S01 第 1 步（判据）：点击发送时生成「本次输入」的编号，并随 Send 一起送到后端。
 *
 * 为什么这条不在 C# 侧：编号生成发生在浏览器（`crypto.randomUUID`），后端看不到。
 * 它又是判重的地基——少了或每次都变，同一句话重放就会变成两张单。
 *
 * 断言的是当前真实存在的行为，不是愿望：
 * - 每次点击生成一个非空 UUID；
 * - 两次不同输入不共用编号；
 * - 编号确实随 Send 的 payload 发出去（不是生成完丢在本地）。
 *
 * 已知边界（不在本条断言）：当前没有自动重发。所以「重试间保持不变」这半句
 * 在装置上不可观测——它要等「断线补发 + 输入级去重」两个前提成立后才验得了，
 * 见 docs/S系列-功能与验收.md §6.1 的 S01 缺口。
 */

import { beforeEach, describe, expect, it, vi } from 'vitest'
import { createPinia, setActivePinia } from 'pinia'

const invoke = vi.fn(async () => undefined)

// 收集 conn.on 注册的处理器：终态事件（ReceiveDone）会把 generating 置回 false，
// 不喂它的话第二次 send 会被「上一轮还在生成」挡住——那是真实行为，不是 bug。
const h = vi.hoisted(() => ({ handlers: {} as Record<string, (p: unknown) => void> }))

vi.mock('@microsoft/signalr', () => ({
  HubConnectionBuilder: class {
    withUrl() {
      return this
    }
    withAutomaticReconnect() {
      return this
    }
    build() {
      return {
        start: async () => undefined,
        stop: async () => undefined,
        on: (name: string, handler: (p: unknown) => void) => {
          h.handlers[name] = handler
        },
        onclose: () => undefined,
        onreconnecting: () => undefined,
        onreconnected: () => undefined,
        invoke,
      }
    }
  },
}))

vi.mock('element-plus', () => ({
  ElMessage: { error: vi.fn(), success: vi.fn(), warning: vi.fn(), info: vi.fn() },
}))

import { useAgentStore } from '@/stores/agent'

const uuid = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

function payloadOf(call: number) {
  return invoke.mock.calls[call]![1] as { conversationId: string | null; text: string; clientMessageId?: string }
}

beforeEach(() => {
  invoke.mockClear()
  h.handlers = {}
  setActivePinia(createPinia())
  localStorage.clear()
})

/** 让上一轮收尾：发一次 ReceiveDone，generating 才会归位。 */
function finishRun() {
  h.handlers['ReceiveDone']?.({ messageId: 'x', conversationId: 'c1', run: null })
}

describe('S01 点击生成编号', () => {
  it('每次发送生成一个非空编号并随 Send 发出', async () => {
    const store = useAgentStore()

    await store.send('  查一下 PO-1  ')

    expect(invoke).toHaveBeenCalledTimes(1)
    expect(invoke.mock.calls[0]![0]).toBe('Send')

    const payload = payloadOf(0)
    expect(payload.text).toBe('查一下 PO-1')
    expect(payload.clientMessageId).toMatch(uuid)
  })

  it('两次不同输入各自生成不同编号', async () => {
    const store = useAgentStore()

    await store.send('第一句')
    finishRun()
    await store.send('第二句')

    expect(invoke).toHaveBeenCalledTimes(2)
    const first = payloadOf(0).clientMessageId
    const second = payloadOf(1).clientMessageId

    expect(first).toMatch(uuid)
    expect(second).toMatch(uuid)
    expect(first).not.toBe(second)
  })

  it('空白输入不发送、也不消耗编号', async () => {
    const store = useAgentStore()

    await store.send('   ')

    expect(invoke).not.toHaveBeenCalled()
  })
})
