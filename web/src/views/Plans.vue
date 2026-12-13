<script setup lang="ts">
import { ref, computed, onMounted, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import Pager from '../components/Pager.vue'
import { usePaging } from '../composables/usePaging'

const store = useAppStore(), route = useRoute(), router = useRouter()
const planSets = ref<any[]>([]), current = ref<any>(null), template = ref('series'), strategy = ref('')
const planSetsPaging = usePaging(planSets)
const items = computed(() => current.value?.items || [])
const itemsPaging = usePaging(items)
const executableCount = computed(() => items.value.filter((i: any) => !i.excluded && !i.conflict_flag).length)
const excludedCount = computed(() => items.value.filter((i: any) => !!i.excluded).length)
const conflictCount = computed(() => items.value.filter((i: any) => !!i.conflict_flag).length)
const canConfirm = computed(() => !!current.value && executableCount.value > 0 && store.can('organize') !== false)
const noExecutableReason = computed(() => {
  if (!current.value || executableCount.value > 0) return ''
  const parts: string[] = []
  if (excludedCount.value) parts.push(`${excludedCount.value} 项已排除`)
  if (conflictCount.value) parts.push(`${conflictCount.value} 项存在冲突`)
  return `当前集合没有可执行条目${parts.length ? '：' + parts.join('、') : ''}，请恢复条目或重新生成预演。`
})

// 已确认入库文件候选列表
const confirmed = ref<any[]>([]), confirmedTotal = ref(0)
const confirmedPage = ref(1), confirmedSize = ref(20), confirmedLoading = ref(false)
const checked = ref<number[]>([])
// 回退选择（独立于生成预演的勾选）：仅已整理文件需要跨环节回退，已确认未整理文件也可回退匹配
const rollbackChecked = ref<number[]>([]), rollingBack = ref(false)
const allChecked = computed(() => confirmed.value.length > 0 && confirmed.value.every((f: any) => checked.value.includes(f.fileId)))

async function load() {
  try { planSets.value = await api.get('/api/plans?size=100000') } catch (e) { store.error(e) }
}
async function open(id: number) {
  try { current.value = await api.get(`/api/plans/${id}`) } catch (e) { store.error(e) }
}
async function loadConfirmed() {
  confirmedLoading.value = true
  try {
    const params = new URLSearchParams({ template: template.value, page: '' + confirmedPage.value, size: '' + confirmedSize.value })
    const r = await api.get('/api/plans/confirmed?' + params)
    confirmed.value = r.items || []; confirmedTotal.value = r.total || 0
    // 仅保留仍在本页的勾选项，避免跨页残留导致误生成
    const ids = new Set(confirmed.value.map((f: any) => f.fileId))
    checked.value = checked.value.filter(id => ids.has(id))
    rollbackChecked.value = rollbackChecked.value.filter(id => ids.has(id))
  } catch (e) { store.error(e) } finally { confirmedLoading.value = false }
}
function toggleAll() {
  const ids = confirmed.value.map((f: any) => f.fileId)
  checked.value = allChecked.value ? checked.value.filter(id => !ids.includes(id)) : Array.from(new Set([...checked.value, ...ids]))
}
function toggle(id: number) {
  checked.value = checked.value.includes(id) ? checked.value.filter(x => x !== id) : [...checked.value, id]
}
function toggleRollback(id: number) {
  rollbackChecked.value = rollbackChecked.value.includes(id) ? rollbackChecked.value.filter(x => x !== id) : [...rollbackChecked.value, id]
}
function toggleAllRollback() {
  const ids = confirmed.value.map((f: any) => f.fileId)
  rollbackChecked.value = allRollbackChecked.value ? rollbackChecked.value.filter(id => !ids.includes(id)) : Array.from(new Set([...rollbackChecked.value, ...ids]))
}
const allRollbackChecked = computed(() => confirmed.value.length > 0 && confirmed.value.every((f: any) => rollbackChecked.value.includes(f.fileId)))
async function rollbackToMatches() {
  const ids = [...rollbackChecked.value]
  if (!ids.length) return store.notify('请先勾选要回退的文件')
  const organized = confirmed.value.filter((f: any) => ids.includes(f.fileId) && f.organizeState === 'Organized').length
  const msg = organized
    ? `确定将选中的 ${ids.length} 个文件回退至匹配待办吗？其中 ${organized} 个已整理文件将撤销整理、物理文件回移原位，并清除匹配关联。`
    : `确定将选中的 ${ids.length} 个已确认文件回退至匹配待办吗？将清除匹配与作品关联。`
  if (!window.confirm(msg)) return
  rollingBack.value = true
  try {
    const r = await api.post('/api/plans/rollback', { fileIds: ids })
    store.notify(`回退任务已提交：${r.taskId}，共 ${r.requested} 个文件`)
    rollbackChecked.value = []
    await loadConfirmed(); await load()
  } catch (e) { store.error(e) } finally { rollingBack.value = false }
}
async function create() {
  if (!checked.value.length) return store.notify('请先勾选要生成预演的文件')
  try {
    const r = await api.post('/api/plans', { fileIds: checked.value, strategy: strategy.value || null, template: template.value, trigger: 'manual' })
    store.notify(`预演生成：${r.planSetId}，共 ${r.items.length} 项，冲突 ${r.conflicts.length} 项`)
    checked.value = []
    await open(r.planSetId); await load()
  } catch (e) { store.error(e) }
}
async function confirm() {
  if (!canConfirm.value) return store.notify(noExecutableReason.value || '当前集合没有可执行条目')
  try {
    const r = await api.post(`/api/plans/${current.value.planSetId}/confirm`, { autoExecute: true })
    store.notify(`批次 ${r.batchId} 已创建并进入执行队列`)
    await load()
  } catch (e) { store.error(e) }
}
async function exclude(item: any) {
  try {
    await api.patch(`/api/plans/${current.value.planSetId}/items`, { planId: item.id, excluded: !item.excluded })
    await open(current.value.planSetId)
  } catch (e) { store.error(e) }
}
watch(template, () => { confirmedPage.value = 1; loadConfirmed() })
onMounted(() => {
  load(); loadConfirmed()
  // 兼容从检索页跳转带来的 ids 参数
  if (route.query.ids) {
    const wanted = (route.query.ids as string).split(',').map(x => Number(x.trim())).filter(x => x > 0)
    checked.value = wanted
    router.replace({ path: '/plans' })
  }
})
</script>
<template>
  <div>
    <h2 style="margin-top:0">重整理预演 <span class="small muted">P-08 / FR-07 · 只读，不改动磁盘</span></h2>
    <div class="card">
      <div class="card-head">
        <h3>选择已确认入库文件</h3>
        <span class="small muted">勾选后生成预演批次；目标路径仅为预览，不改动磁盘</span>
      </div>
      <div class="toolbar">
        <select v-model="template"><option value="series">剧集模板</option><option value="movie">电影模板</option></select>
        <select v-model="strategy"><option value="">自动（按配置）</option><option value="HardLink">硬链接</option><option value="Copy">复制</option><option value="Move">重命名/移动</option></select>
        <button class="btn" :disabled="confirmedLoading" @click="loadConfirmed">刷新</button>
        <button class="btn primary" :disabled="!checked.length || !store.can('organize')" @click="create">生成预演（已选 {{ checked.length }}）</button>
        <button class="btn danger" :disabled="!rollbackChecked.length || rollingBack || !store.can('organize')" @click="rollbackToMatches">{{ rollingBack ? '回退中…' : `回退至匹配待办 (${rollbackChecked.length})` }}</button>
      </div>
      <div class="small muted" style="margin-bottom:8px">第一列勾选用于生成预演；「回退」列勾选用于退回匹配待办（已整理文件会先撤销整理、物理回移）。</div>
      <div v-if="!confirmed.length && !confirmedLoading" class="empty">没有已确认入库的文件。请先在「匹配待办」完成匹配确认。</div>
      <table v-else-if="confirmed.length">
        <thead><tr>
          <th style="width:34px" title="生成预演"><input type="checkbox" :checked="allChecked" @change="toggleAll" title="全选本页（生成预演）" /></th>
          <th style="width:34px" title="回退至匹配待办"><input type="checkbox" :checked="allRollbackChecked" @change="toggleAllRollback" title="全选本页（回退）" /></th>
          <th>命中片名</th><th>源文件路径</th><th>目标文件路径</th>
        </tr></thead>
        <tbody>
          <tr v-for="f in confirmed" :key="f.fileId">
            <td><input type="checkbox" :checked="checked.includes(f.fileId)" @change="toggle(f.fileId)" title="生成预演" /></td>
            <td><input type="checkbox" :checked="rollbackChecked.includes(f.fileId)" @change="toggleRollback(f.fileId)" title="回退至匹配待办" /></td>
            <td>{{ f.hitTitle }}<div class="small muted">{{ f.type }}<span v-if="f.organizeState === 'Organized'"> · 已整理</span></div></td>
            <td class="path small">{{ f.sourcePath }}</td>
            <td class="path small hl">→ {{ f.targetPath }}</td>
          </tr>
        </tbody>
      </table>
      <Pager :total="confirmedTotal" v-model:page="confirmedPage" v-model:page-size="confirmedSize" @update:page="loadConfirmed" />
      <div class="small muted">预演与执行共用同一套渲染与校验逻辑；冲突、长路径、跨卷、非 NTFS、空间不足条目会被拦截或按降级链改派。</div>
    </div>
    <div class="grid c2">
      <div class="card">
        <div class="card-head"><h3>预演集合</h3><button class="btn" @click="load">刷新</button></div>
        <div v-if="!planSets.length" class="empty">尚无预演集合。</div>
        <table v-else><thead><tr><th>ID</th><th>来源</th><th>项数</th><th>状态</th><th></th></tr></thead><tbody>
          <tr v-for="p in planSetsPaging.paged.value" :key="p.id"><td>{{ p.id }}</td><td class="small">{{ p.trigger }}</td><td>{{ p.item_count }}</td><td>{{ p.state }}</td><td><button class="btn" @click="open(p.id)">查看</button></td></tr>
        </tbody></table>
        <Pager :total="planSetsPaging.total.value" v-model:page="planSetsPaging.page.value" v-model:page-size="planSetsPaging.pageSize.value" />
      </div>
      <div class="card">
        <div class="card-head">
          <h3>预演清单</h3>
          <div style="display:flex;align-items:center;gap:10px">
            <span v-if="current" class="small muted">可执行 {{ executableCount }} 项</span>
            <button v-if="current" class="btn primary" :disabled="!canConfirm" @click="confirm">确认并生成批次</button>
          </div>
        </div>
        <div v-if="noExecutableReason" class="small" style="color:var(--danger);margin-top:8px">{{ noExecutableReason }}</div>
        <div v-if="!current" class="empty">选择左侧预演集合查看逐项路径与校验结果。</div>
        <template v-else>
          <div class="small muted">PlanSet #{{ current.planSetId }} · {{ current.items.length }} 项</div>
          <div v-for="it in itemsPaging.paged.value" :key="it.id" class="card" style="box-shadow:none;margin-top:12px">
            <div class="card-head" style="margin-bottom:6px">
              <span class="tag" :class="it.conflict_flag ? 'err' : 'ok'">{{ it.op_type }}</span>
              <button class="btn" @click="exclude(it)">{{ it.excluded ? '恢复' : '排除' }}</button>
            </div>
            <div class="path small">{{ it.source_path }}</div>
            <div class="path small hl">→ {{ it.target_path }}</div>
            <div class="small muted" v-if="it.fallback_reason">{{ it.fallback_reason }}</div>
          </div>
          <Pager :total="itemsPaging.total.value" v-model:page="itemsPaging.page.value" v-model:page-size="itemsPaging.pageSize.value" />
        </template>
      </div>
    </div>
  </div>
</template>
