<script setup lang="ts">
import { ref, onMounted, onUnmounted } from 'vue'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import Pager from './Pager.vue'
import { usePaging } from '../composables/usePaging'

const props = defineProps<{ workId: number; fileRow?: any }>()
const emit = defineEmits<{ close: [] }>()

const store = useAppStore()
const work = ref<any>(null)
const episodes = ref<any[]>([])
const cast = ref<any[]>([])
const episodePaging = usePaging(episodes)
const loading = ref(true)
const editTitle = ref('')
const editOverview = ref('')
const saving = ref(false)

// 检索结果里的命中片名带高亮标记，档案弹窗只展示纯文本。
function plain(v: any) { return String(v || '').replace(/<[^>]*>/g, '') }

async function load() {
  if (!props.workId) { loading.value = false; return }
  loading.value = true
  try {
    work.value = await api.get(`/api/works/${props.workId}`)
    editTitle.value = work.value.title || ''
    editOverview.value = work.value.overview || ''
    const [ep, ca] = await Promise.all([
      api.get(`/api/works/${props.workId}/episodes`),
      api.get(`/api/works/${props.workId}/cast`)
    ])
    episodes.value = Array.isArray(ep) ? ep : []
    cast.value = Array.isArray(ca) ? ca : []
  } catch (e) { store.error(e) } finally { loading.value = false }
}

async function save() {
  if (!work.value) return
  saving.value = true
  try {
    await api.patch(`/api/works/${props.workId}`, {
      title: editTitle.value,
      overview: editOverview.value,
      protectedFields: '["title","overview"]'
    })
    store.notify('字段已保存并标记人工编辑保护')
    await load()
  } catch (e) { store.error(e) } finally { saving.value = false }
}

function onKey(e: KeyboardEvent) { if (e.key === 'Escape') emit('close') }
onMounted(() => { load(); window.addEventListener('keydown', onKey) })
onUnmounted(() => window.removeEventListener('keydown', onKey))
</script>

<template>
  <Teleport to="body">
    <div class="wd-mask" @click.self="emit('close')">
      <div class="wd-dialog" role="dialog" aria-modal="true">
        <div class="wd-head">
          <h3>{{ workId ? '作品档案详情' : '媒体详情' }}</h3>
          <button class="btn" @click="emit('close')">关闭</button>
        </div>
        <div class="wd-body">
          <div v-if="loading" class="empty">正在加载档案…</div>
          <template v-else-if="work">
            <div class="wd-title">{{ work.title }}</div>
            <div class="kv">
              <div class="k">原名</div><div>{{ work.original_title || '—' }}</div>
              <div class="k">类型 / 年份</div><div><span class="tag">{{ work.type }}</span> {{ work.year || '—' }}</div>
              <div class="k">发行日期</div><div>{{ work.release_date || '—' }}</div>
              <div class="k">剧集数 / 季数</div><div>{{ work.episode_count || '—' }} / {{ work.season_count || '—' }}</div>
              <div class="k">来源</div><div class="small">{{ work.source }}:{{ work.external_id || '—' }}</div>
              <div class="k">获取时间</div><div class="small">{{ work.fetched_at || '—' }}</div>
              <div class="k">保护字段</div><div class="small">{{ work.protected_fields || '无' }}</div>
              <div class="k">简介</div><div class="small">{{ work.overview || '—' }}</div>
            </div>
            <div v-if="store.can('match')" class="wd-edit">
              <label class="small muted">发行片名（人工编辑受保护）</label>
              <input v-model="editTitle" type="text" style="width:100%" />
              <label class="small muted" style="display:block;margin-top:8px">简介</label>
              <textarea v-model="editOverview" rows="3" style="width:100%"></textarea>
              <button class="btn primary" style="margin-top:10px" :disabled="saving" @click="save">保存字段</button>
            </div>
            <h3>剧集（{{ episodes.length }}）</h3>
            <div v-if="!episodes.length" class="small muted">无剧集信息。</div>
            <template v-else>
              <table><thead><tr><th>S</th><th>E</th><th>剧集名</th></tr></thead><tbody>
                <tr v-for="e in episodePaging.paged.value" :key="e.id"><td>{{ e.season_no }}</td><td>{{ e.episode_no }}</td><td class="small">{{ e.title }}</td></tr>
              </tbody></table>
              <Pager :total="episodePaging.total.value" v-model:page="episodePaging.page.value" :page-size="30" />
            </template>
            <h3>主演 / 角色（{{ cast.length }}）</h3>
            <div v-if="!cast.length" class="small muted">无演职员记录。</div>
            <div v-else class="small"><span class="tag" v-for="(c,i) in cast.slice(0,40)" :key="i">{{ c.name }} · {{ c.role_name }}</span></div>
          </template>
          <template v-else>
            <div class="wd-nohit">该媒体文件尚未匹配作品档案，可在「匹配待办」中完成匹配后再查看详情。</div>
            <div class="kv">
              <div class="k">解析片名</div><div>{{ fileRow?.parsedTitle || '—' }}</div>
              <div class="k">命中片名</div><div>{{ plain(fileRow?.hitTitle) || '—' }}</div>
              <div class="k">源文件</div><div class="small">{{ fileRow?.path || '—' }}</div>
              <div class="k">状态</div><div>{{ fileRow?.status || '—' }}</div>
              <div class="k">关联文件数</div><div>{{ fileRow?.fileCount || 1 }}</div>
            </div>
          </template>
        </div>
      </div>
    </div>
  </Teleport>
</template>

<style scoped>
.wd-mask { position: fixed; inset: 0; z-index: 1000; display: flex; align-items: center; justify-content: center; padding: 24px; background: rgba(17,24,39,.55); }
.wd-dialog { width: min(920px,100%); max-height: 86vh; display: flex; flex-direction: column; background: var(--panel); border: 1px solid var(--line); border-radius: 10px; box-shadow: 0 18px 60px rgba(16,24,40,.35); overflow: hidden; }
.wd-head { display: flex; align-items: center; justify-content: space-between; padding: 14px 18px; border-bottom: 1px solid var(--line); }
.wd-head h3 { margin: 0; font-size: 16px; }
.wd-body { padding: 16px 18px 22px; overflow: auto; }
.wd-title { font-size: 20px; font-weight: 700; margin-bottom: 12px; }
.wd-body h3 { font-size: 14px; margin: 18px 0 8px; }
.wd-edit { margin-top: 14px; padding-top: 12px; border-top: 1px solid var(--line); }
.wd-edit label { display: block; margin: 8px 0 4px; }
.wd-nohit { padding: 10px 14px; margin-bottom: 14px; border-radius: 8px; background: #fff7ed; color: #b45309; font-size: 13px; }
</style>
