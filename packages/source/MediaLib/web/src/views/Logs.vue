<script setup lang="ts">
import { ref, watch, onMounted, onUnmounted } from 'vue'
import { useRoute } from 'vue-router'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import Pager from '../components/Pager.vue'

const store = useAppStore()
const route = useRoute()
const PAGE_SIZE = 30
const REFRESH_MS = 60 * 1000

/* 统一日志：任务日志 + 后端运行日志合并，按时间倒序，服务端分页与筛选 */
const logs = ref<any[]>([])
const total = ref(0), page = ref(1)
const level = ref(''), category = ref(''), keyword = ref('')
const dateFrom = ref(''), dateTo = ref('')
const autoRefresh = ref(true)
const lastRefresh = ref('')
const expanded = ref('')
const details = ref<Record<string, any>>({})
let timer: number | undefined
let searchTimer: number | undefined
// 仪表板跳转带来的定位 id；请求一次后清空，避免后续翻页反复定位
const focusId = ref(typeof route.query.focus === 'string' ? route.query.focus : '')

const LEVELS = [
  { v: 'Critical', label: 'Critical 严重' }, { v: 'Error', label: 'Error 错误' },
  { v: 'Warning', label: 'Warning 警告' }, { v: 'Info', label: 'Info 信息' },
  { v: 'Debug', label: 'Debug 调试' }
]
const CATEGORY_HINTS = ['E-CONFLICT', 'E-REVERT', 'E-PATH', 'E-FILE', 'E-STAGE', 'E-LOCK', 'E-VOLUME', 'E-SPACE', 'E-NET', 'E-AUTH']

function queryString() {
  const p = new URLSearchParams({
    page: String(page.value), size: String(PAGE_SIZE),
    level: level.value, category: category.value.trim(), q: keyword.value.trim(),
    from: dateFrom.value, to: dateTo.value
  })
  if (focusId.value) p.set('focus', focusId.value)
  return p.toString()
}

async function load() {
  try {
    const r = await api.get<any>(`/api/logs/unified?${queryString()}`)
    logs.value = r.items || []
    total.value = r.total || 0
    if (r.focused) {
      page.value = r.page
      expanded.value = r.focused
      await loadDetail(r.focused)
    }
    focusId.value = ''
    lastRefresh.value = new Date().toLocaleTimeString('zh-CN', { hour12: false })
  } catch (e) { store.error(e) }
}

async function loadDetail(id: string) {
  if (details.value[id]) return
  try {
    details.value[id] = await api.get<any>(`/api/logs/unified/detail?id=${encodeURIComponent(id)}`)
  } catch (e) { store.error(e) }
}

function onFilter() {
  window.clearTimeout(searchTimer)
  searchTimer = window.setTimeout(() => {
    if (page.value === 1) load()
    else page.value = 1
  }, 300)
}
watch(page, () => { load() })

function rowKey(l: any) { return l.id }
async function toggleDetail(l: any) {
  const k = rowKey(l)
  expanded.value = expanded.value === k ? '' : k
  if (expanded.value) await loadDetail(k)
}
function levelClass(l: string) {
  if (l === 'Critical') return 'crit'
  if (l === 'Error') return 'err'
  if (l === 'Warning') return 'warn'
  return 'ok'
}
function sourceClass(s: string) { return s === '任务日志' ? 'task' : 'runtime' }

function restartTimer() {
  if (timer !== undefined) { window.clearInterval(timer); timer = undefined }
  if (autoRefresh.value) timer = window.setInterval(load, REFRESH_MS)
}
async function exportLogs() {
  try {
    const r = await api.get<any>('/api/logs/unified?page=1&size=100000')
    const blob = new Blob([JSON.stringify(r.items || [], null, 2)], { type: 'application/json' })
    const a = document.createElement('a')
    a.href = URL.createObjectURL(blob); a.download = 'unified-logs.json'; a.click()
  } catch (e) { store.error(e) }
}
function resetFilters() {
  level.value = ''; category.value = ''; keyword.value = ''; dateFrom.value = ''; dateTo.value = ''
  expanded.value = ''
  if (page.value === 1) load()
  else page.value = 1
}
onMounted(() => { load(); restartTimer() })
onUnmounted(() => {
  if (timer !== undefined) { window.clearInterval(timer); timer = undefined }
  if (searchTimer !== undefined) { window.clearTimeout(searchTimer); searchTimer = undefined }
})
</script>
<template>
  <div>
    <h2 style="margin-top:0">日志中心 <span class="small muted">P-12 / FR-12 · 统一时序视图</span></h2>
    <div class="card">
      <div class="toolbar" style="align-items:flex-end">
        <label class="small muted">起始日期<input type="date" v-model="dateFrom" @change="onFilter" /></label>
        <label class="small muted">截止日期<input type="date" v-model="dateTo" @change="onFilter" /></label>
        <select v-model="level" @change="onFilter">
          <option value="">全部级别</option>
          <option v-for="l in LEVELS" :key="l.v" :value="l.v">{{ l.label }}</option>
        </select>
        <label class="small muted">分类（模糊）<input type="text" v-model="category" @input="onFilter" list="category-hints" placeholder="如 E-CONFLICT / MediaLib" style="min-width:150px" /></label>
        <datalist id="category-hints"><option v-for="c in CATEGORY_HINTS" :key="c" :value="c" /></datalist>
        <label class="small muted">错误信息概要<input type="text" v-model="keyword" @input="onFilter" placeholder="搜索消息内容" style="min-width:180px" /></label>
        <button class="btn" @click="resetFilters">重置</button>
        <button class="btn" @click="load">刷新</button>
        <button class="btn" @click="exportLogs">导出</button>
        <label class="small muted" style="display:flex;align-items:center;gap:5px"><input type="checkbox" v-model="autoRefresh" @change="restartTimer" /> 自动刷新（60 秒）</label>
      </div>
      <div class="small muted" style="margin-bottom:8px">按发生时间倒序，共 {{ total }} 条，每页 {{ PAGE_SIZE }} 条。点击条目展开完整详情。</div>
      <div v-if="!logs.length" class="empty">暂无日志记录。</div>
      <table v-else><thead><tr><th>发生时间</th><th>级别</th><th>任务</th><th>分类</th><th>错误信息概要</th></tr></thead><tbody>
        <template v-for="l in logs" :key="rowKey(l)">
          <tr :class="{ focused: l.focused }" style="cursor:pointer" @click="toggleDetail(l)">
            <td class="small">{{ l.time }}</td>
            <td><span class="tag" :class="levelClass(l.level)">{{ l.level }}</span></td>
            <td class="small"><span class="tag" :class="sourceClass(l.source)">{{ l.source }}</span> {{ l.task || '—' }}</td>
            <td class="small">{{ l.category || '—' }}</td>
            <td class="small">{{ l.summary }}</td>
          </tr>
          <tr v-if="expanded === rowKey(l)">
            <td colspan="5">
              <div class="detail-box" v-if="details[rowKey(l)]">
                <div class="kv" v-for="(val, key) in details[rowKey(l)].fields || {}" :key="String(key)">
                  <div class="k">{{ key }}</div><div class="v path">{{ val === null || val === undefined ? '—' : val }}</div>
                </div>
                <pre v-if="details[rowKey(l)].detail" class="log-detail">{{ details[rowKey(l)].detail }}</pre>
              </div>
              <div v-else class="small muted">加载详情中…</div>
            </td>
          </tr>
        </template>
      </tbody></table>
      <Pager :total="total" v-model:page="page" :page-size="PAGE_SIZE" />
      <div class="small muted" style="margin-top:8px" v-if="lastRefresh">最近刷新：{{ lastRefresh }}（本地时间）</div>
    </div>
  </div>
</template>
