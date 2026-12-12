<script setup lang="ts">
import { ref, onMounted } from 'vue'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import Pager from '../components/Pager.vue'
import { usePaging } from '../composables/usePaging'

const store = useAppStore()
const events = ref<any[]>([]), health = ref<any>({}), state = ref('')
const eventsPaging = usePaging(events)
async function load() {
  try {
    events.value = await api.get(`/api/watch/events?size=100000&state=${state.value}`)
    health.value = await api.get('/api/watch/health')
  } catch (e) { store.error(e) }
}
async function reconcile() { try { const r = await api.post('/api/watch/reconcile'); store.notify(`补漏扫描任务：${r.taskId}`) } catch (e) { store.error(e) } }
onMounted(load)
</script>
<template>
  <div>
    <h2 style="margin-top:0">监控事件中心与健康 <span class="small muted">P-10 / P-14 · FR-15</span></h2>
    <div class="card">
      <div class="card-head"><h3>扫描根健康</h3><button class="btn" v-if="store.can('watch')" @click="reconcile">手动补漏扫描</button></div>
      <div v-if="!Object.keys(health).length" class="empty small">尚未启用实时监控（默认关闭，可在系统设置中开启）。</div>
      <table v-else><thead><tr><th>扫描根</th><th>状态</th><th>最近事件</th></tr></thead><tbody>
        <tr v-for="(v,k) in health" :key="k"><td class="path small">{{ k }}</td><td>{{ v.enabled ? '运行中' : (v.error || '停用') }}</td><td class="small">{{ v.at || v.lastError || '—' }}</td></tr>
      </tbody></table>
    </div>
    <div class="card">
      <div class="toolbar">
        <select v-model="state" @change="load"><option value="">全部状态</option><option value="WaitingStable">等待稳定</option><option value="Stable">已稳定</option><option value="Suppressed">已抑制</option><option value="Processed">已处理</option><option value="Timeout">超时</option></select>
        <button class="btn" @click="load">刷新</button>
        <span class="small muted">同一路径在防抖窗口内多次事件合并为一条；写入期间不触发整理。</span>
      </div>
      <div v-if="!events.length" class="empty">暂无监控事件。</div>
      <table v-else><thead><tr><th>ID</th><th>路径</th><th>类型</th><th>稳定状态</th><th>次数</th><th>关联批次</th></tr></thead><tbody>
        <tr v-for="e in eventsPaging.paged.value" :key="e.id"><td>{{ e.id }}</td><td class="path small">{{ e.path }}</td><td>{{ e.event_type }}</td><td><span class="tag" :class="e.stable_state === 'Stable' ? 'ok' : e.stable_state === 'Timeout' ? 'err' : 'warn'">{{ e.stable_state }}</span></td><td>{{ e.event_count }}</td><td>{{ e.batch_id || '—' }}</td></tr>
      </tbody></table>
      <Pager :total="eventsPaging.total.value" v-model:page="eventsPaging.page.value" v-model:page-size="eventsPaging.pageSize.value" />
    </div>
  </div>
</template>
