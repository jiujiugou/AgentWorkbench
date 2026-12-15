<script setup lang="ts">
/**
 * 动作目录：本次装配了哪些域、每个域声明了哪些能力。
 *
 * 为什么需要这一页：动作域是产品的一半，但它此前只在「模型认不认某个动作」里
 * 间接可见——没有目录，就只能靠碰运气。这里把域在 ActionSpec 里已经写好的话
 * 搬出来给人看，前端不拼字段、不按 risk 排序做判断。
 *
 * 只读：这一页不提交动作、不批准、不执行。它回答「系统被允许做什么」，
 * 不是「系统做过了什么」（后者在 /actions）。
 */
import { computed, onMounted, ref } from 'vue'
import { RefreshRight, Search } from '@element-plus/icons-vue'
import { actionsApi, type ActionCatalogSet } from '@/api/actions'

const sets = ref<ActionCatalogSet[]>([])
const loading = ref(false)
const keyword = ref('')

const total = computed(() => sets.value.reduce((n, s) => n + s.specs.length, 0))

const filtered = computed(() => {
  const k = keyword.value.trim().toLowerCase()
  if (!k) return sets.value
  // 按规格过滤，域只保留还剩下规格的——空域不显示，免得列表里挂一个空壳。
  return sets.value
    .map((s) => ({
      ...s,
      specs: s.specs.filter(
        (spec) =>
          spec.displayName.toLowerCase().includes(k) ||
          spec.actionKey.toLowerCase().includes(k) ||
          spec.description.toLowerCase().includes(k),
      ),
    }))
    .filter((s) => s.specs.length > 0)
})

const primitiveLabel: Record<string, string> = {
  Query: '读',
  Draft: '起草',
  Stage: '暂存',
  Submit: '提交',
  Cancel: '取消',
}

function labelOf(primitive: string | null): string {
  return primitive ? (primitiveLabel[primitive] ?? primitive) : '—'
}

/** 风险等级只展示：底座禁止用它做放行决策，界面也不能暗示它等于审批。 */
function riskType(level: string | null): 'info' | 'warning' | 'danger' {
  if (level === 'high' || level === 'critical') return 'danger'
  if (level === 'medium') return 'warning'
  return 'info'
}

async function refresh(): Promise<void> {
  loading.value = true
  try {
    sets.value = await actionsApi.catalog()
  } catch (e) {
    sets.value = []
    throw e
  } finally {
    loading.value = false
  }
}

onMounted(() => {
  refresh().catch(() => {
    /* 错误由全局 401 钩子或空态体现 */
  })
})
</script>

<template>
  <div class="cat-page">
    <header class="cat-head">
      <div>
        <h1 class="cat-title">动作目录</h1>
        <p class="cat-sub">
          系统被允许做哪些动作，由<strong>动作域</strong>逐条声明。这里只展示域写好的话——
          名字、原语、是否留痕、是否要人批、依据哪条制度。风险等级仅供阅读，<strong>不决定是否放行</strong>。
        </p>
      </div>
      <div class="cat-tools">
        <el-input v-model="keyword" :prefix-icon="Search" placeholder="动作名 / 标识 / 说明" clearable style="width: 240px" />
        <el-button :icon="RefreshRight" :loading="loading" @click="refresh">刷新</el-button>
      </div>
    </header>

    <div v-for="set in filtered" :key="set.name" class="cat-set">
      <div class="cat-set-head">
        <span class="cat-set-name">{{ set.name }}</span>
        <span class="cat-set-count">{{ set.specs.length }} 个动作</span>
      </div>

      <el-table :data="set.specs" class="cat-table" row-key="actionKey" size="small">
        <el-table-column label="动作" min-width="150">
          <template #default="{ row }">
            <div class="cat-action-name">{{ row.displayName }}</div>
            <code class="cat-action-key">{{ row.actionKey }}</code>
          </template>
        </el-table-column>

        <el-table-column label="原语" width="80">
          <template #default="{ row }"><span class="cat-weak">{{ labelOf(row.primitive) }}</span></template>
        </el-table-column>

        <el-table-column label="副作用" width="90">
          <template #default="{ row }">
            <el-tag size="small" :type="row.sideEffecting ? 'warning' : 'info'">
              {{ row.sideEffecting ? '会留痕' : '只读' }}
            </el-tag>
          </template>
        </el-table-column>

        <el-table-column label="审批" width="90">
          <template #default="{ row }">
            <span :class="row.requiresApproval ? 'cat-needs-approval' : 'cat-weak'">
              {{ row.requiresApproval ? '需人工' : '免审批' }}
            </span>
          </template>
        </el-table-column>

        <el-table-column label="风险" width="90">
          <template #default="{ row }">
            <el-tag size="small" :type="riskType(row.riskLevel)">{{ row.riskLevel ?? '—' }}</el-tag>
          </template>
        </el-table-column>

        <el-table-column label="查证 / 前像" min-width="170">
          <template #default="{ row }">
            <div class="cat-decl">
              <span class="cat-decl-item">查证：{{ row.queryKey ?? '域默认' }}</span>
              <span class="cat-decl-item">
                前像：{{ row.beforeImageAbsent ? '写前不存在' : (row.beforeImageQueryKey ?? '未声明') }}
              </span>
            </div>
          </template>
        </el-table-column>

        <el-table-column label="可回收" width="110">
          <template #default="{ row }"><span class="cat-weak">{{ row.recallMode }}</span></template>
        </el-table-column>

        <el-table-column label="制度依据" width="100">
          <template #default="{ row }">
            <span :class="row.hasPolicyBasis ? 'cat-yes' : 'cat-weak'">
              {{ row.hasPolicyBasis ? '已声明' : '未声明' }}
            </span>
          </template>
        </el-table-column>

        <template #empty><el-empty description="这一域没有匹配的动作。" /></template>
      </el-table>
    </div>

    <el-empty v-if="!loading && filtered.length === 0" description="没有装配任何动作域。" />
    <p class="cat-foot">共 {{ total }} 个动作。目录只读，不能从这一页发起动作；「系统做过什么」去动作追溯。</p>
  </div>
</template>

<style scoped>
.cat-page { max-width: 1240px; margin: 0 auto; padding: 28px 24px 48px; }
.cat-head { display: flex; align-items: flex-start; justify-content: space-between; gap: 16px; margin-bottom: 20px; flex-wrap: wrap; }
.cat-title { margin: 0 0 6px; font-size: 22px; font-weight: 650; color: var(--aw-text); }
.cat-sub { margin: 0; max-width: 700px; font-size: 13px; line-height: 1.6; color: var(--aw-text); opacity: 0.72; }
.cat-tools { display: flex; gap: 8px; align-items: center; }
.cat-set { margin-bottom: 22px; }
.cat-set-head { display: flex; align-items: baseline; gap: 10px; margin-bottom: 8px; }
.cat-set-name { font-size: 15px; font-weight: 600; color: var(--aw-text); }
.cat-set-count { font-size: 12px; color: var(--aw-text); opacity: 0.5; }
.cat-table { border: 1px solid var(--aw-border); border-radius: var(--aw-radius-l); overflow: hidden; }
.cat-action-name { font-size: 13px; font-weight: 500; color: var(--aw-text); }
.cat-action-key, .cat-decl-item { font-family: ui-monospace, SFMono-Regular, Menlo, monospace; font-size: 11.5px; color: var(--aw-text); }
.cat-action-key { opacity: 0.5; }
.cat-decl { display: flex; flex-direction: column; gap: 2px; }
.cat-decl-item { opacity: 0.7; }
.cat-weak { color: var(--aw-text); opacity: 0.45; font-size: 12.5px; }
.cat-needs-approval { color: var(--aw-primary); font-size: 12.5px; font-weight: 500; }
.cat-yes { color: #2e8b6b; font-size: 12.5px; }
.cat-foot { margin: 14px 2px 0; font-size: 12px; color: var(--aw-text); opacity: 0.55; }
</style>
