<script setup lang="ts">
import { ref, watch, onMounted, onUnmounted } from 'vue'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import Pager from '../components/Pager.vue'

const store = useAppStore()
const PAGE_SIZE = 30
const REFRESH_MS = 60 * 1000
const tab = ref<'task' | 'runtime'>('task')
const autoRefresh = ref(true)
const lastRefresh = ref('')
let timer: number | undefined
let searchTimer: number | undefined

/* 任务日志：数据库记录，服务端分页、时间倒序 */
const logs = ref<any[]>([])
const level = ref(''), errorCode = ref('')
const taskTotal = ref(0), taskPage = ref(1)

async function loadTask() {
  try {
    const r = await api.get<any>(`/api/logs?page=${taskPage.value}&size=${PAGE_SIZE}&level=${encodeURIComponent(level.value)}&errorCode=${encodeURIComponent(errorCode.value)}`)
    logs.value = r.items || []
    taskTotal.value = r.total || 0
    lastRefresh.value = new Date().toLocaleTimeString('zh-CN', { hour12: false })
  } catch (e) { store.error(e) }
}
function onTaskFilter() {
  if (taskPage.value === 1) loadTask()
  else taskPage.value = 1
}
watch(taskPage, () => { loadTask() })

/* 后端运行日志：app_data/logs 下按日分割的 .log 文本，服务端分页、时间倒序 */
const runtimeLogs = ref<any[]>([])
const runtimeLevel = ref(''), runtimeKeyword = ref('')
const runtimeTotal = ref(0), runtimePage = ref(1)
const expanded = ref('')

async function loadRuntime() {
  try {
    const q = encodeURIComponent(runtimeKeyword.value.trim())
    const r = await api.get<any>(`/api/logs/runtime?page=${runtimePage.value}&size=${PAGE_SIZE}&level=${encodeURIComponent(runtimeLevel.value)}${q ? '&q=' + q : ''}`)
    runtimeLogs.value = r.items || []
    runtimeTotal.value = r.total || 0
    lastRefresh.value = new Date().toLocaleTimeString('zh-CN', { hour12: false })
  } catch (e) { store.error(e) }
}
function onRuntimeSearch() {
  window.clearTimeout(searchTimer)
  searchTimer = window.setTimeout(() => {
    if (runtimePage.value === 1) loadRuntime()
    else runtimePage.value = 1
  }, 300)
}
watch(runtimePage, () => { loadRuntime() })

function rowKey(l: any) { return `${l.file}:${l.line}` }
function toggleDetail(l: any) {
  const k = rowKey(l)
  expanded.value = expanded.value === k ? '' : k
}
function levelClass(l: string) {
  if (l === 'ERR' || l === 'CRT') return 'err'
  if (l === 'WRN') return 'warn'
  return 'ok'
}

function load() { return tab.value === 'task' ? loadTask() : loadRuntime() }
function switchTab(t: 'task' | 'runtime') {
  if (tab.value === t) return
  tab.value = t
  load()
}
function restartTimer() {
  if (timer !== undefined) { window.clearInterval(timer); timer = undefined }
  if (autoRefresh.value) timer = window.setInterval(load, REFRESH_MS)
}
async function exportLogs() {
  const res = await fetch('/api/logs/export', { credentials: 'same-origin' })
  const blob = await res.blob()
  const a = document.createElement('a'); a.href = URL.createObjectURL(blob); a.download = 'task-logs.json'; a.click()
}
onMounted(() => { load(); restartTimer() })
onUnmounted(() => {
  if (timer !== undefined) { window.clearInterval(timer); timer = undefined }
  if (searchTimer !== undefined) { window.clearTimeout(searchTimer); searchTimer = undefined }
})
</script>
<template>
  <div>
    <h2 style="margin-top:0">日志与错误中心 <span class="small muted">P-12 / FR-12</span></h2>
    <div class="tabs">
      <div class="tab" :class="{ active: tab === 'task' }" @click="switchTab('task')">任务日志</div>
      <div class="tab" :class="{ active: tab === 'runtime' }" @click="switchTab('runtime')">后端运行日志</div>
    </div>
    <div class="card">
      <template v-if="tab === 'task'">
        <div class="toolbar">
          <select v-model="level" @change="onTaskFilter"><option value="">全部级别</option><option value="Info">Info</option><option value="Warning">Warning</option><option value="Error">Error</option><option value="Critical">Critical</option></select>
          <select v-model="errorCode" @change="onTaskFilter"><option value="">全部错误分类</option><option value="E-NET">E-NET 网络</option><option value="E-AUTH">E-AUTH 凭据/授权</option><option value="E-RATE">E-RATE 限流</option><option value="E-FILE">E-FILE 文件权限</option><option value="E-VOLUME">E-VOLUME 卷</option><option value="E-SPACE">E-SPACE 空间</option><option value="E-LINKLIMIT">E-LINKLIMIT 链接数</option><option value="E-CONFLICT">E-CONFLICT 冲突</option><option value="E-PATH">E-PATH 路径</option><option value="E-INDEX">E-INDEX 索引</option></select>
          <button class="btn" @click="loadTask">刷新</button>
          <button class="btn" @click="exportLogs">导出日志</button>
          <label class="small muted" style="display:flex;align-items:center;gap:5px"><input type="checkbox" v-model="autoRefresh" @change="restartTimer" /> 自动刷新（60 秒）</label>
          <span class="small muted">按日志时间倒序，每页 {{ PAGE_SIZE }} 条。</span>
        </div>
        <div v-if="!logs.length" class="empty">暂无任务日志记录。</div>
        <table v-else><thead><tr><th>时间</th><th>级别</th><th>任务</th><th>分类</th><th>消息</th><th>文件</th></tr></thead><tbody>
          <tr v-for="l in logs" :key="l.id">
            <td class="small">{{ l.created_at }}</td><td>{{ l.level }}</td><td class="path small">{{ l.task_id }}</td>
            <td><span class="tag" :class="l.error_code ? 'err' : ''">{{ l.error_code || '—' }}</span></td>
            <td class="small">{{ l.message }}</td><td class="path small">{{ l.file || '' }}</td>
          </tr>
        </tbody></table>
        <Pager :total="taskTotal" v-model:page="taskPage" :page-size="PAGE_SIZE" />
      </template>
      <template v-else>
        <div class="toolbar">
          <select v-model="runtimeLevel" @change="onRuntimeSearch">
            <option value="">全部级别</option><option value="DBG">DBG 调试</option><option value="INF">INF 信息</option>
            <option value="WRN">WRN 警告</option><option value="ERR">ERR 错误</option><option value="CRT">CRT 严重</option>
          </select>
          <input type="text" v-model="runtimeKeyword" @input="onRuntimeSearch" placeholder="搜索消息、分类或异常堆栈" style="min-width:240px" />
          <button class="btn" @click="loadRuntime">刷新</button>
          <label class="small muted" style="display:flex;align-items:center;gap:5px"><input type="checkbox" v-model="autoRefresh" @change="restartTimer" /> 自动刷新（60 秒）</label>
          <span class="small muted">读取 app_data/logs 下按日分割的后端运行日志；按时间倒序，每页 {{ PAGE_SIZE }} 条，点击行可展开异常堆栈。</span>
        </div>
        <div v-if="!runtimeLogs.length" class="empty">暂无运行日志记录。</div>
        <table v-else><thead><tr><th>时间</th><th>级别</th><th>分类</th><th>消息</th><th>来源文件</th></tr></thead><tbody>
          <template v-for="l in runtimeLogs" :key="rowKey(l)">
            <tr style="cursor:pointer" @click="toggleDetail(l)">
              <td class="small">{{ l.time }}</td>
              <td><span class="tag" :class="levelClass(l.level)">{{ l.level }}</span></td>
              <td class="small">{{ l.category }}</td>
              <td class="small">{{ l.message }}</td>
              <td class="small muted">{{ l.file }}:{{ l.line }}</td>
            </tr>
            <tr v-if="expanded === rowKey(l)">
              <td colspan="5"><pre class="log-detail">{{ l.detail || '（该条日志无异常堆栈或续行）' }}</pre></td>
            </tr>
          </template>
        </tbody></table>
        <Pager :total="runtimeTotal" v-model:page="runtimePage" :page-size="PAGE_SIZE" />
      </template>
      <div class="small muted" style="margin-top:8px" v-if="lastRefresh">最近刷新：{{ lastRefresh }}（本地时间）</div>
    </div>
  </div>
</template>
