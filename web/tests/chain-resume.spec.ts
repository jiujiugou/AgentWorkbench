/**
 * 链续跑：审批完成后点「续跑流程」，必须复用**同一个 clientMessageId** 重发。
 *
 * 为什么单独验：流程请求号按 (会话, clientMessageId, flowId, 步序号) 派生。
 * 换新号就会派生新请求号、被当成一条全新的链从第一步重来——上一轮真跑踩过这个坑。
 * 这里验的是前端 store 把凭据留住并在续跑时原样带上；不是验模型、不是验闸门。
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

function payloadOf(call: number) {
  return invoke.mock.calls[call]![1] as {
    conversationId: string | null
    text: string
    clientMessageId?: string
  }
}

/** 模拟一次 run：收到会话号、run_action_flow 工具结果、终态收尾。 */
function runEndsWith(flowState: string) {
  h.handlers['ReceiveConversation']?.({ conversationId: 'c1' })
  h.handlers['ReceiveTool']?.({
    messageId: 'm1',
    iteration: 0,
    name: 'run_action_flow',
    arguments: '{"flowId":"hr.department.provision"}',
    resultPreview: `{"state":"${flowState}","flowId":"hr.department.provision","code":"pending","steps":[]}`,
    error: null,
  })
  h.handlers['ReceiveDone']?.({ messageId: 'm1', conversationId: 'c1', run: null })
}

beforeEach(() => {
  invoke.mockClear()
  h.handlers = {}
  setActivePinia(createPinia())
  localStorage.clear()
})

describe('链续跑复用同一次输入凭据', () => {
  it('停在中途时给出续跑入口，续跑复用同一 clientMessageId 与会话号', async () => {
    const store = useAgentStore()

    await store.send('帮我跑一下新部门开张这个跨系统流程')
    expect(store.canResume).toBe(false) // 还没跑完，不给入口
    runEndsWith('suspended')

    expect(store.canResume).toBe(true)
    const firstId = payloadOf(0).clientMessageId
    expect(firstId).toBeTruthy()

    await store.resumeLast()

    expect(invoke).toHaveBeenCalledTimes(2)
    const second = payloadOf(1)
    expect(second.clientMessageId).toBe(firstId)
    expect(second.conversationId).toBe('c1')
  })

  it('链走完后续跑入口消失', async () => {
    const store = useAgentStore()
    await store.send('跑流程')
    runEndsWith('suspended')
    expect(store.canResume).toBe(true)

    await store.resumeLast()
    // 第二次 run 的结果是 completed
    h.handlers['ReceiveTool']?.({
      messageId: 'm1',
      iteration: 0,
      name: 'run_action_flow',
      arguments: '{"flowId":"hr.department.provision"}',
      resultPreview: '{"state":"completed","flowId":"hr.department.provision","code":"ok","steps":[]}',
      error: null,
    })
    h.handlers['ReceiveDone']?.({ messageId: 'm1', conversationId: 'c1', run: null })

    // 直接看真实行为：最后一次工具结果是 completed，不应再给续跑入口。
    // 注意 canResume 取的是「最后一条 assistant 消息」的最后一个 run_action_flow 结果。
    expect(store.canResume).toBe(false)
  })
})
