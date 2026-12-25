<script setup lang="ts">
import { ref, onMounted } from 'vue'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import Pager from '../components/Pager.vue'
import WorkDetailDialog from '../components/WorkDetailDialog.vue'

const store = useAppStore()
const q = ref(''), actor = ref(''), type = ref(''), year = ref(''), container = ref(''), status = ref('')
const page = ref(1), size = ref(30), data = ref<any>({ items: [], total: 0 }), loading = ref(false)

async function search() {
  loading.value = true
  try {
    const params = new URLSearchParams({ q: q.value, page: '' + page.value, size: '' + size.value })
    for (const [k, v] of Object.entries({ actor: actor.value, type: type.value, year: year.value, container: container.value, status: status.value }))
      if (v) params.set(k, v)
    data.value = await api.get('/api/search/works?' + params)
  } catch (e) { store.error(e) } finally { loading.value = false }
}
onMounted(search)
function resetSearch() { page.value = 1; search() }
async function exportResult() {
  try {
    const res = await fetch('/api/search/export?q=' + encodeURIComponent(q.value), { credentials: 'same-origin' })
    const blob = await res.blob()
    const a = document.createElement('a'); a.href = URL.createObjectURL(blob); a.download = 'search-result.json'; a.click()
  } catch (e) { store.error(e) }
}
const statusLabel: Record<string, string> = { Organized: '已整理', Confirmed: '已确认', Pending: '待匹配', Unknown: '未知' }
// 已确认作品封面从库内 blob 读取（按 work_id 一份）；无封面显示占位
const posterSrc = (workId: number) => `/api/search/poster?workId=${workId}`

// 点击检索结果行弹出作品档案详情；列表仅含已完成匹配的作品。
const dialog = ref<{ workId: number, row: any } | null>(null)
function openDetail(r: any) { dialog.value = { workId: Number(r.workId) || 0, row: r } }
</script>
<template>
  <div>
    <h2 style="margin-top:0">媒体检索 <span class="small muted">FTS5 · 每部剧集/电影一行 · 点击列表行查看档案详情</span></h2>
    <div class="card">
      <div class="toolbar search-toolbar">
        <input v-model="q" type="text" placeholder="输入片名、剧情片段、角色名或主演名（支持单字 / 两字 / 中英混合）" @keyup.enter="resetSearch" />
        <button class="btn primary" :disabled="loading" @click="resetSearch">检索</button>
        <button class="btn" @click="exportResult">导出</button>
      </div>
      <div class="toolbar">
        <select v-model="type" @change="resetSearch"><option value="">全部类型</option><option value="movie">电影</option><option value="tv">剧集</option><option value="anime">动画</option></select>
        <input v-model="year" type="text" placeholder="年份" style="width:90px" @change="resetSearch" />
        <input v-model="actor" type="text" placeholder="主演 / 角色" style="width:150px" @change="resetSearch" />
        <input v-model="container" type="text" placeholder="容器 mkv" style="width:120px" @change="resetSearch" />
        <select v-model="status" @change="resetSearch"><option value="">全部状态</option><option value="Confirmed">已匹配</option><option value="Organized">已整理</option></select>
      </div>
      <div class="toolbar"><span class="small muted">共 {{ data.total }} 部作品</span></div>
      <div v-if="!data.items.length" class="empty">没有匹配结果。可先到「文件清单」触发扫描并完成匹配。</div>
      <div v-else class="table-scroll">
      <table class="search-table">
        <thead><tr><th class="title-col">片名</th><th class="hit-col">命中片名</th><th class="date-col">发行日期</th><th class="overview-col">简介</th><th class="cast-col">主演</th><th class="roles-col">角色</th><th class="status-col">状态</th></tr></thead>
        <tbody>
          <tr v-for="r in data.items" :key="r.key" @click="openDetail(r)" style="cursor:pointer" title="点击查看作品档案详情">
            <td class="title-cell">{{ r.parsedTitle }}</td>
            <td class="poster-cell">
              <div v-if="r.hasPoster && r.workId" class="poster-frame"><img :src="posterSrc(r.workId)" :alt="r.hitTitle" loading="lazy" /></div>
              <div v-else class="poster-placeholder">无封面</div>
              <div v-html="r.hitTitle || '—'" class="poster-hit"></div>
              <div class="muted small">{{ statusLabel[r.status] || r.status }}<template v-if="r.fileCount > 1"> · {{ r.fileCount }} 个文件</template></div>
            </td>
            <td class="small date-cell">{{ r.releaseDate || '—' }}</td>
            <td class="small"><div class="clamp6 overview-text">{{ r.overview || '—' }}</div></td>
            <td class="small"><div class="clamp6 cast-text">{{ r.cast || '—' }}</div></td>
            <td class="small"><div class="clamp6 roles-text">{{ r.roles || '—' }}</div></td>
            <td class="small"><span class="tag" :class="r.status === 'Organized' ? 'ok' : ''">{{ statusLabel[r.status] || r.status }}</span><div class="muted small" v-if="r.fileCount > 1">{{ r.fileCount }} 个文件</div></td>
          </tr>
        </tbody>
      </table>
      </div>
      <Pager :total="data.total" v-model:page="page" :page-size="30" @update:page="search" />
    </div>
    <WorkDetailDialog v-if="dialog" :work-id="dialog.workId" :file-row="dialog.row" @close="dialog = null" />
  </div>
</template>
<style scoped>
/* 检索工具栏：靠左、总宽不超过页面 60%，不再由输入框撑满整行 */
.search-toolbar { max-width: 60%; }
.search-toolbar input[type=text] { flex: 1 1 auto; min-width: 220px; }
/* 列表列头：居中、黑色加粗 */
table th { text-align: center; color: #000000; font-weight: 700; white-space: nowrap; }
/* 固定布局：命中片名列 132px，片名列限定为它的 3 倍；简介列为唯一弹性列，随列表宽度伸缩 */
.table-scroll { overflow-x: auto; }
.search-table { --hit-col: 132px; table-layout: fixed; width: 100%; min-width: 1280px; }
.title-col { width: calc(var(--hit-col) * 3); }
.title-cell { word-break: break-word; overflow-wrap: anywhere; }
.hit-col { width: var(--hit-col); }
/* 发行日期单行完整显示；简介弹性、主演/角色固定并限制为 6 行 */
.date-col { width: 132px; }
.date-cell { white-space: nowrap; }
.overview-col { width: auto; }
.cast-col, .roles-col { width: 160px; }
.status-col { width: 100px; }
.clamp6 { display: -webkit-box; -webkit-line-clamp: 6; -webkit-box-orient: vertical; overflow: hidden; word-break: break-word; }
.cast-text, .roles-text { max-width: 160px; }
/* 命中片名列：封面在上（2:3）、命中片名与状态在下，整体居中 */
.poster-cell { width: var(--hit-col); text-align: center; vertical-align: top; }
.poster-frame { width: 84px; height: 126px; margin: 0 auto 8px; border: 1px solid var(--line); border-radius: 5px; overflow: hidden; background: #eef0f4; }
.poster-frame img { width: 100%; height: 100%; object-fit: cover; display: block; }
.poster-placeholder { width: 84px; height: 126px; margin: 0 auto 8px; border: 1px dashed var(--line); border-radius: 5px; background: #fafbfc; color: #b6bdc9; display: flex; align-items: center; justify-content: center; font-size: 12px; }
.poster-hit { font-weight: 600; line-height: 1.4; word-break: break-all; margin-bottom: 3px; }
</style>
