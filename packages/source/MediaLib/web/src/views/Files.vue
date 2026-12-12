<script setup lang="ts">
import { ref, onMounted, onUnmounted } from 'vue'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import Pager from '../components/Pager.vue'
import { usePaging } from '../composables/usePaging'

const store = useAppStore()
const files = ref<any[]>([]), detail = ref<any>(null), matches = ref<any[]>([]), loading = ref(false)
const filePaging = usePaging(files), matchPaging = usePaging(matches)
const REFRESH_MS = 3 * 60 * 1000
let timer: number | undefined
async function load() {
  loading.value = true
  try { files.value = await api.get('/api/files?size=100000') } catch (e) { store.error(e) } finally { loading.value = false }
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
onUnmounted(() => { if (timer !== undefined) { window.clearInterval(timer); timer = undefined } })
</script>
<template>
  <div>
    <h2 style="margin-top:0">文件清单与索引状态 <span class="small muted">P-05 / FR-01</span></h2>
    <div class="card">
      <div class="toolbar">
        <button class="btn primary" v-if="store.can('organize')" @click="scan(true)">增量扫描</button>
        <button class="btn" v-if="store.can('organize')" @click="scan(false)">全量扫描</button>
        <button class="btn" @click="load">刷新列表</button>
        <span class="small muted">本列表仅显示源目录扫描结果，路径与各属性均为源文件信息；是否整理仅以「整理」状态标记。每 3 分钟自动刷新；扫描根与排除规则在「系统设置 → 扫描根」中配置。</span>
      </div>
      <div v-if="!files.length" class="empty">尚未扫描到文件。配置扫描根后执行扫描。</div>
      <table v-else>
        <thead><tr><th>ID</th><th>源文件路径</th><th>片名（文件名）</th><th>剧集数</th><th>容器</th><th>大小</th><th>扫描 / 匹配 / 整理</th></tr></thead>
        <tbody>
          <tr v-for="f in filePaging.paged.value" :key="f.id" style="cursor:pointer" @click="open(f)">
            <td>{{ f.id }}</td><td class="path small">{{ f.path }}</td><td class="small">{{ f.parsed_title || '—' }}</td><td class="small">{{ episodeLabel(f) }}</td><td>{{ f.ext }}</td><td class="small">{{ fm(f.size || 0) }}</td>
            <td class="small"><span class="tag">{{ f.scan_state }}</span><span class="tag" :class="f.match_state === 'Confirmed' ? 'ok' : 'warn'">{{ f.match_state }}</span><span class="tag" :class="f.organize_state === 'Organized' ? 'ok' : ''">{{ f.organize_state }}</span></td>
          </tr>
        </tbody>
      </table>
      <Pager :total="filePaging.total.value" v-model:page="filePaging.page.value" v-model:page-size="filePaging.pageSize.value" />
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
      <Pager :total="matchPaging.total.value" v-model:page="matchPaging.page.value" v-model:page-size="matchPaging.pageSize.value" />
    </div>
  </div>
</template>
