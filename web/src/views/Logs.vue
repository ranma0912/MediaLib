<script setup lang="ts">
import { ref, onMounted } from 'vue'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import Pager from '../components/Pager.vue'
import { usePaging } from '../composables/usePaging'

const store = useAppStore()
const logs = ref<any[]>([]), level = ref(''), errorCode = ref('')
const logsPaging = usePaging(logs)
async function load() {
  try { logs.value = await api.get(`/api/logs?level=${level.value}&errorCode=${errorCode.value}&size=100000`) } catch (e) { store.error(e) }
}
async function exportLogs() {
  const res = await fetch('/api/logs/export', { credentials: 'same-origin' })
  const blob = await res.blob()
  const a = document.createElement('a'); a.href = URL.createObjectURL(blob); a.download = 'task-logs.json'; a.click()
}
onMounted(load)
</script>
<template>
  <div>
    <h2 style="margin-top:0">日志与错误中心 <span class="small muted">P-12 / FR-12</span></h2>
    <div class="card">
      <div class="toolbar">
        <select v-model="level" @change="load"><option value="">全部级别</option><option value="Info">Info</option><option value="Warning">Warning</option><option value="Error">Error</option><option value="Critical">Critical</option></select>
        <select v-model="errorCode" @change="load"><option value="">全部错误分类</option><option value="E-NET">E-NET 网络</option><option value="E-AUTH">E-AUTH 凭据/授权</option><option value="E-RATE">E-RATE 限流</option><option value="E-FILE">E-FILE 文件权限</option><option value="E-VOLUME">E-VOLUME 卷</option><option value="E-SPACE">E-SPACE 空间</option><option value="E-LINKLIMIT">E-LINKLIMIT 链接数</option><option value="E-CONFLICT">E-CONFLICT 冲突</option><option value="E-PATH">E-PATH 路径</option><option value="E-INDEX">E-INDEX 索引</option></select>
        <button class="btn" @click="load">刷新</button><button class="btn" @click="exportLogs">导出日志</button>
      </div>
      <div v-if="!logs.length" class="empty">暂无日志记录。</div>
      <table v-else><thead><tr><th>时间</th><th>级别</th><th>任务</th><th>分类</th><th>消息</th><th>文件</th></tr></thead><tbody>
        <tr v-for="l in logsPaging.paged.value" :key="l.id">
          <td class="small">{{ l.created_at }}</td><td>{{ l.level }}</td><td class="path small">{{ l.task_id }}</td>
          <td><span class="tag" :class="l.error_code ? 'err' : ''">{{ l.error_code || '—' }}</span></td>
          <td class="small">{{ l.message }}</td><td class="path small">{{ l.file || '' }}</td>
        </tr>
      </tbody></table>
      <Pager :total="logsPaging.total.value" v-model:page="logsPaging.page.value" v-model:page-size="logsPaging.pageSize.value" />
    </div>
  </div>
</template>
