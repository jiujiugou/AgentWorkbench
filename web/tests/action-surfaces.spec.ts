/**
 * 渲染层断言：动作层三块「补出来的界面」画出来的是什么。
 *
 * 为什么需要：后端有端点不等于界面接对了。三个失效形态各自会骗人——
 * - 目录把 risk 显示成「放行/拒绝」的依据 → 读的人以为高风险就自动被拦；
 * - 托管页把「已经碰过、判不出」画成「等你批准」→ 读的人以为外部零调用；
 * - 链追溯把索引当成判据 → 读的人以为链状态就是动作成没成的证明。
 *
 * 这里 mount 真组件，断言文本，不只是类型检查。
 */
import { mount } from '@vue/test-utils'
import ElementPlus from 'element-plus'
import { createMemoryHistory, createRouter } from 'vue-router'
import { describe, expect, it, vi } from 'vitest'

import ActionCatalogView from '@/views/ActionCatalogView.vue'
import EscrowView from '@/views/EscrowView.vue'
import FlowTraceView from '@/views/FlowTraceView.vue'
import { actionsApi, type ActionCatalogSet, type EscrowedAction, type FlowSummary, type FlowDetail } from '@/api/actions'

function catalogSet(): ActionCatalogSet {
  return {
    name: 'DolibarrActionSet',
    specs: [
      {
        actionKey: 'purchase_order.create',
        displayName: '创建采购单',
        description: '在对方系统创建采购单',
        primitive: 'Submit',
        sideEffecting: true,
        requiresApproval: true,
        riskLevel: 'high',
        version: '1',
        recallMode: 'manual_only',
        queryKey: 'purchase_order.get',
        beforeImageQueryKey: null,
        beforeImageAbsent: true,
        hasPolicyBasis: true,
      },
    ],
  }
}

function escrowRow(): EscrowedAction {
  return {
    requestId: 'req-1',
    actionKey: 'purchase_order.create',
    displayName: '创建采购单',
    subject: 'wang',
    code: 'external_unknown',
    externalId: null,
    recallMode: 'manual_only',
    actionSet: 'Dolibarr',
    arguments: {},
    at: '2026-12-11T09:00:00Z',
    outcomes: ['accepted', 'handed_off'],
  }
}

function flowRow(): FlowSummary {
  return {
    chainId: 'chain-run-1',
    flowId: 'hr.department.provision',
    state: 'flow_failed',
    settlementDecision: null,
    at: '2026-12-11T09:00:00Z',
    stepCount: 2,
  }
}

function flowDetail(): FlowDetail {
  return {
    ...flowRow(),
    steps: [
      { index: 0, actionKey: 'department.create', requestId: 'req-a', status: 'succeeded', externalId: 'hr-1' },
      { index: 1, actionKey: 'supplier.create', requestId: 'req-b', status: 'failed', externalId: null },
    ],
  }
}

function stubs() {
  // 装真 ElementPlus：el-table-column 的默认插槽由它注入 row，stub 掉就拿不到行数据。
  // 只 stub 图标（断言的是文本与结构，不是图标）。
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/', component: { template: '<div />' } }],
  })
  return {
    global: {
      plugins: [ElementPlus, router],
      stubs: {
        'el-icon': true,
        Collection: true,
        Connection: true,
        WarningFilled: true,
        RefreshRight: true,
        Search: true,
      },
    },
  }
}

describe('动作目录页', () => {
  it('test_risk_is_display_only_not_a_decision', async () => {
    vi.spyOn(actionsApi, 'catalog').mockResolvedValue([catalogSet()])
    const wrapper = mount(ActionCatalogView, stubs())
    await new Promise((r) => setTimeout(r, 0))
    await wrapper.vm.$nextTick()

    expect(wrapper.text()).toContain('不决定是否放行')
    expect(wrapper.text()).toContain('创建采购单')
    expect(wrapper.text()).toContain('需人工')
  })
})

describe('托管待处置页', () => {
  it('test_escrow_is_not_shown_as_approval', async () => {
    vi.spyOn(actionsApi, 'escrowed').mockResolvedValue([escrowRow()])
    const wrapper = mount(EscrowView, stubs())
    await new Promise((r) => setTimeout(r, 0))
    await wrapper.vm.$nextTick()

    // 「已经碰过」必须在页面上说清，不能让人以为还没外呼
    expect(wrapper.text()).toContain('已经碰过对方系统')
    expect(wrapper.text()).not.toContain('批准前零外呼是这里')
    // 结束动作来自后端，界面不自己造一个「已收回」
    expect(wrapper.text()).toContain('接受现状')
    expect(wrapper.text()).toContain('转交处理')
  })
})

describe('链级追溯页', () => {
  it('test_chain_is_index_not_judgement', async () => {
    vi.spyOn(actionsApi, 'flows').mockResolvedValue([flowRow()])
    const flowSpy = vi.spyOn(actionsApi, 'flow').mockResolvedValue(flowDetail())
    const wrapper = mount(FlowTraceView, stubs())
    await new Promise((r) => setTimeout(r, 0))
    await wrapper.vm.$nextTick()

    expect(wrapper.text()).toContain('这一层只是索引')
    expect(wrapper.text()).toContain('流程号')
    // 一次运行的身份是链实例号：列表与明细都显示它，详情按它取（同流程第二次运行是另一行）
    expect(wrapper.text()).toContain('chain-run-1')
    expect(flowSpy).toHaveBeenCalledWith('chain-run-1')
    // 两步骤都要出现，且顺序由渲染给出
    const keys = wrapper.findAll('.fl-step-key').map((n) => n.text())
    expect(keys).toEqual(['department.create', 'supplier.create'])
  })
})
