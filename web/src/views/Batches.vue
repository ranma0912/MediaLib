<script setup lang="ts">
import { ref, onMounted } from 'vue'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import { computed } from 'vue'
import Pager from '../components/Pager.vue'
import { usePaging } from '../composables/usePaging'

const store = useAppStore()
const batches = ref<any[]>([]), current = ref<any>(null)
const batchesPaging = usePaging(batches)
const currentItems = computed(() => current.value?.items || [])
const itemsPaging = usePaging(currentItems)
async function load() { try { batches.value = await api.get('/api/batches?size=100000') } catch (e) { store.error(e) } }
async function open(id: number) { try { current.value = await api.get(`/api/batches/${id}`) } catch (e) { store.error(e) } }
async function revoke(id: number) {
  try { const r = await api.post(`/api/batches/${id}/revoke`); store.notify(`撤销任务已提交：${r.taskId}`) } catch (e) { store.error(e) }
}
async function retry(id: number) {
  try { const r = await api.post(`/api/batches/${id}/retry`); store.notify(`重试任务已提交：${r.taskId}`) } catch (e) { store.error(e) }
}
onMounted(load)
</script>
<template>
  <div>
    <h2 style="margin-top:0">执行与操作批次 <span class="small muted">P-09 / FR-08</span></h2>
    <div class="grid c2">
      <div class="card">
        <div class="card-head"><h3>批次列表</h3><button class="btn" @click="load">刷新</button></div>
        <div v-if="!batches.length" class="empty">尚无操作批次。先在「重整理预演」中确认预演。</div>
        <table v-else><thead><tr><th>ID</th><th>策略</th><th>状态</th><th>时间</th><th></th></tr></thead><tbody>
          <tr v-for="b in batchesPaging.paged.value" :key="b.id">
            <td>{{ b.id }}</td><td class="small">{{ b.strategy }}</td>
            <td><span class="tag" :class="b.state === 'Done' ? 'ok' : b.state.includes('Failed') ? 'err' : 'warn'">{{ b.state }}</span></td>
            <td class="small">{{ b.created_at }}</td><td><button class="btn" @click="open(b.id)">详情</button></td>
          </tr>
        </tbody></table>
        <Pager :total="batchesPaging.total.value" v-model:page="batchesPaging.page.value" v-model:page-size="batchesPaging.pageSize.value" />
      </div>
      <div class="card">
        <div v-if="!current" class="empty">选择批次查看详情、逐文件前值/后值与撤销。</div>
        <template v-else>
          <div class="card-head"><h3>批次 #{{ current.batch.id }}</h3><button class="btn" @click="current=null">关闭</button></div>
          <div class="kv small">
            <div class="k">状态</div><div>{{ current.batch.state }}</div>
            <div class="k">统计</div><div>{{ current.batch.summary }}</div>
            <div class="k">操作者</div><div>{{ current.batch.operator }}</div>
          </div>
          <div class="toolbar" style="margin-top:12px">
            <button class="btn danger" v-if="store.can('organize')" @click="revoke(current.batch.id)">按批次撤销</button>
            <button class="btn" v-if="store.can('organize')" @click="retry(current.batch.id)">失败重试</button>
          </div>
          <table style="margin-top:10px"><thead><tr><th>操作</th><th>前值</th><th>后值</th><th>校验</th></tr></thead><tbody>
            <tr v-for="i in itemsPaging.paged.value" :key="i.id"><td><span class="tag">{{ i.op_type }}</span></td><td class="path small">{{ i.source_path }}</td><td class="path small">{{ i.target_path }}</td><td class="small">{{ i.conflict_flag ? '冲突' : 'OK' }}</td></tr>
          </tbody></table>
          <Pager :total="itemsPaging.total.value" v-model:page="itemsPaging.page.value" v-model:page-size="itemsPaging.pageSize.value" />
        </template>
      </div>
    </div>
  </div>
</template>
