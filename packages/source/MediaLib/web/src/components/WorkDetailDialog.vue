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

// 检索结果里的命中片名带高亮标记，档案弹窗只展示纯文本。
function plain(v: any) { return String(v || '').replace(/<[^>]*>/g, '') }
const posterSrc = (workId: number) => `/api/search/poster?workId=${workId}`

async function load() {
  if (!props.workId) { loading.value = false; return }
  loading.value = true
  try {
    work.value = await api.get(`/api/works/${props.workId}`)
    const [ep, ca] = await Promise.all([
      api.get(`/api/works/${props.workId}/episodes`),
      api.get(`/api/works/${props.workId}/cast`)
    ])
    episodes.value = Array.isArray(ep) ? ep : []
    cast.value = Array.isArray(ca) ? ca : []
  } catch (e) { store.error(e) } finally { loading.value = false }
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
            <div class="wd-title-row">
              <div v-if="work.hasPoster" class="wd-poster"><img :src="posterSrc(workId)" :alt="work.title" /></div>
              <div v-else class="wd-poster wd-poster-empty">无封面</div>
              <div class="wd-title">{{ work.title }}</div>
            </div>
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
            <h3>剧集（{{ episodes.length }}）</h3>
            <div v-if="!episodes.length" class="small muted">无剧集信息。</div>
            <template v-else>
              <table class="wd-ep-table"><thead><tr><th class="ep-no">S</th><th class="ep-no">E</th><th class="ep-name">剧集名</th><th>已整理文件</th></tr></thead><tbody>
                <tr v-for="e in episodePaging.paged.value" :key="e.id">
                  <td class="ep-no">{{ e.season_no }}</td><td class="ep-no">{{ e.episode_no }}</td><td class="small">{{ e.title }}</td>
                  <td class="small wd-ep-files">
                    <template v-if="e.organized_files && e.organized_files.length">
                      <div v-for="(f,i) in e.organized_files" :key="i" class="wd-ep-file">
                        <div class="wd-ep-file-name">{{ f.file_name }}</div>
                        <div class="wd-ep-file-path">{{ f.path }}</div>
                      </div>
                    </template>
                    <span v-else class="muted">—</span>
                  </td>
                </tr>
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
.wd-dialog { width: min(1100px,100%); max-height: 86vh; display: flex; flex-direction: column; background: var(--panel); border: 1px solid var(--line); border-radius: 10px; box-shadow: 0 18px 60px rgba(16,24,40,.35); overflow: hidden; }
.wd-head { display: flex; align-items: center; justify-content: space-between; padding: 14px 18px; border-bottom: 1px solid var(--line); }
.wd-head h3 { margin: 0; font-size: 16px; }
.wd-body { padding: 16px 18px 22px; overflow: auto; }
/* 标题左侧封面样张：96×144（2:3 竖版），无封面显示同尺寸虚线占位 */
.wd-title-row { display: flex; align-items: flex-start; gap: 14px; margin-bottom: 12px; }
.wd-poster { width: 96px; height: 144px; flex: none; border: 1px solid var(--line); border-radius: 6px; overflow: hidden; background: #eef0f4; }
.wd-poster img { width: 100%; height: 100%; object-fit: cover; display: block; }
.wd-poster-empty { display: flex; align-items: center; justify-content: center; border-style: dashed; background: #fafbfc; color: #b6bdc9; font-size: 12px; }
.wd-title { font-size: 20px; font-weight: 700; line-height: 1.4; padding-top: 2px; }
/* 剧集表：已整理文件列显示文件名与完整落盘路径 */
.wd-ep-table { table-layout: fixed; }
.wd-ep-table .ep-no { width: 56px; text-align: center; }
.wd-ep-table .ep-name { width: 240px; }
.wd-ep-file + .wd-ep-file { margin-top: 6px; padding-top: 6px; border-top: 1px dashed var(--line); }
.wd-ep-file-name { font-weight: 600; word-break: break-all; }
.wd-ep-file-path { color: var(--muted); font-family: Consolas, monospace; font-size: 11px; word-break: break-all; }
.wd-body h3 { font-size: 14px; margin: 18px 0 8px; }
.wd-nohit { padding: 10px 14px; margin-bottom: 14px; border-radius: 8px; background: #fff7ed; color: #b45309; font-size: 13px; }
</style>
