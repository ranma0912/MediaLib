<script setup lang="ts">
import { ref, onMounted } from 'vue'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import Pager from '../components/Pager.vue'
import { usePaging } from '../composables/usePaging'

const store = useAppStore()
const caches = ref<any[]>([]), result = ref('')
const cachesPaging = usePaging(caches)
async function load() { try { caches.value = await api.get('/api/caches?size=100000') } catch (e) { store.error(e) } }
async function op(path: string, body?: any) {
  try { result.value = JSON.stringify(await api.post(path, body), null, 2); store.notify('操作完成'); await load() }
  catch (e) { store.error(e) }
}
async function del(id: number) { try { await api.del(`/api/caches/${id}`); await load() } catch (e) { store.error(e) } }
onMounted(load)
</script>
<template>
  <div>
    <h2 style="margin-top:0">缓存与索引维护 <span class="small muted">P-07 / P-13 · FR-05 / FR-13</span></h2>
    <div class="card">
      <h3>维护操作</h3>
      <div class="toolbar">
        <button class="btn" @click="op('/api/maintenance/reindex')">全量重建索引</button>
        <button class="btn" @click="op('/api/maintenance/repair')">校验与修复</button>
        <button class="btn" @click="op('/api/maintenance/backup')">立即备份</button>
        <button class="btn" @click="op('/api/caches/refresh')">清除全部缓存</button>
      </div>
      <pre v-if="result" class="path" style="background:#f8fafc;padding:12px;border-radius:6px;overflow:auto">{{ result }}</pre>
    </div>
    <div class="card">
      <div class="card-head"><h3>来源缓存条目</h3><span class="small muted">TMDB 缓存 ≤ 180 天；AniDB 强制本地缓存</span></div>
      <div v-if="!caches.length" class="empty">暂无缓存条目。</div>
      <table v-else><thead><tr><th>来源</th><th>缓存键</th><th>获取时间</th><th>过期时间</th><th>命中</th><th></th></tr></thead><tbody>
        <tr v-for="c in cachesPaging.paged.value" :key="c.id"><td>{{ c.source }}</td><td class="path small">{{ c.cache_key }}</td><td class="small">{{ c.fetched_at }}</td><td class="small">{{ c.expires_at }}</td><td>{{ c.hit_count }}</td><td><button class="btn" @click="del(c.id)">清除</button></td></tr>
      </tbody></table>
      <Pager :total="cachesPaging.total.value" v-model:page="cachesPaging.page.value" v-model:page-size="cachesPaging.pageSize.value" />
    </div>
  </div>
</template>
