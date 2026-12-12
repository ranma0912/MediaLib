<script setup lang="ts">
import { ref, onMounted } from 'vue'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import Pager from '../components/Pager.vue'
import { usePaging } from '../composables/usePaging'

const store = useAppStore()
const tasks = ref<any[]>([]), state = ref('')
const tasksPaging = usePaging(tasks)
async function load() { try { tasks.value = await api.get(`/api/tasks?size=100000&state=${state.value}`) } catch (e) { store.error(e) } }
async function act(id: string, op: string) {
  try { await api.post(`/api/tasks/${id}/${op}`); store.notify(`已提交：${op}`); await load() } catch (e) { store.error(e) }
}
onMounted(load)
</script>
<template>
  <div>
    <h2 style="margin-top:0">任务队列与进度 <span class="small muted">P-11 / FR-12 · 进度由 SignalR 实时推送</span></h2>
    <div class="card">
      <div class="toolbar">
        <select v-model="state" @change="load"><option value="">全部状态</option><option value="Queued">排队</option><option value="Running">运行中</option><option value="Completed">已完成</option><option value="Failed">失败</option><option value="Paused">已暂停</option></select>
        <button class="btn" @click="load">刷新</button>
      </div>
      <div v-if="!tasks.length" class="empty">暂无任务记录。</div>
      <table v-else><thead><tr><th>任务 ID</th><th>类型</th><th>状态</th><th>进度</th><th>创建时间</th><th>操作</th></tr></thead><tbody>
        <tr v-for="t in tasksPaging.paged.value" :key="t.id">
          <td class="path small">{{ t.id }}</td><td>{{ t.type }}</td><td><span class="tag" :class="t.state === 'Failed' ? 'err' : t.state === 'Completed' ? 'ok' : 'warn'">{{ t.state }}</span></td>
          <td class="small">{{ t.progress }}% {{ t.stage }}</td><td class="small">{{ t.created_at }}</td>
          <td class="small">
            <button v-if="t.state === 'Queued'" class="btn" @click="act(t.id,'pause')">暂停</button>
            <button v-if="t.state === 'Paused'" class="btn" @click="act(t.id,'resume')">继续</button>
            <button v-if="['Queued','Running'].includes(t.state)" class="btn danger" @click="act(t.id,'cancel')">取消</button>
          </td>
        </tr>
      </tbody></table>
      <Pager :total="tasksPaging.total.value" v-model:page="tasksPaging.page.value" v-model:page-size="tasksPaging.pageSize.value" />
    </div>
  </div>
</template>
