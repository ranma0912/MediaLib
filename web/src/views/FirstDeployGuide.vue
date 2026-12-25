<script setup lang="ts">
import { ref, computed, onMounted } from 'vue'
import { useRouter } from 'vue-router'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'

const router = useRouter(), store = useAppStore()
const configMap = ref<Record<string, any>>({})
const loading = ref(true)

// 首次部署关键配置导航：覆盖必须提前确认的 8 组参数，点击直达系统设置对应项。
const groups = [
  {
    title: '扫描根目录', tab: 'scan', keys: ['scan.roots'], required: true,
    hint: '登记媒体源文件所在目录（JSON 数组，支持 UNC 路径、不接受映射盘符）。未配置时无法扫描入库。'
  },
  {
    title: 'TMDB Bearer 令牌', tab: 'api', keys: ['tmdb.credential'], required: false,
    hint: 'TMDB v4 Bearer 令牌，配置后优先用于作品元数据与封面检索；凭据只显示是否已设置，不回显。'
  },
  {
    title: 'TMDB API 密钥', tab: 'api', keys: ['tmdb.apiKey'], required: false,
    hint: 'TMDB v3 API Key，作为 Bearer 令牌不可用时的备选认证；与 Bearer 任一配置即可。'
  },
  {
    title: 'AniDB UDP 凭据', tab: 'api', keys: ['anidb.udpCredential'], required: false,
    hint: 'AniDB UDP 客户端凭据（av:用户名&pt:密码&my:客户端&ver:版本），用于动画剧集精确匹配与集号校正。'
  },
  {
    title: '命名模板', tab: 'template', keys: ['template.movie', 'template.series'], required: false,
    hint: '电影与剧集的目录/文件名模板（Liquid 语法，相对整理根目录最多三层），系统已内置默认模板，可按习惯调整。'
  },
  {
    title: '整理目标根目录', tab: 'template', keys: ['strategy.targetRoot'], required: true,
    hint: '文件整理后落盘的根目录。未配置时无法执行自动或手动整理。'
  },
  {
    title: '默认整理策略', tab: 'template', keys: ['strategy.default'], required: false,
    hint: '整理时的默认文件落盘方式（HardLink / Copy / Move / Symlink），默认 HardLink；另可设置回退链与冲突策略。'
  },
  {
    title: '是否启用实时监控', tab: 'watch', keys: ['watch.enabled'], required: false,
    hint: '开启后对扫描根内写入稳定的文件自动触发扫描与整理；默认关闭，建议先完成扫描与匹配配置后再开启。'
  }
]

function itemOf(key: string) { return configMap.value[key] }
function isSet(key: string) {
  const i = itemOf(key)
  return !!(i && (i.configured || (i.value && !String(i.value).startsWith('*'))))
}
function statusOf(g: typeof groups[number]) {
  const set = g.keys.filter(isSet).length
  if (g.required) return set === g.keys.length ? 'ok' : 'todo'
  if (g.keys.length === 1 && g.keys[0] === 'watch.enabled') return 'info'
  return set === g.keys.length ? 'ok' : 'info'
}
function statusText(g: typeof groups[number]) {
  const s = statusOf(g)
  if (s === 'todo') return '待配置'
  if (s === 'info') return g.keys[0] === 'watch.enabled' ? '按需开启' : '默认已就绪'
  return '已配置'
}
function valueOf(key: string) {
  const i = itemOf(key)
  if (!i) return '—'
  if (i.isCredential) return i.configured || (i.value && String(i.value).startsWith('*')) ? '已设置（不回显）' : '未设置'
  if (key === 'watch.enabled') return String(i.value).toLowerCase() === 'true' ? '已开启' : '已关闭'
  if (i.valueType === 'Json') {
    try {
      const arr = JSON.parse(i.value || '[]')
      if (Array.isArray(arr)) return arr.length ? `${arr.length} 项：${arr.join('、')}` : '空数组'
    } catch { /* 原样展示 */ }
  }
  return i.value || '—'
}
const doneCount = computed(() => groups.filter(g => statusOf(g) === 'ok').length)
const todoCount = computed(() => groups.filter(g => statusOf(g) === 'todo').length)

function go(g: typeof groups[number], key = g.keys[0]) {
  router.push({ path: '/settings', query: { tab: g.tab, focus: key } })
}

onMounted(async () => {
  try {
    const cfg = await api.get('/api/config')
    configMap.value = Object.fromEntries((cfg.items || []).map((i: any) => [i.group + '.' + i.key, i]))
  } catch (e) { store.error(e) } finally { loading.value = false }
})
</script>

<template>
  <div>
    <h2 style="margin-top:0">首次部署 · 关键配置导航 <span class="small muted">完成首次登录改密后，按下列清单确认关键参数即可投入使用</span></h2>
    <div class="card">
      <div class="banner" style="margin-bottom:14px">
        首次登录修改密码已保留；本页用于快速定位首次部署最关键的配置参数。点击每项右侧「前往设置」将直接切换到对应标签页并高亮定位到该配置项，配置保存后即时热加载。可随时从左侧「系统 → 首次部署导航」或系统设置页顶部返回本页。
      </div>
      <div class="toolbar" style="margin-bottom:12px">
        <span class="small">关键项 {{ groups.length }} 组：已配置 {{ doneCount }} 组，待配置 {{ todoCount }} 组。</span>
        <button class="btn primary" @click="router.push('/')">进入仪表盘</button>
      </div>
      <div v-if="loading" class="empty">正在读取当前配置…</div>
      <div v-else>
        <div v-for="(g, idx) in groups" :key="g.title" class="guide-row">
          <div class="guide-num">{{ idx + 1 }}</div>
          <div class="guide-main">
            <div class="guide-title">
              <strong>{{ g.title }}</strong>
              <span class="tag" :class="statusOf(g) === 'todo' ? 'warn' : statusOf(g) === 'ok' ? 'ok' : ''">{{ statusText(g) }}</span>
              <span v-if="g.required" class="tag">必配</span>
            </div>
            <div class="small muted" style="margin:4px 0 6px">{{ g.hint }}</div>
            <div v-for="k in g.keys" :key="k" class="guide-value small">
              <span class="muted">{{ k }}</span>：{{ valueOf(k) }}
              <button class="link" style="margin-left:8px" @click="go(g, k)">前往设置 →</button>
            </div>
          </div>
        </div>
      </div>
    </div>
    <div class="card" style="margin-top:16px">
      <h3>建议顺序</h3>
      <div class="small muted" style="line-height:1.9">
        先配置「扫描根目录」与「TMDB / AniDB 凭据」以启用元数据检索，再确认「整理目标根目录」「默认整理策略」「命名模板」，最后按需开启「实时监控」。全部参数也可在「系统设置」中集中调整与导出备份。
      </div>
    </div>
  </div>
</template>

<style scoped>
.guide-row { display: flex; gap: 14px; align-items: flex-start; padding: 14px 0; border-bottom: 1px solid var(--line); }
.guide-row:last-child { border-bottom: none; }
.guide-num { width: 28px; height: 28px; flex: none; border-radius: 50%; background: var(--line); color: var(--text); display: flex; align-items: center; justify-content: center; font-size: 13px; font-weight: 700; }
.guide-main { flex: 1; min-width: 0; }
.guide-title { display: flex; align-items: center; gap: 8px; font-size: 15px; }
.guide-value { margin-top: 3px; word-break: break-all; }
</style>
