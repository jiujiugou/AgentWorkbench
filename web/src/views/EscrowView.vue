<script setup lang="ts">
/**
 * 托管待处置：已经碰过（或可能碰过）对方系统、但系统判不出成没成的那批。
 *
 * 与待审批页的区别必须一眼可见：那边是「还没碰，等你批」，这边是「已经碰了，等你收场」。
 * 所以页头明写这一句，状态列也不叫「待审批」。
 *
 * 三个结束动作由后端 outcomes 给出（EscrowOutcomes.AllowedFor），前端不复制一份判断——
 * 界面自己决定「这个动作撤不撤得回来」等于把可回收性规则写了两遍。
 */
import { onMounted, ref } from 'vue'
import { RefreshRight } from '@element-plus/icons-vue'
import { ElMessage, ElMessageBox } from 'element-plus'
import { actionsApi, type EscrowedAction } from '@/api/actions'

const rows = ref<EscrowedAction[]>([])
const loading = ref(false)

const outcomeLabel: Record<string, string> = {
  reversed: '已收回',
  accepted: '接受现状',
  handed_off: '转交处理',
}

function labelOf(outcome: string): string {
  return outcomeLabel[outcome] ?? outcome
}

function fmtTime(iso: string): string {
  const d = new Date(iso)
  return Number.isNaN(d.getTime()) ? iso : d.toLocaleString()
}

async function refresh(): Promise<void> {
  loading.value = true
  try {
    rows.value = await actionsApi.escrowed()
  } catch (e) {
    rows.value = []
    throw e
  } finally {
    loading.value = false
  }
}

/** 结束一条托管。理由必填：它进审计，是「依据什么收场」那一格。 */
async function close(row: EscrowedAction, outcome: string): Promise<void> {
  let reason: string
  try {
    const answer = await ElMessageBox.prompt(
      `「${row.displayName}」记为「${labelOf(outcome)}」。这一步只在系统内留痕，不会向对方系统发出撤销——真的收回要你去对方系统里做。`,
      '结束托管 · 理由必填',
      {
        confirmButtonText: '确认结束',
        cancelButtonText: '取消',
        inputPlaceholder: '依据什么这么处理',
        inputValidator: (v: string) => (v.trim() ? true : '请写下依据'),
      },
    )
    reason = answer.value.trim()
  } catch {
    return
  }

  try {
    await actionsApi.closeEscrow(row.requestId, outcome, reason)
    ElMessage.success('已结束托管')
    await refresh()
  } catch (e) {
    ElMessage.error(`结束失败：${(e as Error).message}`)
  }
}

onMounted(() => {
  refresh().catch(() => {
    /* 错误由全局 401 钩子或空态体现 */
  })
})
</script>

<template>
  <div class="es-page">
    <header class="es-head">
      <div>
        <h1 class="es-title">托管待处置</h1>
        <p class="es-sub">
          这里的单子<strong>已经碰过对方系统</strong>，但超时或状态不明，系统判不出成没成。
          批准前零外呼是待审批页的事；这里是另一头——只查证、不重放，由人按对方系统的实际结果收场。
        </p>
      </div>
      <el-button :icon="RefreshRight" :loading="loading" @click="refresh">刷新</el-button>
    </header>

    <el-table v-loading="loading" :data="rows" class="es-table" row-key="requestId">
      <el-table-column label="动作" min-width="140">
        <template #default="{ row }">
          <div class="es-name">{{ row.displayName }}</div>
          <code class="es-key">{{ row.actionKey }}</code>
        </template>
      </el-table-column>

      <el-table-column label="判定码" width="130">
        <template #default="{ row }"><code class="es-code">{{ row.code }}</code></template>
      </el-table-column>

      <el-table-column label="外部单号" width="130">
        <template #default="{ row }">
          <code v-if="row.externalId" class="es-code">{{ row.externalId }}</code>
          <span v-else class="es-weak">未取得</span>
        </template>
      </el-table-column>

      <el-table-column label="所属域" width="110">
        <template #default="{ row }"><span class="es-weak">{{ row.actionSet }}</span></template>
      </el-table-column>

      <el-table-column label="可回收性" width="120">
        <template #default="{ row }"><span class="es-weak">{{ row.recallMode }}</span></template>
      </el-table-column>

      <el-table-column label="提交人 / 时间" min-width="160">
        <template #default="{ row }">
          <div class="es-meta">{{ row.subject }}</div>
          <div class="es-weak">{{ fmtTime(row.at) }}</div>
        </template>
      </el-table-column>

      <el-table-column label="收场" min-width="220">
        <template #default="{ row }">
          <div class="es-outcomes">
            <el-button
              v-for="o in row.outcomes"
              :key="o"
              size="small"
              :type="o === 'reversed' ? 'primary' : 'default'"
              plain
              @click="close(row, o)"
            >
              {{ labelOf(o) }}
            </el-button>
            <span v-if="!row.outcomes.length" class="es-weak">无可自动结束动作</span>
          </div>
        </template>
      </el-table-column>

      <template #empty>
        <el-empty description="当前没有待处置托管。动作在超时或结果不明时才会落到这里。" />
      </template>
    </el-table>

    <p class="es-foot">
      结束一条托管只记录「谁、何时、依据什么」——界面不会替你去对方系统撤销。
      重复结束返回「查无此托管」，不会改写上一次的结论。
    </p>
  </div>
</template>

<style scoped>
.es-page { max-width: 1120px; margin: 0 auto; padding: 28px 24px 48px; }
.es-head { display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; margin-bottom: 18px; flex-wrap: wrap; }
.es-title { margin: 0 0 6px; font-size: 22px; font-weight: 650; color: var(--aw-text); }
.es-sub { margin: 0; max-width: 700px; font-size: 13px; line-height: 1.6; color: var(--aw-text); opacity: 0.72; }
.es-table { border: 1px solid var(--aw-border); border-radius: var(--aw-radius-l); overflow: hidden; }
.es-name { font-size: 13px; font-weight: 500; color: var(--aw-text); }
.es-key, .es-code { font-family: ui-monospace, SFMono-Regular, Menlo, monospace; font-size: 11.5px; color: var(--aw-text); }
.es-key { opacity: 0.5; }
.es-code { opacity: 0.8; }
.es-meta { font-size: 12.5px; color: var(--aw-text); }
.es-weak { color: var(--aw-text); opacity: 0.45; font-size: 12px; }
.es-outcomes { display: flex; flex-wrap: wrap; gap: 6px; }
.es-foot { margin: 14px 2px 0; font-size: 12px; color: var(--aw-text); opacity: 0.55; }
</style>
