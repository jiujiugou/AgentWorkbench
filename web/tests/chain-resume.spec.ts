/**
 * 链续跑已收归服务端（P17）：审批通过后由服务端用链级记录的同一组输入标识自动推进下一步，
 * 前端不再保留「续跑流程」按钮与复用旧 clientMessageId 重发的路径——
 * 输入级去重上线后，复用旧编号本身就会被服务端按 duplicate 拒绝。
 */
import { beforeEach, describe, expect, it, vi } from 'vitest'
import { createPinia, setActivePinia } from 'pinia'

const invoke = vi.fn(async () => undefined)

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

beforeEach(() => {
  invoke.mockClear()
  h.handlers = {}
  setActivePinia(createPinia())
  localStorage.clear()
})

describe('链续跑由服务端审批后自动完成', () => {
  it('前端 store 不再暴露客户端续跑入口', () => {
    const store = useAgentStore()
    expect('canResume' in store).toBe(false)
    expect('resumeLast' in store).toBe(false)
  })

  it('流程挂起也不产生额外的续跑请求', async () => {
    const store = useAgentStore()
    await store.send('跑流程')
    h.handlers['ReceiveConversation']?.({ conversationId: 'c1' })
    h.handlers['ReceiveTool']?.({
      messageId: 'm1',
      iteration: 0,
      name: 'run_action_flow',
      arguments: '{"flowId":"hr.department.provision"}',
      resultPreview: '{"state":"suspended","flowId":"hr.department.provision","code":"pending","steps":[]}',
      error: null,
    })
    h.handlers['ReceiveDone']?.({ messageId: 'm1', conversationId: 'c1', run: null })

    expect(invoke).toHaveBeenCalledTimes(1)
    expect(invoke.mock.calls[0]![0]).toBe('Send')
  })
})
