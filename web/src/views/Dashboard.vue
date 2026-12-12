<script setup lang="ts">
import { onMounted, ref, computed } from 'vue'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import Pager from '../components/Pager.vue'
import { usePaging } from '../composables/usePaging'

const store = useAppStore()
const data = ref<any>(null)
const watcherRows = computed(() => Object.entries(data.value?.watchers || {}).map(([k, v]: any) => ({ key: k, ...v })))
const alertRows = computed(() => data.value?.recentAlerts || [])
const watcherPaging = usePaging(watcherRows), alertPaging = usePaging(alertRows)
onMounted(async () => {
  try { data.value = await api.get('/api/dashboard') } catch (e) { store.error(e) }
})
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
      <div class="grid c2" style="margin-top:16px">
        <div class="card">
          <div class="card-head"><h3>扫描根监控健康</h3><span class="small muted">FR-15 / P-14</span></div>
          <div v-if="!watcherRows.length" class="empty small">尚未启用监控；在「系统设置 → 监控与自动整理」中开启。</div>
          <template v-else>
            <table><thead><tr><th>扫描根</th><th>状态</th><th>最近事件</th></tr></thead><tbody>
              <tr v-for="v in watcherPaging.paged.value" :key="v.key"><td class="path">{{ v.key }}</td><td>{{ v.enabled ? '运行中' : (v.error || '已停用') }}</td><td>{{ v.at || '—' }}</td></tr>
            </tbody></table>
            <Pager :total="watcherPaging.total.value" v-model:page="watcherPaging.page.value" v-model:page-size="watcherPaging.pageSize.value" />
          </template>
        </div>
        <div class="card">
          <div class="card-head"><h3>最近错误与告警</h3><router-link class="small" to="/logs">查看全部 →</router-link></div>
          <div v-if="!alertRows.length" class="empty small">最近没有错误。</div>
          <template v-else>
            <table><thead><tr><th>时间</th><th>类别</th><th>消息</th></tr></thead><tbody>
              <tr v-for="a in alertPaging.paged.value" :key="a.id"><td class="small">{{ a.created_at }}</td><td><span class="tag err">{{ a.error_code || a.level }}</span></td><td class="small">{{ a.message }}</td></tr>
            </tbody></table>
            <Pager :total="alertPaging.total.value" v-model:page="alertPaging.page.value" v-model:page-size="alertPaging.pageSize.value" />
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
