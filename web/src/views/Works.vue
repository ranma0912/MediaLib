<script setup lang="ts">
import { ref, onMounted } from 'vue'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import Pager from '../components/Pager.vue'
import { usePaging } from '../composables/usePaging'

const store = useAppStore()
const works = ref<any[]>([]), selected = ref<any>(null), episodes = ref<any[]>([]), cast = ref<any[]>([])
const worksPaging = usePaging(works), episodePaging = usePaging(episodes)
const editTitle = ref(''), editOverview = ref('')
async function load() { try { works.value = await api.get('/api/works?size=100000') } catch (e) { store.error(e) } }
async function open(w: any) {
  selected.value = w; editTitle.value = w.title; editOverview.value = w.overview || ''
  try {
    episodes.value = await api.get(`/api/works/${w.id}/episodes`)
    cast.value = await api.get(`/api/works/${w.id}/cast`)
  } catch (e) { store.error(e) }
}
async function save() {
  try {
    await api.patch(`/api/works/${selected.value.id}`, { title: editTitle.value, overview: editOverview.value, protectedFields: '["title","overview"]' })
    store.notify('字段已保存并标记人工编辑保护'); await load()
  } catch (e) { store.error(e) }
}
onMounted(load)
</script>
<template>
  <div>
    <h2 style="margin-top:0">作品 / 剧集 / 演职员档案 <span class="small muted">P-04 / FR-06</span></h2>
    <div class="grid c2">
      <div class="card">
        <div class="card-head"><h3>作品列表</h3><button class="btn" @click="load">刷新</button></div>
        <div v-if="!works.length" class="empty">尚无作品档案。完成匹配确认后自动入库。</div>
        <table v-else><thead><tr><th>片名</th><th>类型</th><th>年份</th><th>来源</th></tr></thead><tbody>
          <tr v-for="w in worksPaging.paged.value" :key="w.id" @click="open(w)" style="cursor:pointer">
            <td>{{ w.title }}<div class="small muted">{{ w.original_title }}</div></td><td><span class="tag">{{ w.type }}</span></td><td>{{ w.year }}</td><td class="small">{{ w.source }}:{{ w.external_id }}</td>
          </tr>
        </tbody></table>
        <Pager :total="worksPaging.total.value" v-model:page="worksPaging.page.value" v-model:page-size="worksPaging.pageSize.value" />
      </div>
      <div class="card">
        <div v-if="!selected" class="empty">选择左侧作品查看详情与编辑字段。</div>
        <template v-else>
          <div class="card-head"><h3>{{ selected.title }}</h3><button class="btn" @click="selected=null">关闭</button></div>
          <div class="kv">
            <div class="k">原名</div><div>{{ selected.original_title || '—' }}</div>
            <div class="k">剧集数 / 季数</div><div>{{ selected.episode_count || '—' }} / {{ selected.season_count || '—' }}</div>
            <div class="k">获取时间</div><div class="small">{{ selected.fetched_at }}</div>
            <div class="k">保护字段</div><div class="small">{{ selected.protected_fields || '无' }}</div>
          </div>
          <div v-if="store.can('match')" style="margin-top:14px">
            <label class="small muted">发行片名（人工编辑受保护）</label><input v-model="editTitle" type="text" style="width:100%" />
            <label class="small muted" style="display:block;margin-top:8px">简介</label><textarea v-model="editOverview" rows="3" style="width:100%"></textarea>
            <button class="btn primary" style="margin-top:10px" @click="save">保存字段</button>
          </div>
          <h3 style="margin-top:18px">剧集（{{ episodes.length }}）</h3>
          <div v-if="!episodes.length" class="small muted">无剧集信息。</div>
          <template v-else>
            <table><thead><tr><th>S</th><th>E</th><th>剧集名</th></tr></thead><tbody><tr v-for="e in episodePaging.paged.value" :key="e.id"><td>{{ e.season_no }}</td><td>{{ e.episode_no }}</td><td class="small">{{ e.title }}</td></tr></tbody></table>
            <Pager :total="episodePaging.total.value" v-model:page="episodePaging.page.value" v-model:page-size="episodePaging.pageSize.value" />
          </template>
          <h3 style="margin-top:18px">主演 / 角色（{{ cast.length }}）</h3>
          <div class="small muted" v-if="!cast.length">无演职员记录。</div>
          <div v-else class="small"><span class="tag" v-for="(c,i) in cast.slice(0,40)" :key="i">{{ c.name }} · {{ c.role_name }}</span></div>
        </template>
      </div>
    </div>
  </div>
</template>
