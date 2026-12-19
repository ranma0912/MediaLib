<script setup lang="ts">
import { onMounted, onUnmounted, ref, computed } from 'vue'
import { useRouter } from 'vue-router'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import Pager from '../components/Pager.vue'
import { usePaging } from '../composables/usePaging'

const store = useAppStore()
const router = useRouter()
const data = ref<any>(null)
const resources = computed(() => data.value?.resources || null)
const watcherRows = computed(() => Object.entries(data.value?.watchers || {}).map(([k, v]: any) => ({ key: k, ...v })))
const alertRows = computed(() => data.value?.recentAlerts || [])
const watcherPaging = usePaging(watcherRows), alertPaging = usePaging(alertRows)

let refreshTimer: number | undefined
let refreshFailed = false
async function load(silent = false) {
  try {
    data.value = await api.get('/api/dashboard')
    refreshFailed = false
  } catch (e) {
    if (!silent || !refreshFailed) store.error(e)
    refreshFailed = true
  }
}
onMounted(async () => {
  await load()
  refreshTimer = window.setInterval(() => load(true), 3000)
})
onUnmounted(() => {
  if (refreshTimer !== undefined) window.clearInterval(refreshTimer)
})

function openAlert(a: any) {
  if (!a?.id) return
  router.push({ path: '/logs', query: { focus: a.id } })
}

function fmtBytes(v: any) {
  const n = Number(v || 0)
  if (!Number.isFinite(n)) return '—'
  const units = ['B', 'KB', 'MB', 'GB', 'TB']
  let i = 0, x = n
  while (x >= 1024 && i < units.length - 1) { x /= 1024; i++ }
  return `${x.toFixed(i === 0 ? 0 : 1)} ${units[i]}`
}
function fmtRate(v: any) { return `${fmtBytes(v)}/s` }
function fmtNum(v: any, digits = 1) {
  const n = Number(v || 0)
  return Number.isFinite(n) ? n.toFixed(digits) : '—'
}
function clampPct(v: any) {
  const n = Number(v || 0)
  return Number.isFinite(n) ? Math.max(0, Math.min(100, n)) : 0
}
</script>
<template>
  <div>
    <h2 style="margin-top:0">概览仪表盘</h2>
    <div v-if="!data" class="card empty">加载中…</div>
    <template v-else>
      <div class="grid c4">
        <div class="stat"><div class="label">服务状态</div><div class="value hl">{{ data.health.status }}</div><div class="small muted">运行 {{ data.health.uptimeSeconds }} 秒</div></div>
        <div class="stat"><div class="label">媒体文件</div><div class="value">{{ data.health.files }}</div><div class="small muted">索引 {{ data.health.ftsRows }} 条</div></div>
        <div class="stat"><div class="label">待确认匹配</div><div class="value">{{ data.health.pendingMatches }}</div><div class="small muted">待处理事件 {{ data.health.pendingEvents }}</div></div>
        <div class="stat"><div class="label">运行中任务</div><div class="value">{{ data.activeTasks }}</div><div class="small muted">24h 错误 {{ data.health.errorsLast24h }}</div></div>
      </div>

      <div class="card" style="margin-top:16px">
        <div class="card-head"><h3>服务资源监控</h3><span class="small muted">进程级 · 每 3 秒刷新 · PID {{ resources?.processId ?? '—' }}</span></div>
        <div v-if="!resources" class="empty small">资源数据采集中…</div>
        <template v-else>
          <div class="grid c4 resource-grid">
            <div class="stat resource-stat">
              <div class="label">内存占用（工作集）</div>
              <div class="value">{{ fmtBytes(resources.memory.workingSetBytes) }}</div>
              <div class="small muted">私有 {{ fmtBytes(resources.memory.privateBytes) }} · 托管 {{ fmtBytes(resources.memory.managedBytes) }}</div>
              <div class="small muted">虚拟 {{ fmtBytes(resources.memory.virtualBytes) }}</div>
            </div>
            <div class="stat resource-stat">
              <div class="label">CPU 占用（按总核数折算）</div>
              <div class="value">{{ fmtNum(resources.cpu.percent) }}%</div>
              <div class="small muted">逻辑核 {{ resources.processorCount }} · 线程 {{ resources.cpu.threads }}</div>
              <div class="small muted">累计 {{ fmtNum(resources.cpu.totalSeconds) }}s</div>
              <div class="metric-bar"><i :style="{ width: clampPct(resources.cpu.percent) + '%' }"></i></div>
            </div>
            <div class="stat resource-stat">
              <div class="label">磁盘 IO（进程）</div>
              <template v-if="resources.diskIo.available">
                <div class="value">{{ fmtRate(resources.diskIo.readBytesPerSec) }}</div>
                <div class="small muted">写入 {{ fmtRate(resources.diskIo.writeBytesPerSec) }}</div>
                <div class="small muted">读 {{ fmtNum(resources.diskIo.readOpsPerSec) }} / 写 {{ fmtNum(resources.diskIo.writeOpsPerSec) }} 次每秒</div>
                <div class="small muted">累计 读 {{ fmtBytes(resources.diskIo.readBytesTotal) }} · 写 {{ fmtBytes(resources.diskIo.writeBytesTotal) }}</div>
              </template>
              <template v-else>
                <div class="value">—</div>
                <div class="small muted">不可用：{{ resources.diskIo.reason }}</div>
              </template>
            </div>
            <div class="stat resource-stat">
              <div class="label">磁盘容量（app_data 所在盘）</div>
              <template v-if="resources.disk.available">
                <div class="value">{{ fmtNum(resources.disk.usedPercent) }}%</div>
                <div class="small muted">已用 {{ fmtBytes(resources.disk.usedBytes) }} / {{ fmtBytes(resources.disk.totalBytes) }}</div>
                <div class="small muted">可用 {{ fmtBytes(resources.disk.freeBytes) }} · {{ resources.disk.path }}</div>
                <div class="metric-bar" :class="{ warn: resources.disk.usedPercent >= 70 && resources.disk.usedPercent < 85, danger: resources.disk.usedPercent >= 85 }"><i :style="{ width: clampPct(resources.disk.usedPercent) + '%' }"></i></div>
              </template>
              <template v-else>
                <div class="value">—</div>
                <div class="small muted">不可用：{{ resources.disk.error }}</div>
              </template>
            </div>
          </div>
          <div class="small muted" style="margin-top:10px">
            首次打开时速率为 0，刷新后显示间隔速率；当前采样间隔 {{ fmtNum(resources.intervalSeconds, 2) }}s。
          </div>
        </template>
      </div>

      <div class="grid c2" style="margin-top:16px">
        <div class="card">
          <div class="card-head"><h3>扫描根监控健康</h3><span class="small muted">FR-15 / P-14</span></div>
          <div v-if="!watcherRows.length" class="empty small">尚未启用监控；在「系统设置 → 监控与自动整理」中开启。</div>
          <template v-else>
            <table><thead><tr><th>扫描根</th><th>状态</th><th>最近事件</th></tr></thead><tbody>
              <tr v-for="v in watcherPaging.paged.value" :key="v.key"><td class="path">{{ v.key }}</td><td>{{ v.enabled ? '运行中' : (v.error || '已停用') }}</td><td>{{ v.at || '—' }}</td></tr>
            </tbody></table>
            <Pager :total="watcherPaging.total.value" v-model:page="watcherPaging.page.value" :page-size="30" />
          </template>
        </div>
        <div class="card">
          <div class="card-head"><h3>最近错误与告警</h3><router-link class="small" to="/logs">查看全部 →</router-link></div>
          <div class="small muted" style="margin-bottom:6px">仅展示最严重错误（Error / Critical），点击条目跳转到日志中心对应记录。</div>
          <div v-if="!alertRows.length" class="empty small">最近没有严重错误。</div>
          <template v-else>
            <table><thead><tr><th>发生时间</th><th>级别</th><th>分类</th><th>错误信息概要</th></tr></thead><tbody>
              <tr v-for="a in alertPaging.paged.value" :key="a.id" style="cursor:pointer" @click="openAlert(a)">
                <td class="small">{{ a.time }}</td>
                <td><span class="tag err">{{ a.level }}</span></td>
                <td class="small">{{ a.category || '—' }}</td>
                <td class="small">{{ a.summary }}</td>
              </tr>
            </tbody></table>
            <Pager :total="alertPaging.total.value" v-model:page="alertPaging.page.value" :page-size="30" />
          </template>
        </div>
      </div>
      <div class="card">
        <h3>合规与边界</h3>
        <div class="kv">
          <div class="k">TMDB 声明</div><div>{{ data.compliance.statement }} <a :href="data.compliance.logoLink" target="_blank">TMDB</a></div>
          <div class="k">产品边界</div><div>仅媒体文件管理：不播放、不改写媒体文件内容与容器内元数据、无本地客户端。</div>
        </div>
      </div>
    </template>
  </div>
</template>
