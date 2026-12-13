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

// 三节点分区：已确认（生成预演）/ 预演中（回退至已确认）/ 已整理（回退至预演）
const confirmed = ref<any[]>([]), confirmedTotal = ref(0)
const confirmedPage = ref(1), confirmedSize = ref(30), confirmedLoading = ref(false)
const checked = ref<number[]>([])
const allChecked = computed(() => confirmed.value.length > 0 && confirmed.value.every((f: any) => checked.value.includes(f.fileId)))
// 预演中节点 / 已整理节点
const planned = ref<any[]>([]), organized = ref<any[]>([])
const plannedPaging = usePaging(planned), organizedPaging = usePaging(organized)
const plannedChecked = ref<number[]>([]), organizedChecked = ref<number[]>([])
const rollingBack = ref(false)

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
    const ids = new Set(confirmed.value.map((f: any) => f.fileId))
    checked.value = checked.value.filter(id => ids.has(id))
  } catch (e) { store.error(e) } finally { confirmedLoading.value = false }
}
async function loadFlowNodes() {
  try {
    planned.value = (await api.get('/api/flow/files?stage=Planned&size=100000')).items || []
    organized.value = (await api.get('/api/flow/files?stage=Organized&size=100000')).items || []
    const pids = new Set(planned.value.map((f: any) => f.id)); plannedChecked.value = plannedChecked.value.filter(id => pids.has(id))
    const oids = new Set(organized.value.map((f: any) => f.id)); organizedChecked.value = organizedChecked.value.filter(id => oids.has(id))
  } catch (e) { store.error(e) }
}
function toggleAll() {
  const ids = confirmed.value.map((f: any) => f.fileId)
  checked.value = allChecked.value ? checked.value.filter(id => !ids.includes(id)) : Array.from(new Set([...checked.value, ...ids]))
}
function toggle(id: number) {
  checked.value = checked.value.includes(id) ? checked.value.filter(x => x !== id) : [...checked.value, id]
}
function togglePlanned(id: number) {
  plannedChecked.value = plannedChecked.value.includes(id) ? plannedChecked.value.filter(x => x !== id) : [...plannedChecked.value, id]
}
function toggleOrganized(id: number) {
  organizedChecked.value = organizedChecked.value.includes(id) ? organizedChecked.value.filter(x => x !== id) : [...organizedChecked.value, id]
}
// 逐级回退：预演中 → 已确认
async function rollbackPlanned() {
  const ids = [...plannedChecked.value]
  if (!ids.length) return store.notify('请先勾选要回退的预演中文件')
  if (!window.confirm(`确定将选中的 ${ids.length} 个文件从「预演中」退回「已确认」吗？将清除其在草稿预演集合中的条目，可重新生成预演。`)) return
  rollingBack.value = true
  try {
    const r = await api.post('/api/plans/rollback-to-confirmed', { fileIds: ids })
    store.notify(`已回退 ${r.rolledBack} 个至已确认${r.skipped ? `，跳过 ${r.skipped} 个` : ''}`)
    plannedChecked.value = []
    await loadFlowNodes(); await loadConfirmed()
  } catch (e) { store.error(e) } finally { rollingBack.value = false }
}
// 逐级回退：已整理 → 预演中（撤销物理整理，保留匹配）
async function rollbackOrganized() {
  const ids = [...organizedChecked.value]
  if (!ids.length) return store.notify('请先勾选要回退的已整理文件')
  if (!window.confirm(`确定将选中的 ${ids.length} 个已整理文件退回「预演中」吗？将撤销整理、删除目标副本或把文件移回原位，保留匹配关联；此操作异步执行。`)) return
  rollingBack.value = true
  try {
    const r = await api.post('/api/plans/rollback', { fileIds: ids })
    store.notify(`回退任务已提交：${r.taskId}，共 ${r.requested} 个文件`)
    organizedChecked.value = []
    await loadFlowNodes(); await loadConfirmed(); await load()
  } catch (e) { store.error(e) } finally { rollingBack.value = false }
}
async function create() {
  if (!checked.value.length) return store.notify('请先勾选要生成预演的文件')
  try {
    const r = await api.post('/api/plans', { fileIds: checked.value, strategy: strategy.value || null, template: template.value, trigger: 'manual' })
    store.notify(`预演生成：${r.planSetId}，共 ${r.items.length} 项，冲突 ${r.conflicts.length} 项`)
    checked.value = []
    await open(r.planSetId); await load(); await loadConfirmed(); await loadFlowNodes()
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
  load(); loadConfirmed(); loadFlowNodes()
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
        <h3>流程节点 <span class="small muted">逐级推进 · 逐级回退 · 节点互斥</span></h3>
        <button class="btn" :disabled="confirmedLoading || rollingBack" @click="loadConfirmed(); loadFlowNodes()">刷新</button>
      </div>
      <div class="small muted" style="margin-bottom:10px">流程为「已确认 → 预演中 → 已整理」，每个文件同一时刻只在一个节点。回退只能退到相邻上一节点：已整理→预演中→已确认（再往前的「确认→待办」在「匹配待办」页操作）。</div>

      <!-- 节点一：已确认（生成预演） -->
      <h4 style="margin:6px 0">① 已确认 <span class="small muted">· 勾选生成预演</span></h4>
      <div class="toolbar">
        <select v-model="template"><option value="series">剧集模板</option><option value="movie">电影模板</option></select>
        <select v-model="strategy"><option value="">自动（按配置）</option><option value="HardLink">硬链接</option><option value="Copy">复制</option><option value="Move">重命名/移动</option></select>
        <button class="btn primary" :disabled="!checked.length || confirmedLoading || !store.can('organize')" @click="create">生成预演（已选 {{ checked.length }}）</button>
      </div>
      <div v-if="!confirmed.length && !confirmedLoading" class="empty">没有「已确认」节点的文件。请先在「匹配待办」完成匹配确认。</div>
      <table v-else-if="confirmed.length">
        <thead><tr>
          <th style="width:34px" title="生成预演"><input type="checkbox" :checked="allChecked" @change="toggleAll" /></th>
          <th>ID</th><th>命中片名</th><th>源文件路径</th><th>目标文件路径</th>
        </tr></thead>
        <tbody>
          <tr v-for="f in confirmed" :key="f.fileId">
            <td><input type="checkbox" :checked="checked.includes(f.fileId)" @change="toggle(f.fileId)" /></td>
            <td>{{ f.fileId }}</td>
            <td>{{ f.hitTitle }}<div class="small muted">{{ f.type }}</div></td>
            <td class="path small">{{ f.sourcePath }}</td>
            <td class="path small hl">→ {{ f.targetPath }}</td>
          </tr>
        </tbody>
      </table>
      <Pager :total="confirmedTotal" v-model:page="confirmedPage" :page-size="30" @update:page="loadConfirmed" />

      <!-- 预演集合与预演清单（紧接①已确认列表，生成后立即可见） -->
      <div class="grid c2">
        <div class="card">
          <div class="card-head"><h3>预演集合</h3><button class="btn" @click="load">刷新</button></div>
          <div v-if="!planSets.length" class="empty">尚无预演集合。</div>
          <table v-else><thead><tr><th>ID</th><th>来源</th><th>项数</th><th>状态</th><th></th></tr></thead><tbody>
            <tr v-for="p in planSetsPaging.paged.value" :key="p.id"><td>{{ p.id }}</td><td class="small">{{ p.trigger }}</td><td>{{ p.item_count }}</td><td>{{ p.state }}</td><td><button class="btn" @click="open(p.id)">查看</button></td></tr>
          </tbody></table>
          <Pager :total="planSetsPaging.total.value" v-model:page="planSetsPaging.page.value" :page-size="30" />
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
            <Pager :total="itemsPaging.total.value" v-model:page="itemsPaging.page.value" :page-size="30" />
          </template>
        </div>
      </div>

      <!-- 节点二：预演中（回退至已确认） -->
      <h4 style="margin:14px 0 6px">② 预演中 <span class="small muted">· 可回退至「已确认」</span></h4>
      <div class="toolbar">
        <button class="btn danger" :disabled="!plannedChecked.length || rollingBack || !store.can('organize')" @click="rollbackPlanned">{{ rollingBack ? '处理中…' : `回退至已确认 (${plannedChecked.length})` }}</button>
      </div>
      <div v-if="!planned.length" class="empty">没有「预演中」节点的文件。</div>
      <table v-else>
        <thead><tr>
          <th style="width:34px" title="全选/取消本页"><input type="checkbox" :checked="plannedPaging.paged.value.length>0 && plannedPaging.paged.value.every((f:any)=>plannedChecked.includes(f.id))" @change="(e:any)=>{const ids=plannedPaging.paged.value.map((f:any)=>f.id);plannedChecked=e.target.checked?Array.from(new Set([...plannedChecked,...ids])):plannedChecked.filter(x=>!ids.includes(x))}" /></th>
          <th>ID</th><th>命中片名</th><th>源文件路径</th><th>预演目标</th>
        </tr></thead>
        <tbody>
          <tr v-for="f in plannedPaging.paged.value" :key="f.id">
            <td><input type="checkbox" :checked="plannedChecked.includes(f.id)" @change="togglePlanned(f.id)" /></td>
            <td>{{ f.id }}</td>
            <td class="small">{{ f.hit_title || '—' }}</td>
            <td class="path small">{{ f.path }}</td>
            <td class="path small hl">→ {{ f.planned_target || '—' }}</td>
          </tr>
        </tbody>
      </table>
      <Pager v-if="planned.length" :total="plannedPaging.total.value" v-model:page="plannedPaging.page.value" :page-size="30" />

      <!-- 节点三：已整理（回退至预演中） -->
      <h4 style="margin:14px 0 6px">③ 已整理 <span class="small muted">· 可回退至「预演中」（撤销整理，保留匹配）</span></h4>
      <div class="toolbar">
        <button class="btn danger" :disabled="!organizedChecked.length || rollingBack || !store.can('organize')" @click="rollbackOrganized">{{ rollingBack ? '处理中…' : `回退至预演中 (${organizedChecked.length})` }}</button>
      </div>
      <div v-if="!organized.length" class="empty">没有「已整理」节点的文件。</div>
      <table v-else>
        <thead><tr>
          <th style="width:34px" title="全选/取消本页"><input type="checkbox" :checked="organizedPaging.paged.value.length>0 && organizedPaging.paged.value.every((f:any)=>organizedChecked.includes(f.id))" @change="(e:any)=>{const ids=organizedPaging.paged.value.map((f:any)=>f.id);organizedChecked=e.target.checked?Array.from(new Set([...organizedChecked,...ids])):organizedChecked.filter(x=>!ids.includes(x))}" /></th>
          <th>ID</th><th>命中片名</th><th>源文件路径</th>
        </tr></thead>
        <tbody>
          <tr v-for="f in organizedPaging.paged.value" :key="f.id">
            <td><input type="checkbox" :checked="organizedChecked.includes(f.id)" @change="toggleOrganized(f.id)" /></td>
            <td>{{ f.id }}</td>
            <td class="small">{{ f.hit_title || '—' }}</td>
            <td class="path small">{{ f.path }}</td>
          </tr>
        </tbody>
      </table>
      <Pager v-if="organized.length" :total="organizedPaging.total.value" v-model:page="organizedPaging.page.value" :page-size="30" />
      <div class="small muted" style="margin-top:8px">预演与执行共用同一套渲染与校验逻辑；冲突、长路径、跨卷、非 NTFS、空间不足条目会被拦截或按降级链改派。</div>
    </div>
  </div>
</template>
