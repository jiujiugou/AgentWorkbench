<script setup lang="ts">
/**
 * 链级追溯：一次跨系统动作走过哪几步、停在哪、怎么收的场。
 *
 * 为什么独立成页：判据⑥「换一个体系，底座 diff 为空」要看的是一条完整的链，
 * 而动作追溯页只列单条动作——多步链在那里被拆成几行，看不出顺序与收场。
 *
 * 这一层是**只读索引**，不是判据：链表只写不读，编排与收场都不靠它决定下一步。
 * 每步的五字段仍按 requestId 去动作详情看——点进去才是真正的证据。
 */
import { onMounted, ref } from 'vue'
import { useRouter } from 'vue-router'
import { RefreshRight } from '@element-plus/icons-vue'
import { ElMessage } from 'element-plus'
import {
  actionsApi,
  type FlowSummary,
  type FlowDetail,
} from '@/api/actions'

const router = useRouter()
const rows = ref<FlowSummary[]>([])
const detail = ref<FlowDetail | null>(null)
const loading = ref(false)
const settling = ref(false)

function fmtTime(iso: string): string {
  const d = new Date(iso)
  return Number.isNaN(d.getTime()) ? iso : d.toLocaleString()
}

function stateLabel(s: string): string {
  const map: Record<string, string> = {
    flow_completed: '已完成',
    flow_suspended: '挂起等人',
    flow_failed: '失败',
    flow_compensated: '已抵消',
    flow_settled: '已收场',
  }
  return map[s] ?? s
}

function stateType(s: string): 'success' | 'warning' | 'danger' | 'info' {
  if (s === 'flow_completed') return 'success'
  if (s === 'flow_failed') return 'danger'
  if (s === 'flow_suspended') return 'warning'
  return 'info'
}

async function refresh(): Promise<void> {
  loading.value = true
  try {
    rows.value = await actionsApi.flows()
    // 刷新后仍选中刚才那一次运行（按链实例号）：收场后要能看到决定变了，而不是被打回列表。
    // 初次进来则默认选第一条——列表只有聚合信息，不展开就看不到任何步骤。
    const keep = detail.value && rows.value.find((r) => r.chainId === detail.value!.chainId)
    await open(keep ? detail.value!.chainId : (rows.value[0]?.chainId ?? ''))
  } catch (e) {
    rows.value = []
    throw e
  } finally {
    loading.value = false
  }
}

async function open(chainId: string): Promise<void> {
  if (!chainId) {
    detail.value = null
    return
  }
  try {
    detail.value = await actionsApi.flow(chainId)
  } catch (e) {
    detail.value = null
    throw e
  }
}

async function settle(): Promise<void> {
  if (!detail.value) return
  settling.value = true
  try {
    const result = await actionsApi.settleFlow(detail.value.chainId)
    ElMessage.success(`收场决定：${result.decision}`)
    await refresh()
  } catch (e) {
    ElMessage.error(`收场失败：${(e as Error).message}`)
  } finally {
    settling.value = false
  }
}

function drill(requestId: string): void {
  void router.push({ name: 'action-detail', params: { requestId } })
}

onMounted(() => {
  refresh().catch(() => {
    /* 错误由全局 401 钩子或空态体现 */
  })
})
</script>

<template>
  <div class="fl-page">
    <header class="fl-head">
      <div>
        <h1 class="fl-title">链级追溯</h1>
        <p class="fl-sub">
          一条链走过哪几步、停在哪、怎么收的场。<strong>这一层只是索引</strong>——
          每一步「谁批的、依据哪条规则、对方变成什么」点进去看动作详情。
        </p>
      </div>
      <el-button :icon="RefreshRight" :loading="loading" @click="refresh">刷新</el-button>
    </header>

    <el-table v-loading="loading" :data="rows" class="fl-table" row-key="chainId" highlight-current-row @row-click="(r: FlowSummary) => open(r.chainId)">
      <el-table-column label="链实例号" min-width="260">
        <template #default="{ row }"><code class="fl-flowid">{{ row.chainId }}</code></template>
      </el-table-column>
      <el-table-column label="流程号" min-width="200">
        <template #default="{ row }"><code class="fl-flowid">{{ row.flowId }}</code></template>
      </el-table-column>
      <el-table-column label="状态" width="120">
        <template #default="{ row }">
          <el-tag size="small" :type="stateType(row.state)">{{ stateLabel(row.state) }}</el-tag>
        </template>
      </el-table-column>
      <el-table-column label="收场决定" width="140">
        <template #default="{ row }">
          <span v-if="row.settlementDecision" class="fl-decision">{{ row.settlementDecision }}</span>
          <span v-else class="fl-weak">未收场</span>
        </template>
      </el-table-column>
      <el-table-column label="步数" width="70">
        <template #default="{ row }">{{ row.stepCount }}</template>
      </el-table-column>
      <el-table-column label="时间" width="180">
        <template #default="{ row }"><span class="fl-time">{{ fmtTime(row.at) }}</span></template>
      </el-table-column>
      <template #empty><el-empty description="还没有链级记录。多步动作链跑过之后会出现在这里。" /></template>
    </el-table>

    <section v-if="detail" class="fl-detail">
      <div class="fl-detail-head">
        <div>
          <h2 class="fl-detail-title">流程明细</h2>
          <code class="fl-flowid">{{ detail.flowId }}</code>
          <span class="fl-weak"> · </span>
          <code class="fl-flowid" title="链实例号：这一次运行的身份">{{ detail.chainId }}</code>
        </div>
        <el-button
          v-if="detail.settlementDecision === null"
          type="primary"
          plain
          :loading="settling"
          @click="settle"
        >
          发起收场
        </el-button>
      </div>

      <p class="fl-note">收场只重建现场、按规则判定，补偿仍走五道闸，可能挂起等审批——点这里不是直接撤销。</p>

      <ol class="fl-steps">
        <li v-for="s in detail.steps" :key="s.index" class="fl-step">
          <span class="fl-step-idx">{{ s.index + 1 }}</span>
          <div class="fl-step-body">
            <div class="fl-step-line">
              <code class="fl-step-key">{{ s.actionKey }}</code>
              <el-tag size="small" :type="s.status === 'succeeded' ? 'success' : 'info'">{{ s.status }}</el-tag>
              <code v-if="s.externalId" class="fl-ext">{{ s.externalId }}</code>
            </div>
            <button class="fl-drill" @click="drill(s.requestId)">
              看这一步的五道闸门与审计 →
            </button>
          </div>
        </li>
      </ol>
      <p v-if="!detail.steps.length" class="fl-weak">这条链没有留下步骤明细。</p>
    </section>

    <p class="fl-foot">
      链表只写不读：编排和收场都不靠它决定下一步。真正的判据在每一步的动作审计里。
    </p>
  </div>
</template>

<style scoped>
.fl-page { max-width: 1120px; margin: 0 auto; padding: 28px 24px 48px; }
.fl-head { display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; margin-bottom: 18px; flex-wrap: wrap; }
.fl-title { margin: 0 0 6px; font-size: 22px; font-weight: 650; color: var(--aw-text); }
.fl-sub { margin: 0; max-width: 700px; font-size: 13px; line-height: 1.6; color: var(--aw-text); opacity: 0.72; }
.fl-table { border: 1px solid var(--aw-border); border-radius: var(--aw-radius-l); overflow: hidden; cursor: pointer; }
.fl-flowid, .fl-ext, .fl-step-key { font-family: ui-monospace, SFMono-Regular, Menlo, monospace; font-size: 12px; color: var(--aw-text); }
.fl-decision { font-size: 12.5px; color: var(--aw-primary); }
.fl-weak { color: var(--aw-text); opacity: 0.45; font-size: 12px; }
.fl-time { font-size: 12.5px; color: var(--aw-text); opacity: 0.75; }
.fl-detail { margin-top: 22px; padding: 20px 22px; border: 1px solid var(--aw-border); border-radius: var(--aw-radius-l); background: var(--aw-surface-2); }
.fl-detail-head { display: flex; align-items: center; justify-content: space-between; gap: 12px; }
.fl-detail-title { margin: 0 0 4px; font-size: 16px; font-weight: 600; color: var(--aw-text); }
.fl-note { margin: 12px 0 16px; font-size: 12px; color: var(--aw-text); opacity: 0.6; }
.fl-steps { list-style: none; margin: 0; padding: 0; display: flex; flex-direction: column; gap: 12px; }
.fl-step { display: flex; gap: 12px; align-items: flex-start; }
.fl-step-idx { flex: none; display: grid; place-items: center; width: 24px; height: 24px; border-radius: 50%; background: var(--aw-primary); color: #fff; font-size: 11.5px; font-weight: 600; }
.fl-step-body { display: flex; flex-direction: column; gap: 4px; min-width: 0; }
.fl-step-line { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
.fl-drill { align-self: flex-start; padding: 0; border: none; background: transparent; color: var(--aw-primary); font-family: inherit; font-size: 12px; cursor: pointer; }
.fl-drill:hover { text-decoration: underline; }
.fl-foot { margin: 14px 2px 0; font-size: 12px; color: var(--aw-text); opacity: 0.55; }
</style>
