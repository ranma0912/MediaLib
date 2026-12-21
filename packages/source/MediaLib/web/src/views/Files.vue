<script setup lang="ts">
import { ref, watch, onMounted, onUnmounted } from 'vue'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import Pager from '../components/Pager.vue'
import { usePaging } from '../composables/usePaging'
import { useTableSort } from '../composables/useTableSort'

const store = useAppStore()
const PAGE_SIZE = 30
const files = ref<any[]>([]), detail = ref<any>(null), matches = ref<any[]>([]), loading = ref(false)
const fileTotal = ref(0), filePage = ref(1), keyword = ref('')
// 服务端分页：列头排序作用于当前页已加载的行，不改动服务端原始数据
const fileSort = useTableSort(files)
const matchPaging = usePaging(matches)
const REFRESH_MS = 3 * 60 * 1000
let timer: number | undefined, searchTimer: number | undefined
async function load() {
  loading.value = true
  try {
    const q = encodeURIComponent(keyword.value.trim())
    const r = await api.get<any>(`/api/files?page=${filePage.value}&size=${PAGE_SIZE}${q ? '&q=' + q : ''}`)
    files.value = r.items || []
    fileTotal.value = r.total || 0
  } catch (e) { store.error(e) } finally { loading.value = false }
}
function onSearch() {
  window.clearTimeout(searchTimer)
  searchTimer = window.setTimeout(() => {
    if (filePage.value === 1) load()  // 页码未变时 watch 不触发，主动加载；否则由 watch 加载
    else filePage.value = 1
  }, 300)
}
// 翻页由 Pager 改 filePage 驱动，重新向服务端取当前页
watch(filePage, () => { load() })
// 扫描完成时间为 UTC ISO8601，按本地时区显示到秒。
function scanTime(v: any) {
  if (!v) return '—'
  const d = new Date(v)
  if (isNaN(d.getTime())) return '—'
  const p = (n: number) => String(n).padStart(2, '0')
  return `${d.getFullYear()}-${p(d.getMonth() + 1)}-${p(d.getDate())} ${p(d.getHours())}:${p(d.getMinutes())}:${p(d.getSeconds())}`
}
async function scan(incremental: boolean) {
  // 全量扫描：先清除所有当前扫描结果，再从源目录重新扫描并生成扫描记录
  if (!incremental) {
    if (!window.confirm('全量扫描将清除当前所有扫描结果与文件索引，然后重新从源目录扫描。作品档案与操作历史保留。确定继续吗？')) return
  }
  try {
    const r = await api.post('/api/scans', { incremental, clear: !incremental })
    store.notify(`扫描任务已提交：${r.taskId}${incremental ? '' : '（已清空旧结果，正在重建）'}`)
  } catch (e) { store.error(e) }
}
async function open(file: any) {
  detail.value = file
  try { matches.value = await api.get(`/api/files/${file.id}/match`) } catch (e) { store.error(e) }
}
function fm(bytes: number) { return bytes > 1073741824 ? (bytes / 1073741824).toFixed(2) + ' GB' : (bytes / 1048576).toFixed(1) + ' MB' }
function episodeLabel(f: any) {
  const e = f.parsed_episode
  return e == null ? '—' : `第 ${e} 集`
}
onMounted(() => { load(); timer = window.setInterval(load, REFRESH_MS) })
onUnmounted(() => {
  if (timer !== undefined) { window.clearInterval(timer); timer = undefined }
  if (searchTimer !== undefined) { window.clearTimeout(searchTimer); searchTimer = undefined }
})
</script>
<template>
  <div>
    <h2 style="margin-top:0">文件清单与索引状态 <span class="small muted">P-05 / FR-01</span></h2>
    <div class="card">
      <div class="toolbar">
        <button class="btn primary" v-if="store.can('organize')" @click="scan(true)">增量扫描</button>
        <button class="btn" v-if="store.can('organize')" @click="scan(false)">全量扫描</button>
        <button class="btn" @click="load">刷新列表</button>
        <input type="text" v-model="keyword" @input="onSearch" placeholder="搜索源文件路径或文件名" style="min-width:240px" />
        <span class="small muted">本列表仅显示源目录扫描结果，路径与各属性均为源文件信息；是否整理仅以「整理」状态标记。点击列头可对当前页按该列升序/降序排序。每 3 分钟自动刷新；扫描根与排除规则在「系统设置 → 扫描根」中配置。扫描完成时间为本地时间，精确到秒。</span>
      </div>
      <div v-if="!files.length" class="empty">尚未扫描到文件。配置扫描根后执行扫描。</div>
      <table v-else>
        <thead><tr>
          <th class="sortable" @click="fileSort.toggle('path')">源文件路径<span class="sort-mark">{{ fileSort.mark('path') }}</span></th>
          <th class="sortable" @click="fileSort.toggle('parsed_title')">片名（文件名）<span class="sort-mark">{{ fileSort.mark('parsed_title') }}</span></th>
          <th class="sortable" @click="fileSort.toggle('parsed_episode')">剧集数<span class="sort-mark">{{ fileSort.mark('parsed_episode') }}</span></th>
          <th class="sortable" @click="fileSort.toggle('ext')">容器<span class="sort-mark">{{ fileSort.mark('ext') }}</span></th>
          <th class="sortable" @click="fileSort.toggle('size')">大小<span class="sort-mark">{{ fileSort.mark('size') }}</span></th>
          <th class="sortable" @click="fileSort.toggle('scanned_at')">扫描完成时间<span class="sort-mark">{{ fileSort.mark('scanned_at') }}</span></th>
          <th class="sortable" @click="fileSort.toggle('scan_state')">扫描 / 匹配 / 整理<span class="sort-mark">{{ fileSort.mark('scan_state') }}</span></th>
        </tr></thead>
        <tbody>
          <tr v-for="f in fileSort.sorted.value" :key="f.id" style="cursor:pointer" @click="open(f)">
            <td class="path small">{{ f.path }}</td><td class="small">{{ f.parsed_title || '—' }}</td><td class="small">{{ episodeLabel(f) }}</td><td>{{ f.ext }}</td><td class="small">{{ fm(f.size || 0) }}</td>
            <td class="small">{{ scanTime(f.scanned_at) }}</td>
            <td class="small"><span class="tag">{{ f.scan_state }}</span><span class="tag" :class="f.match_state === 'Confirmed' ? 'ok' : 'warn'">{{ f.match_state }}</span><span class="tag" :class="f.organize_state === 'Organized' ? 'ok' : ''">{{ f.organize_state }}</span></td>
          </tr>
        </tbody>
      </table>
      <Pager :total="fileTotal" v-model:page="filePage" :page-size="PAGE_SIZE" />
    </div>
    <div v-if="detail" class="card">
      <div class="card-head"><h3>文件详情 #{{ detail.id }}</h3><button class="btn" @click="detail=null">关闭</button></div>
      <div class="kv">
        <div class="k">绝对路径</div><div class="path">{{ detail.path }}</div>
        <div class="k">修改时间</div><div>{{ detail.mtime_utc }}</div>
        <div class="k">卷 / 文件系统</div><div>{{ detail.volume_id }} / {{ detail.volume_fs }}</div>
        <div class="k">哈希</div><div class="path">{{ detail.hash || '未启用抽检' }}</div>
      </div>
      <h3 style="margin-top:18px">匹配记录与来源</h3>
      <div v-if="!matches.length" class="empty small">暂无匹配记录，可在「匹配待办」中检索。</div>
      <table v-else><thead><tr><th>来源</th><th>外部 ID</th><th>片名</th><th>置信度</th><th>状态</th></tr></thead><tbody>
        <tr v-for="m in matchPaging.paged.value" :key="m.id"><td>{{ m.source }}</td><td>{{ m.external_id }}</td><td>{{ m.title || '—' }}</td><td>{{ m.confidence }}</td><td><span class="tag" :class="m.state === 'Selected' ? 'ok' : ''">{{ m.state }}</span></td></tr>
      </tbody></table>
      <Pager :total="matchPaging.total.value" v-model:page="matchPaging.page.value" :page-size="30" />
    </div>
  </div>
</template>
<style scoped>
th.sortable { cursor: pointer; user-select: none; }
th.sortable:hover { color: var(--accent); }
.sort-mark { color: var(--accent); }
</style>
