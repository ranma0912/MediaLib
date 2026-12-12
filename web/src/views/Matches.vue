<script setup lang="ts">
import { ref, onMounted } from 'vue'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import Pager from '../components/Pager.vue'
import { usePaging } from '../composables/usePaging'

const store = useAppStore()
const pending = ref<any[]>([]), candidates = ref<any[]>([]), currentFile = ref<any>(null), title = ref('')
const edits = ref<Record<string,string>>({}), loading = ref(false)
const pendingPaging = usePaging(pending), candidatePaging = usePaging(candidates)
const autoRunning = ref(false), autoResult = ref<any>(null)
const selected = ref<Set<number>>(new Set()), skipping = ref(false)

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
  try { pending.value = await api.get('/api/matches/pending?size=100000'); pruneSelection() } catch (e) { store.error(e) }
}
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
async function search(f: any) {
  currentFile.value = f; title.value = ''; candidates.value = []; edits.value = {}; loading.value = true
  try { candidates.value = (await api.post('/api/matches/search', { fileId: f.id })).candidates || [] }
  catch (e) { store.error(e) } finally { loading.value = false }
}
async function confirm(c: any) {
  try {
    await api.post(`/api/matches/${c.recordId || c.id}/confirm`, { edits: edits.value })
    store.notify('已确认匹配并入库'); currentFile.value = null; await load()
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
  autoRunning.value = true; autoResult.value = null
  try {
    const r = await api.post('/api/matches/auto')
    autoResult.value = r
    store.notify(`自动处理完成：唯一候选自动确认 ${r.autoConfirmed} 个，需人工 ${r.needManual} 个${r.failed ? '，失败 ' + r.failed + ' 个' : ''}`)
    currentFile.value = null; candidates.value = []
    await load()
  } catch (e) { store.error(e) } finally { autoRunning.value = false }
}
onMounted(load)
</script>
<template>
  <div>
    <h2 style="margin-top:0">匹配待办与人工确认 <span class="small muted">P-06 / FR-05</span></h2>
    <div class="card">
      <div class="card-head">
        <h3>自动处理</h3>
        <button class="btn primary" :disabled="autoRunning || !store.can('match') || !pending.length" @click="autoProcess">
          {{ autoRunning ? '自动检索确认中…' : '自动检索并确认全部待办' }}
        </button>
      </div>
      <div class="small muted">对所有待办文件逐个检索媒体信息；仅当检索结果唯一时自动确认入库，多候选或无结果仍保留在此页供人工处理。</div>
      <div v-if="autoResult" class="kv small" style="margin-top:8px">
        <div class="k">处理结果</div><div>共 {{ autoResult.total }} 个：自动确认 {{ autoResult.autoConfirmed }} · 需人工 {{ autoResult.needManual }} · 失败 {{ autoResult.failed }}</div>
      </div>
    </div>
    <div class="grid c2">
      <div class="card">
        <div class="card-head">
          <h3>待处理文件</h3>
          <div class="toolbar">
            <button class="btn" @click="load">刷新</button>
            <button class="btn" :disabled="!selected.size || skipping || !store.can('match')" @click="skipSelected">
              {{ skipping ? '处理中…' : `跳过所选 (${selected.size})` }}
            </button>
          </div>
        </div>
        <div class="small muted" style="margin-bottom:8px">勾选多个文件可批量跳过检索候选、统一不做入库；也可对单个文件点击「跳过」。</div>
        <div v-if="!pending.length" class="empty">没有待确认的匹配任务。</div>
        <table v-else><thead><tr>
          <th style="width:34px"><input type="checkbox" :checked="allPageSelected()" :indeterminate.prop="somePageSelected() && !allPageSelected()" @change="toggleAll(($event.target as HTMLInputElement).checked)" title="全选/取消本页" /></th>
          <th>ID</th><th>路径</th><th>状态</th><th>候选</th><th></th>
        </tr></thead><tbody>
          <tr v-for="f in pendingPaging.paged.value" :key="f.id">
            <td><input type="checkbox" :checked="selected.has(f.id)" @change="toggleSelected(f.id, ($event.target as HTMLInputElement).checked)" /></td>
            <td>{{ f.id }}</td><td class="path small">{{ f.path }}</td><td><span class="tag warn">{{ f.match_state }}</span></td>
            <td class="small">{{ f.candidates ?? 0 }}</td>
            <td class="toolbar" style="gap:6px">
              <button class="btn" @click="search(f)">检索候选</button>
              <button class="btn" :disabled="skipping || !store.can('match')" @click="skipOne(f)">跳过</button>
            </td>
          </tr>
        </tbody></table>
        <Pager :total="pendingPaging.total.value" v-model:page="pendingPaging.page.value" v-model:page-size="pendingPaging.pageSize.value" />
      </div>
      <div class="card">
        <div class="card-head"><h3>候选对照</h3><button v-if="currentFile" class="btn" @click="currentFile=null">关闭</button></div>
        <div v-if="!currentFile" class="empty">选择左侧文件，从 TMDB / AniDB 检索候选。</div>
        <template v-else>
          <div class="toolbar"><input v-model="title" class="grow" type="text" placeholder="可输入片名覆盖解析结果" /><button class="btn primary" :disabled="loading" @click="search(currentFile)">{{ loading ? '检索中…' : '重新检索' }}</button></div>
          <div class="path small muted">{{ currentFile.path }}</div>
          <div v-if="!candidates.length && !loading" class="empty">无候选。请检查外部 API 凭据与网络连接。</div>
          <div v-for="(c,i) in candidatePaging.paged.value" :key="i" class="card" style="box-shadow:none;margin-top:12px">
            <div class="card-head"><strong>{{ c.title }}</strong><span class="tag" :class="c.confidence >= 85 ? 'ok' : 'warn'">{{ c.source }} · {{ c.confidence }}</span></div>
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
          <Pager :total="candidatePaging.total.value" v-model:page="candidatePaging.page.value" v-model:page-size="candidatePaging.pageSize.value" />
        </template>
      </div>
    </div>
  </div>
</template>
