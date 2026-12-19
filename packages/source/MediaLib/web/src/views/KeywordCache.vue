<script setup lang="ts">
import { ref, onMounted } from 'vue'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import Pager from '../components/Pager.vue'
import { usePaging } from '../composables/usePaging'

const store = useAppStore()
const rows = ref<any[]>([])
const paging = usePaging(rows)
const result = ref('')
const busy = ref(false)

async function load() {
  try { rows.value = await api.get('/api/keyword-cache?size=100000') } catch (e) { store.error(e) }
}
async function op(path: string) {
  if (busy.value) return
  busy.value = true
  try {
    const r = await api.post(path)
    result.value = JSON.stringify(r, null, 2)
    store.notify('操作完成')
    await load()
  } catch (e) { store.error(e) } finally { busy.value = false }
}
async function del(id: number) {
  try { await api.del(`/api/keyword-cache/${id}`); await load() } catch (e) { store.error(e) }
}
onMounted(load)
</script>
<template>
  <div>
    <h2 style="margin-top:0">检索关键词对照缓存 <span class="small muted">确认入库结果复用 · 过期自动退出</span></h2>
    <div class="card">
      <div class="card-head"><h3>缓存管理</h3><span class="small muted">同一关键词 + 文件名 + 作品仅保留最新一条；有效期跟随「匹配缓存有效期（天）」</span></div>
      <div class="toolbar">
        <button class="btn" :disabled="busy" @click="op('/api/keyword-cache/purge')">清理过期记录</button>
        <button class="btn" :disabled="busy" @click="op('/api/keyword-cache/clear')">清除全部缓存</button>
        <button class="btn" @click="load">刷新列表</button>
      </div>
      <pre v-if="result" class="path" style="background:#f8fafc;padding:12px;border-radius:6px;overflow:auto">{{ result }}</pre>
    </div>
    <div class="card">
      <div class="card-head"><h3>对照记录</h3><span class="small muted">共 {{ paging.total.value }} 条 · 命中即置顶历史作品，仍继续检索外部来源</span></div>
      <div v-if="!rows.length" class="empty">暂无对照记录。</div>
      <table v-else><thead><tr><th>检索关键词</th><th>文件名</th><th>作品类型</th><th>ID 来源</th><th>作品 ID</th><th>作品名称</th><th>入库时间</th><th>过期时间</th><th>命中</th><th></th></tr></thead><tbody>
        <tr v-for="c in paging.paged.value" :key="c.id">
          <td class="small">{{ c.keyword }}</td>
          <td class="path small">{{ c.filePath }}</td>
          <td class="small">{{ c.type }}</td>
          <td class="small">{{ c.idSource }}</td>
          <td class="small">{{ c.externalId }}</td>
          <td class="small">{{ c.title }}</td>
          <td class="small">{{ c.confirmedAt }}</td>
          <td class="small">{{ c.expiresAt }}</td>
          <td>{{ c.hitCount }}</td>
          <td><button class="btn" @click="del(c.id)">清除</button></td>
        </tr>
      </tbody></table>
      <Pager :total="paging.total.value" v-model:page="paging.page.value" :page-size="30" />
    </div>
  </div>
</template>
