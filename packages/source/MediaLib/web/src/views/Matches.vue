<script setup lang="ts">
import { ref, computed, onMounted, onUnmounted } from 'vue'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import Pager from '../components/Pager.vue'
import FileNameRulesDialog from '../components/FileNameRulesDialog.vue'
import { usePaging } from '../composables/usePaging'
import { useTableSort } from '../composables/useTableSort'

const store = useAppStore()
// 文件名规则悬浮框：候选对照板块右上角按钮呼出
const rulesDialog = ref(false)
const pending = ref<any[]>([]), candidates = ref<any[]>([]), currentFile = ref<any>(null), title = ref('')
// 文件名规则诊断：点击「检索」时随结果返回，展示用于检索的名称与命中规则
const trace = ref<any>(null)
// 本次实际用于检索的关键词：确认入库时随作品一起记入对照索引（人工输入=输入值，自动=解析片名）
const activeKeyword = ref('')
const edits = ref<Record<string,string>>({}), loading = ref(false)
// 列表搜索：一个关键词同时匹配文件名（path）与作品名（hit_title），大小写不敏感
const pendingQuery = ref(''), confirmedQuery = ref(''), organizedQuery = ref('')
const filteredPending = computed(() => {
  const q = pendingQuery.value.trim().toLowerCase()
  if (!q) return pending.value
  return pending.value.filter((f: any) => (f.path || '').toLowerCase().includes(q) || (f.hit_title || '').toLowerCase().includes(q))
})
const filteredConfirmed = computed(() => {
  const q = confirmedQuery.value.trim().toLowerCase()
  if (!q) return confirmed.value
  return confirmed.value.filter((f: any) => (f.path || '').toLowerCase().includes(q) || (f.hit_title || '').toLowerCase().includes(q))
})
const organized = ref<any[]>([]), organizedSelected = ref<Set<number>>(new Set())
const filteredOrganized = computed(() => {
  const q = organizedQuery.value.trim().toLowerCase()
  if (!q) return organized.value
  return organized.value.filter((f: any) =>
    [f.source_path, f.target_path, f.hit_title, f.organize_op, f.organized_at]
      .some(v => (v || '').toString().toLowerCase().includes(q)))
})
const pendingPaging = usePaging(filteredPending), candidatePaging = usePaging(candidates)
// 已整理列表：先按列头排序再分页，排序对全部已整理记录生效
const organizedSort = useTableSort(filteredOrganized)
const organizedPaging = usePaging(computed(() => organizedSort.sorted.value))
const autoRunning = ref(false), autoResult = ref<any>(null)
// 自动处理：入队后在独立后台线程执行，前端通过 SignalR 进度 + 轮询任务状态展示进度
const autoTaskId = ref(''), autoStatus = ref<any>(null), autoPollTimer = ref<any>(null)
const liveProgress = computed(() => autoTaskId.value ? store.progress[autoTaskId.value] : null)
const autoPercent = computed(() => liveProgress.value?.percent ?? autoStatus.value?.progress ?? 0)
const autoStage = computed(() => liveProgress.value?.stage ?? autoStatus.value?.stage ?? '')
const autoProcessed = computed(() => liveProgress.value?.processed ?? 0)
const autoTotal = computed(() => liveProgress.value?.total ?? 0)
const selected = ref<Set<number>>(new Set()), skipping = ref(false)
// 已确认文件 → 直接整理（无预演、无批次确认、无回退）
const confirmed = ref<any[]>([]), confirmedSelected = ref<Set<number>>(new Set()), organizing = ref(false)
const confirmedPaging = usePaging(filteredConfirmed)
const orgTaskId = ref(''), orgStatus = ref<any>(null), orgPollTimer = ref<any>(null)
const orgLive = computed(() => orgTaskId.value ? store.progress[orgTaskId.value] : null)
const orgPercent = computed(() => orgLive.value?.percent ?? orgStatus.value?.progress ?? 0)
const orgStage = computed(() => orgLive.value?.stage ?? orgStatus.value?.stage ?? '')
const orgRunning = computed(() => !!orgTaskId.value && (!orgStatus.value || !['Completed','Canceling','Failed'].includes(orgStatus.value.state)))
// 已整理文件的重整理：统一为所选文件重新指定作品，候选检索复用 /api/matches/search
const reassignOpen = ref(false), reassignFile = ref<any>(null)
const reassignTitle = ref(''), reassignCandidates = ref<any[]>([]), reassignTrace = ref<any>(null)
const reassignKeyword = ref(''), reassignEdits = ref<Record<string,string>>({}), reassignLoading = ref(false)
const reassignPaging = usePaging(reassignCandidates)
// 候选封面走同源白名单代理，避免浏览器直连外部图床失败
const posterSrc = (url: string) => `/api/matches/poster?url=${encodeURIComponent(url)}`

function toggleSelected(id: number, checked: boolean) {
  const next = new Set(selected.value)
  if (checked) next.add(id); else next.delete(id)
  selected.value = next
}
function toggleAll(checked: boolean) {
  const next = new Set(selected.value)
  for (const f of pendingPaging.paged.value) { if (checked) next.add(f.id); else next.delete(f.id) }
  selected.value = next
}
const allPageSelected = () => pendingPaging.paged.value.length > 0 && pendingPaging.paged.value.every((f: any) => selected.value.has(f.id))
const somePageSelected = () => pendingPaging.paged.value.some((f: any) => selected.value.has(f.id))
function pruneSelection() {
  const valid = new Set(pending.value.map((f: any) => f.id))
  const next = new Set<number>()
  for (const id of selected.value) if (valid.has(id)) next.add(id)
  selected.value = next
}

async function load() {
  try {
    pending.value = await api.get('/api/matches/pending?size=100000'); pruneSelection()
    confirmed.value = await api.get('/api/matches/confirmed')
    const valid = new Set(confirmed.value.map((f: any) => f.id))
    confirmedSelected.value = new Set([...confirmedSelected.value].filter(id => valid.has(id)))
    organized.value = await api.get('/api/matches/organized')
    const validOrganized = new Set(organized.value.map((f: any) => f.id))
    organizedSelected.value = new Set([...organizedSelected.value].filter(id => validOrganized.has(id)))
  } catch (e) { store.error(e) }
}
function toggleConfirmed(id: number, checked: boolean) {
  const next = new Set(confirmedSelected.value)
  if (checked) next.add(id); else next.delete(id)
  confirmedSelected.value = next
}
function toggleAllConfirmed(checked: boolean) {
  const next = new Set(confirmedSelected.value)
  for (const f of confirmedPaging.paged.value) { if (checked) next.add(f.id); else next.delete(f.id) }
  confirmedSelected.value = next
}
const allConfirmedSelected = () => confirmedPaging.paged.value.length > 0 && confirmedPaging.paged.value.every((f: any) => confirmedSelected.value.has(f.id))
const someConfirmedSelected = () => confirmedPaging.paged.value.some((f: any) => confirmedSelected.value.has(f.id))
function toggleOrganized(id: number, checked: boolean) {
  const next = new Set(organizedSelected.value)
  if (checked) next.add(id); else next.delete(id)
  organizedSelected.value = next
}
function toggleAllOrganized(checked: boolean) {
  const next = new Set(organizedSelected.value)
  for (const f of organizedPaging.paged.value) { if (checked) next.add(f.id); else next.delete(f.id) }
  organizedSelected.value = next
}
const allOrganizedSelected = () => organizedPaging.paged.value.length > 0 && organizedPaging.paged.value.every((f: any) => organizedSelected.value.has(f.id))
const someOrganizedSelected = () => organizedPaging.paged.value.some((f: any) => organizedSelected.value.has(f.id))
async function searchReassign(useTitle = false) {
  if (!reassignFile.value) return
  const override = useTitle ? (reassignTitle.value || '').trim() : ''
  reassignLoading.value = true
  reassignCandidates.value = []; reassignTrace.value = null
  reassignKeyword.value = ''; reassignEdits.value = {}
  if (!useTitle) reassignTitle.value = ''
  try {
    const r = await api.post('/api/matches/search', { fileId: reassignFile.value.id, title: override })
    reassignCandidates.value = r.candidates || []
    reassignTrace.value = r.trace || null
    reassignKeyword.value = override || (r.trace?.searchTitles?.[0] || '')
  } catch (e) { store.error(e) } finally { reassignLoading.value = false }
}
function openReassign() {
  const ids = [...organizedSelected.value]
  if (!ids.length) return store.notify('请先选择要重整理的文件')
  if (!store.can('match') || !store.can('organize')) return store.notify('重整理需要匹配与整理双权限')
  const first = organized.value.find((f: any) => f.id === ids[0])
  if (!first) return store.notify('所选文件已不在已整理列表，请刷新后重试')
  reassignFile.value = first
  reassignOpen.value = true
  reassignCandidates.value = []; reassignTrace.value = null
  reassignTitle.value = ''; reassignEdits.value = {}; reassignKeyword.value = ''
  searchReassign(false)
}
async function applyReassign(c: any) {
  const ids = [...organizedSelected.value]
  if (!ids.length) return
  if (!window.confirm(`确定为选中的 ${ids.length} 个文件统一指定「${c.title}」并重新整理吗？将从当前落盘文件移动到新路径，不复制副本；此操作不可撤销。`)) return
  try {
    const r = await api.post('/api/organize/reassign', {
      fileIds: ids, recordId: c.recordId || c.id,
      edits: reassignEdits.value, keyword: reassignKeyword.value
    })
    reassignOpen.value = false
    organizedSelected.value = new Set()
    orgTaskId.value = r.taskId; orgStatus.value = null
    store.notify(r.requested ? `已提交 ${r.requested} 个文件的重整理任务` : '重整理任务已提交')
    await pollOrgStatus()
    startOrgPoll()
  } catch (e) { store.error(e) }
}
async function organizeDirect() {
  const ids = [...confirmedSelected.value]
  if (!ids.length) return store.notify('请先选择要整理的已确认文件')
  if (!store.can('organize')) return store.notify('当前角色无整理权限')
  if (!window.confirm(`确定直接整理选中的 ${ids.length} 个文件吗？将按命名模板生成目标路径并立即落盘，此操作不可撤销。`)) return
  organizing.value = true
  try {
    const r = await api.post('/api/organize/direct', { fileIds: ids })
    orgTaskId.value = r.taskId; orgStatus.value = null
    store.notify(r.requested ? `已提交 ${r.requested} 个文件的整理任务` : '整理任务已提交')
    confirmedSelected.value = new Set()
    await pollOrgStatus()
    startOrgPoll()
  } catch (e) { store.error(e) } finally { organizing.value = false }
}
async function pollOrgStatus() {
  if (!orgTaskId.value) return
  try {
    const s = await api.get(`/api/tasks?state=&size=100000`)
    const t = (s.items || s).find((x: any) => x.id === orgTaskId.value)
    if (t) {
      orgStatus.value = t
      if (['Completed','Canceling','Failed'].includes(t.state)) {
        stopOrgPoll()
        store.notify(t.state === 'Completed' ? '整理任务完成' : `整理任务${t.state === 'Failed' ? '失败' : '已取消'}`)
        await load()
      }
    }
  } catch { /* 轮询失败不打断 */ }
}
function startOrgPoll() { stopOrgPoll(); orgPollTimer.value = setInterval(pollOrgStatus, 1500) }
function stopOrgPoll() { if (orgPollTimer.value) { clearInterval(orgPollTimer.value); orgPollTimer.value = null } }
async function skipFiles(ids: number[]) {
  if (!ids.length) return store.notify('请先选择要跳过的文件')
  if (!window.confirm(`确定跳过选中的 ${ids.length} 个文件吗？跳过后将不做入库，并从待办列表移除。`)) return
  skipping.value = true
  try {
    const r = await api.post('/api/matches/skip', { fileIds: ids })
    if (currentFile.value && ids.includes(currentFile.value.id)) { currentFile.value = null; candidates.value = [] }
    store.notify(`已跳过 ${r.skipped} 个文件，不做入库`)
    await load()
  } catch (e) { store.error(e) } finally { skipping.value = false }
}
async function skipOne(f: any) { await skipFiles([f.id]) }
async function skipSelected() { await skipFiles([...selected.value]) }
async function search(f: any, useTitle = false) {
  const override = useTitle ? (title.value || '').trim() : ''
  currentFile.value = f; candidates.value = []; edits.value = {}; trace.value = null; activeKeyword.value = ''; loading.value = true
  // 从「检索」进入时清空输入框；从「重新检索」进入时保留并把输入片名传给后端
  if (!useTitle) title.value = ''
  try {
    const r = await api.post('/api/matches/search', { fileId: f.id, title: override })
    candidates.value = r.candidates || []
    trace.value = r.trace || null
    // 实际用于检索的词：输入覆盖时就是输入值，否则取文件名解析出的首个检索名
    activeKeyword.value = override || (r.trace?.searchTitles?.[0] || '')
  }
  catch (e) { store.error(e) } finally { loading.value = false }
}
async function confirm(c: any) {
  try {
    const r = await api.post(`/api/matches/${c.recordId || c.id}/confirm`, { edits: edits.value, keyword: activeKeyword.value })
    currentFile.value = null
    if (r?.taskId) {
      // 确认即整理：接入后台整理任务进度；成功时同名文件已自动确认并整理
      store.notify('已确认入库，正在自动整理并联动同名文件…')
      orgTaskId.value = r.taskId; orgStatus.value = null
      await load()
      await pollOrgStatus()
      startOrgPoll()
    } else {
      store.notify(r?.note || '已确认匹配并入库'); await load()
    }
  } catch (e) {
    // 候选列表未返回数据库记录 id 时，按来源与外部 id 定位
    store.error(e)
  }
}
async function ignore(c: any) {
  const id = c.recordId
  try {
    if (id) await api.post(`/api/matches/${id}/ignore`)
    candidates.value = candidates.value.filter(x => !(x.source === c.source && x.externalId === c.externalId))
    store.notify('已忽略并从候选列表移除')
    await load()
  } catch (e) { store.error(e) }
}
async function autoProcess() {
  if (autoRunning.value) return
  if (!pending.value.length) return store.notify('当前没有待处理文件')
  autoResult.value = null; autoStatus.value = null
  try {
    // 入队到专用后台队列，HTTP 立即返回 taskId，不再阻塞页面
    const r = await api.post('/api/matches/auto')
    autoTaskId.value = r.taskId
    autoRunning.value = true
    store.notify(r.created ? '自动处理已在后台开始' : '已接入正在运行的自动处理任务')
    await pollAutoStatus()
    startAutoPoll()
  } catch (e) { store.error(e) }
}
async function pollAutoStatus() {
  if (!autoTaskId.value) return
  try {
    const s = await api.get(`/api/matches/auto/status?taskId=${encodeURIComponent(autoTaskId.value)}`)
    autoStatus.value = s
    if (s.state === 'Completed' || s.state === 'Canceling' || s.state === 'Failed') {
      stopAutoPoll()
      autoRunning.value = false
      if (s.state === 'Completed' && s.result) {
        try {
          const res = typeof s.result === 'string' ? JSON.parse(s.result) : s.result
          autoResult.value = res
          store.notify(`自动处理完成：已自动整理落盘 ${res.organized || 0} 个，需人工 ${res.needManual} 个${res.planConflicts ? '，整理冲突 ' + res.planConflicts + ' 个' : ''}${res.organizeFailed ? '，整理失败 ' + res.organizeFailed + ' 个' : ''}${res.failed ? '，检索失败 ' + res.failed + ' 个' : ''}`)
        } catch { /* result 解析失败时保留原始进度展示 */ }
      } else if (s.state === 'Canceling') {
        store.notify('自动处理已取消')
      } else if (s.state === 'Failed') {
        store.error('自动处理失败：' + (s.errorCode || '未知错误'))
      }
      currentFile.value = null; candidates.value = []
      await load()
    }
  } catch (e) { /* 轮询失败不打断，等待下次 */ }
}
function startAutoPoll() { stopAutoPoll(); autoPollTimer.value = setInterval(pollAutoStatus, 1500) }
function stopAutoPoll() { if (autoPollTimer.value) { clearInterval(autoPollTimer.value); autoPollTimer.value = null } }
async function cancelAuto() {
  if (!autoTaskId.value) return
  try { await api.post('/api/matches/auto/cancel', { taskId: autoTaskId.value }); store.notify('已发送取消请求') }
  catch (e) { store.error(e) }
}
onMounted(load)
onUnmounted(() => { stopAutoPoll(); stopOrgPoll() })
</script>
<template>
  <div>
    <h2 style="margin-top:0">匹配待办与人工确认 <span class="small muted">P-06 / FR-05</span></h2>
    <div class="card">
      <div class="card-head" style="justify-content:flex-start;gap:16px">
        <h3 style="margin:0">自动处理</h3>
        <div class="toolbar" style="gap:6px">
          <button class="btn" v-if="autoRunning" @click="cancelAuto">取消</button>
          <button class="btn primary" :disabled="autoRunning || !store.can('match') || !store.can('organize') || !pending.length" @click="autoProcess">
            {{ autoRunning ? '后台处理中…' : '自动检索确认并整理落盘全部待办' }}
          </button>
        </div>
      </div>
      <div class="small muted">对新扫描入库的文件自动检索：仅当检索结果唯一时自动确认入库，并立即按作品类型直接整理落盘，无需预演或批次确认。多候选、无候选或检索失败的文件会自动进入下方「待确认列表」供人工处理；整理冲突/失败的文件也会退回该列表。扫描完成时会自动触发本处理，此按钮可随时手动重跑待办文件作兜底。需要 match 与 organize 双权限；任务在独立后台队列执行，可离开此页。</div>
      <div v-if="autoRunning || (autoStatus && autoStatus.state === 'Completed')" style="margin-top:10px">
        <div class="small" style="display:flex;justify-content:space-between;margin-bottom:4px">
          <span>{{ autoStage || '正在启动…' }}</span>
          <span class="muted">{{ autoPercent }}%<template v-if="autoTotal"> · {{ autoProcessed }}/{{ autoTotal }}</template></span>
        </div>
        <div style="height:10px;border-radius:6px;background:var(--line);overflow:hidden">
          <div :style="{ height:'100%', width:autoPercent + '%', background:'var(--accent)', transition:'width .3s' }"></div>
        </div>
        <div class="small muted" style="margin-top:4px">任务 ID：{{ autoTaskId }}<span v-if="autoStatus"> · 状态 {{ autoStatus.state }}</span></div>
      </div>
      <div v-if="autoResult" class="kv small" style="margin-top:8px">
        <div class="k">处理结果</div><div>共 {{ autoResult.total }} 个：自动确认 {{ autoResult.autoConfirmed }} · 已整理落盘 {{ autoResult.organized || 0 }} · 需人工 {{ autoResult.needManual }} · 整理冲突 {{ autoResult.planConflicts || 0 }} · 整理失败 {{ autoResult.organizeFailed || 0 }} · 检索失败 {{ autoResult.failed }}</div>
      </div>
    </div>
    <div class="grid c2">
      <div class="card">
      <div class="card-head" style="justify-content:flex-start;gap:16px">
        <h3 style="margin:0">待确认列表</h3>
        <div class="toolbar" style="margin-bottom:0">
          <input type="text" v-model="pendingQuery" placeholder="搜索文件名（也可作品名）" style="width:250px" />
          <button class="btn" @click="load">刷新</button>
            <button class="btn" :disabled="!selected.size || skipping || !store.can('match')" @click="skipSelected">
              {{ skipping ? '处理中…' : `跳过所选 (${selected.size})` }}
            </button>
          </div>
        </div>
        <div class="small muted" style="margin-bottom:8px">本列表只显示自动处理判定为需人工的文件（多候选、无候选或检索失败），扫描后不会直接把新文件放进来。勾选多个文件可批量跳过检索候选、统一不做入库；也可对单个文件点击「跳过」。确认任一候选后将立即自动整理落盘；整理异常的文件会退回本列表，源文件提取片名相同的其它文件将随之自动确认并整理。上方搜索框同时按文件名与作品名过滤。</div>
        <div v-if="!filteredPending.length" class="empty">{{ pendingQuery.trim() ? '没有符合搜索条件的待确认文件。' : '没有待确认的匹配任务。' }}</div>
        <table v-else><thead><tr>
          <th style="width:34px"><input type="checkbox" :checked="allPageSelected()" :indeterminate.prop="somePageSelected() && !allPageSelected()" @change="toggleAll(($event.target as HTMLInputElement).checked)" title="全选/取消本页" /></th>
          <th>路径</th><th>作品名</th><th>状态</th><th>候选</th><th></th>
        </tr></thead><tbody>
          <tr v-for="f in pendingPaging.paged.value" :key="f.id">
            <td><input type="checkbox" :checked="selected.has(f.id)" @change="toggleSelected(f.id, ($event.target as HTMLInputElement).checked)" /></td>
            <td class="path small">{{ f.path }}</td><td class="small">{{ f.hit_title || '—' }}</td><td><span class="tag warn">{{ f.match_state }}</span></td>
            <td class="small">{{ f.candidates ?? 0 }}</td>
            <td>
              <span class="row-actions">
                <button class="btn" @click="search(f)">检索</button>
                <button class="btn" :disabled="skipping || !store.can('match')" @click="skipOne(f)">跳过</button>
              </span>
            </td>
          </tr>
        </tbody></table>
        <Pager :total="pendingPaging.total.value" v-model:page="pendingPaging.page.value" :page-size="30" />
      </div>
      <div class="card">
        <div class="card-head">
          <h3>候选对照</h3>
          <div class="toolbar" style="gap:6px">
            <button class="btn" @click="rulesDialog=true">设置文件名规则</button>
            <button v-if="currentFile" class="btn" @click="currentFile=null">关闭</button>
          </div>
        </div>
        <div v-if="!currentFile" class="empty">选择左侧文件，从 TMDB / AniDB 检索候选。</div>
        <template v-else>
          <div class="toolbar"><input v-model="title" class="grow" type="text" placeholder="可输入片名覆盖解析结果（回车检索）" @keyup.enter="search(currentFile, true)" /><button class="btn primary" :disabled="loading" @click="search(currentFile, true)">{{ loading ? '检索中…' : '重新检索' }}</button></div>
          <div class="path small muted">{{ currentFile.path }}</div>
          <div v-if="trace" class="parse-trace small" style="margin-top:6px;padding:7px 10px;border:1px solid var(--line);border-radius:6px;background:var(--panel)">
            <div><span class="muted">{{ trace.fromOverride ? '实际用于检索的输入片名（检索旁路，未经文件名规则）：' : '经过文件名规则，用于检索的名称：' }}</span>
              <template v-if="trace.searchTitles && trace.searchTitles.length">
                <code v-for="(t,i) in trace.searchTitles" :key="'st'+i">{{ t }}<span v-if="i < trace.searchTitles.length - 1"> · </span></code>
              </template>
              <span v-else class="muted">无可用片名</span>
            </div>
            <div v-if="!trace.fromOverride" style="margin-top:4px"><span class="muted">命中规则：</span>
              <template v-if="trace.matchedIgnoreRules && trace.matchedIgnoreRules.length">
                <span class="tag" v-for="(r,i) in trace.matchedIgnoreRules" :key="'ig'+i" style="margin-right:4px">忽略/替换 · {{ r }}</span>
              </template>
              <span v-else class="tag">忽略/替换 · 未命中</span>
              <span class="tag warn" style="margin-left:4px">{{ trace.matchedParseRule }}</span>
            </div>
          </div>
          <div v-if="!candidates.length && !loading" class="empty">无候选。请检查外部 API 凭据与网络连接。</div>
          <div v-for="(c,i) in candidatePaging.paged.value" :key="i" class="card" style="box-shadow:none;margin-top:12px">
            <div v-if="c.posterUrl" class="candidate-poster"><img :src="posterSrc(c.posterUrl)" :alt="c.title" loading="lazy" /></div>
            <div class="card-head"><strong>{{ c.title }}</strong><span v-if="c.fromHistory" class="tag ok" style="margin-left:4px">历史匹配</span><span class="tag" :class="c.confidence >= 85 ? 'ok' : 'warn'">{{ c.source }} · {{ c.confidence }}</span></div>
            <div class="kv small">
              <div class="k">原名 / 年份</div><div>{{ c.originalTitle || '—' }} / {{ c.year || '—' }}</div>
              <div class="k">剧集数</div><div>{{ c.episodeCount || '—' }}</div>
              <div class="k">简介</div><div>{{ c.overview || '—' }}</div>
              <div class="k">主演 / 角色</div><div><span class="tag" v-for="(p,j) in c.cast" :key="j">{{ p.Name }} · {{ p.Character }}</span></div>
            </div>
            <div class="toolbar" style="margin-top:10px">
              <input v-model="edits['title']" type="text" placeholder="编辑发行片名（可选）" style="width:180px" />
              <button class="btn primary" @click="confirm(c)">确认并入库</button>
              <button class="btn" @click="ignore(c)">忽略</button>
            </div>
          </div>
          <Pager :total="candidatePaging.total.value" v-model:page="candidatePaging.page.value" :page-size="30" />
        </template>
      </div>
    </div>
    <div class="card" style="margin-top:16px">
      <div class="card-head" style="justify-content:flex-start;gap:16px">
        <h3 style="margin:0">待整理列表</h3>
        <div class="toolbar" style="margin-bottom:0">
          <input type="text" v-model="confirmedQuery" placeholder="搜索文件名或作品名" style="width:250px" />
          <button class="btn primary" :disabled="organizing || orgRunning || !confirmedSelected.size || !store.can('organize')" @click="organizeDirect">
            {{ (organizing || orgRunning) ? '整理中…' : `直接整理所选 (${confirmedSelected.size})` }}
          </button>
        </div>
      </div>
      <div class="small muted" style="margin-bottom:8px">流程为「待办 → 已确认 → 已整理」三段，无预演与批次确认，落盘后不可撤销。勾选已确认文件后按命名模板生成目标路径并立即落盘；冲突（目标已存在/策略不满足）与失败的文件将自动退回「待确认列表」，可重新检索后重试。整理在后台队列执行，可离开此页。上方搜索框同时按文件名与作品名过滤。</div>
      <div v-if="orgRunning || orgStatus" style="margin:8px 0">
        <div class="small" style="display:flex;justify-content:space-between;margin-bottom:4px">
          <span>{{ orgStage || '正在启动…' }}</span><span class="muted">{{ orgPercent }}%</span>
        </div>
        <div style="height:10px;border-radius:6px;background:var(--line);overflow:hidden">
          <div :style="{ height:'100%', width:orgPercent + '%', background:'var(--accent)', transition:'width .3s' }"></div>
        </div>
      </div>
      <div v-if="!filteredConfirmed.length" class="empty">{{ confirmedQuery.trim() ? '没有符合搜索条件的待整理文件。' : '没有待整理的已确认文件。' }}</div>
      <table v-else><thead><tr>
        <th style="width:34px"><input type="checkbox" :checked="allConfirmedSelected()" :indeterminate.prop="someConfirmedSelected() && !allConfirmedSelected()" @change="toggleAllConfirmed(($event.target as HTMLInputElement).checked)" title="全选/取消本页" /></th>
        <th>路径</th><th>命中片名</th><th>状态</th>
      </tr></thead><tbody>
        <tr v-for="f in confirmedPaging.paged.value" :key="f.id">
          <td><input type="checkbox" :checked="confirmedSelected.has(f.id)" @change="toggleConfirmed(f.id, ($event.target as HTMLInputElement).checked)" /></td>
          <td class="path small">{{ f.path }}</td><td class="small">{{ f.hit_title || '—' }}</td>
          <td><span class="tag ok">{{ f.match_state }}</span></td>
        </tr>
      </tbody></table>
      <Pager :total="confirmedPaging.total.value" v-model:page="confirmedPaging.page.value" :page-size="30" />
    </div>
    <div class="card" style="margin-top:16px">
      <div class="card-head" style="justify-content:flex-start;gap:16px">
        <h3 style="margin:0">已整理列表</h3>
        <div class="toolbar" style="margin-bottom:0">
          <input type="text" v-model="organizedQuery" placeholder="搜索来源/落盘路径、作品名、整理方式" style="width:280px" />
          <button class="btn" @click="load">刷新</button>
          <button class="btn primary" :disabled="!organizedSelected.size || !store.can('match') || !store.can('organize')" @click="openReassign">
            重整理所选 ({{ organizedSelected.size }})
          </button>
        </div>
      </div>
      <div class="small muted" style="margin-bottom:8px">来源文件是扫描登记的原始路径，落盘路径是上次整理的实际目标；整理方式含 Copy / HardLink / Move / Skip。点击列头可按该列升序/降序排序（对全部已整理记录生效）。重整理会统一为所选文件重新指定作品，并从当前落盘文件移动到新路径（不复制副本）；目标冲突按配置的冲突策略处理，落盘后不可撤销。</div>
      <div v-if="!filteredOrganized.length" class="empty">{{ organizedQuery.trim() ? '没有符合搜索条件的已整理文件。' : '暂无已整理落盘文件。' }}</div>
      <table v-else><thead><tr>
        <th style="width:34px"><input type="checkbox" :checked="allOrganizedSelected()" :indeterminate.prop="someOrganizedSelected() && !allOrganizedSelected()" @change="toggleAllOrganized(($event.target as HTMLInputElement).checked)" title="全选/取消本页" /></th>
        <th class="sortable" @click="organizedSort.toggle('source_path')">来源文件<span class="sort-mark">{{ organizedSort.mark('source_path') }}</span></th>
        <th class="sortable" @click="organizedSort.toggle('target_path')">落盘路径<span class="sort-mark">{{ organizedSort.mark('target_path') }}</span></th>
        <th class="sortable" @click="organizedSort.toggle('hit_title')">作品<span class="sort-mark">{{ organizedSort.mark('hit_title') }}</span></th>
        <th class="sortable" @click="organizedSort.toggle('organize_op')">整理方式<span class="sort-mark">{{ organizedSort.mark('organize_op') }}</span></th>
        <th class="sortable" @click="organizedSort.toggle('organized_at')">落盘时间<span class="sort-mark">{{ organizedSort.mark('organized_at') }}</span></th>
      </tr></thead><tbody>
        <tr v-for="f in organizedPaging.paged.value" :key="f.id">
          <td><input type="checkbox" :checked="organizedSelected.has(f.id)" @change="toggleOrganized(f.id, ($event.target as HTMLInputElement).checked)" /></td>
          <td class="path small">{{ f.source_path }}</td>
          <td class="path small">{{ f.target_path || '—' }}</td>
          <td class="small">{{ f.hit_title || '—' }}</td>
          <td><span class="tag">{{ f.organize_op || '—' }}</span></td>
          <td class="small">{{ f.organized_at || '—' }}</td>
        </tr>
      </tbody></table>
      <Pager :total="organizedPaging.total.value" v-model:page="organizedPaging.page.value" :page-size="30" />
    </div>
    <Teleport to="body">
      <div v-if="reassignOpen" class="rz-mask" @click.self="reassignOpen=false">
        <div class="rz-dialog" role="dialog" aria-modal="true">
          <div class="rz-head">
            <h3>重整理 · 重新指定作品</h3>
            <button class="btn" @click="reassignOpen=false">关闭</button>
          </div>
          <div class="rz-body">
            <div class="small muted" style="margin-bottom:8px">为所选 {{ organizedSelected.size }} 个文件统一指定作品；检索以第一个选中文件的原文件名进行。重整理从当前落盘文件移动到新路径，不复制副本。</div>
            <div v-if="reassignFile" class="path small muted">{{ reassignFile.source_path }} → {{ reassignFile.target_path }}</div>
            <div class="toolbar" style="margin-top:8px">
              <input v-model="reassignTitle" class="grow" type="text" placeholder="输入片名覆盖解析结果（回车检索）" @keyup.enter="searchReassign(true)" />
              <button class="btn primary" :disabled="reassignLoading" @click="searchReassign(true)">{{ reassignLoading ? '检索中…' : '重新检索' }}</button>
            </div>
            <div v-if="reassignTrace" class="parse-trace small" style="margin-top:6px;padding:7px 10px;border:1px solid var(--line);border-radius:6px;background:var(--panel)">
              <span class="muted">{{ reassignTrace.fromOverride ? '实际用于检索的输入片名：' : '经过文件名规则，用于检索的名称：' }}</span>
              <code v-for="(t,i) in (reassignTrace.searchTitles || [])" :key="'rt'+i">{{ t }}<span v-if="i < (reassignTrace.searchTitles || []).length - 1"> · </span></code>
              <span v-if="!(reassignTrace.searchTitles || []).length" class="muted">无可用片名</span>
            </div>
            <div v-if="!reassignCandidates.length && !reassignLoading" class="empty">无候选。可输入片名重新检索，或检查外部 API 凭据与网络连接。</div>
            <div v-for="(c,i) in reassignPaging.paged.value" :key="i" class="card" style="box-shadow:none;margin-top:12px">
              <div v-if="c.posterUrl" class="candidate-poster"><img :src="posterSrc(c.posterUrl)" :alt="c.title" loading="lazy" /></div>
              <div class="card-head"><strong>{{ c.title }}</strong><span class="tag" :class="c.confidence >= 85 ? 'ok' : 'warn'" style="margin-left:4px">{{ c.source }} · {{ c.confidence }}</span></div>
              <div class="kv small">
                <div class="k">原名 / 年份</div><div>{{ c.originalTitle || '—' }} / {{ c.year || '—' }}</div>
                <div class="k">简介</div><div>{{ c.overview || '—' }}</div>
              </div>
              <div class="toolbar" style="margin-top:8px">
                <input v-model="reassignEdits['title']" type="text" placeholder="编辑发行片名（可选）" style="width:200px" />
                <button class="btn primary" :disabled="orgRunning" @click="applyReassign(c)">选择并重新整理</button>
              </div>
            </div>
            <Pager :total="reassignPaging.total.value" v-model:page="reassignPaging.page.value" :page-size="30" />
          </div>
        </div>
      </div>
    </Teleport>
    <FileNameRulesDialog v-if="rulesDialog" @close="rulesDialog=false" />
  </div>
</template>
<style scoped>
th.sortable { cursor: pointer; user-select: none; }
th.sortable:hover { color: var(--accent); }
.sort-mark { color: var(--accent); }
/* 候选封面小图：置于片名上方，便于区分同名检索结果 */
.candidate-poster { margin-bottom:8px; }
.candidate-poster img { display:block; width:72px; height:104px; object-fit:cover; border-radius:4px; border:1px solid var(--line); background:var(--panel); }
.rz-mask { position:fixed; inset:0; z-index:1000; display:flex; align-items:center; justify-content:center; padding:24px; background:rgba(17,24,39,.55); }
.rz-dialog { width:min(820px,100%); max-height:88vh; display:flex; flex-direction:column; background:var(--panel); border:1px solid var(--line); border-radius:10px; box-shadow:0 18px 60px rgba(16,24,40,.35); overflow:hidden; }
.rz-head { display:flex; align-items:center; justify-content:space-between; padding:14px 18px; border-bottom:1px solid var(--line); }
.rz-head h3 { margin:0; font-size:16px; }
.rz-body { padding:16px 18px 22px; overflow:auto; }
</style>
