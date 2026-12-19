<script setup lang="ts">
import { ref, watch, onMounted, onUnmounted } from 'vue'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import Pager from '../components/Pager.vue'

const store = useAppStore()
const PAGE_SIZE = 30
const logs = ref<any[]>([])
const total = ref(0), page = ref(1)
const dateFrom = ref(''), dateTo = ref('')
const user = ref(''), action = ref(''), target = ref(''), result = ref('')
let searchTimer: number | undefined

// 常用值提示：仅辅助输入，不限制自由文本（包含匹配）。
const ACTION_HINTS = ['登录', '修改密码', '首次改密', '创建用户', '角色分配', '配置修改', '配置重启生效', '重启服务', '备份', '恢复', '匹配确认', '跳过入库', '直接整理', '整理异常退回待确认', '重整理执行', '同名联动确认', '字段编辑', '封面补抓', '准备自更新', '应用自更新']
const RESULT_HINTS = ['成功', '失败', '拒绝', '已存在', '已调度']

// 审计时间以 UTC ISO（7 位小数）存储；日期控件按本地自然日取值，换算成 UTC 边界后按字典序比较。
// from 为当日 00:00（含），to 为次日 00:00（不含）；补足 7 位小数以与数据库 "o" 格式对齐。
function utcBoundary(date: string, nextDay: boolean) {
  const d = new Date(date + 'T00:00:00')
  if (nextDay) d.setDate(d.getDate() + 1)
  return d.toISOString().replace('Z', '0000Z')
}
function queryString() {
  const p = new URLSearchParams({
    page: String(page.value), size: String(PAGE_SIZE),
    from: dateFrom.value ? utcBoundary(dateFrom.value, false) : '',
    to: dateTo.value ? utcBoundary(dateTo.value, true) : '',
    user: user.value.trim(), action: action.value.trim(),
    target: target.value.trim(), result: result.value.trim()
  })
  return p.toString()
}
async function load() {
  try {
    const r = await api.get<any>(`/api/audit?${queryString()}`)
    logs.value = r.items || []
    total.value = r.total || 0
  } catch (e) { store.error(e) }
}
function onFilter() {
  window.clearTimeout(searchTimer)
  searchTimer = window.setTimeout(() => {
    if (page.value === 1) load()
    else page.value = 1
  }, 300)
}
watch(page, () => { load() })
function resetFilters() {
  dateFrom.value = ''; dateTo.value = ''
  user.value = ''; action.value = ''; target.value = ''; result.value = ''
  if (page.value === 1) load()
  else page.value = 1
}
function fmtTime(at: string) {
  if (!at) return '—'
  const d = new Date(at)
  return isNaN(d.getTime()) ? at : d.toLocaleString('zh-CN', { hour12: false })
}
function resultClass(r: string) {
  return r.startsWith('成功') || r.startsWith('已调度') ? 'ok' : 'warn'
}
onMounted(load)
onUnmounted(() => { if (searchTimer !== undefined) window.clearTimeout(searchTimer) })
</script>
<template>
  <div>
    <h2 style="margin-top:0">审计记录 <span class="small muted">关键操作 · 支持按时间、用户、动作、对象、结果查询</span></h2>
    <div class="card">
      <div class="toolbar" style="align-items:flex-end">
        <label class="small muted">起始日期<input type="date" v-model="dateFrom" @change="onFilter" /></label>
        <label class="small muted">截止日期<input type="date" v-model="dateTo" @change="onFilter" /></label>
        <label class="small muted">用户<input type="text" v-model="user" @input="onFilter" placeholder="用户名（模糊）" style="min-width:120px" /></label>
        <label class="small muted">动作<input type="text" v-model="action" @input="onFilter" list="audit-action-hints" placeholder="如 登录 / 创建用户" style="min-width:150px" /></label>
        <label class="small muted">对象<input type="text" v-model="target" @input="onFilter" placeholder="目标对象（模糊）" style="min-width:150px" /></label>
        <label class="small muted">结果<input type="text" v-model="result" @input="onFilter" list="audit-result-hints" placeholder="如 成功 / 拒绝" style="min-width:120px" /></label>
        <datalist id="audit-action-hints"><option v-for="a in ACTION_HINTS" :key="a" :value="a" /></datalist>
        <datalist id="audit-result-hints"><option v-for="r in RESULT_HINTS" :key="r" :value="r" /></datalist>
        <button class="btn" @click="resetFilters">重置</button>
        <button class="btn" @click="load">刷新</button>
      </div>
      <div class="small muted" style="margin:8px 0">按发生时间倒序，共 {{ total }} 条，每页 {{ PAGE_SIZE }} 条。日期按本地自然日换算为 UTC 边界；用户 / 动作 / 对象 / 结果为包含匹配。</div>
      <div v-if="!logs.length" class="empty">暂无符合条件的审计记录。</div>
      <table v-else><thead><tr><th>时间</th><th>用户</th><th>动作</th><th>对象</th><th>结果</th></tr></thead><tbody>
        <tr v-for="l in logs" :key="l.id">
          <td class="small">{{ fmtTime(l.at) }}</td>
          <td>{{ l.user }}</td>
          <td>{{ l.action }}</td>
          <td class="path small">{{ l.target || '—' }}</td>
          <td><span class="tag" :class="resultClass(l.result)">{{ l.result }}</span></td>
        </tr>
      </tbody></table>
      <Pager :total="total" v-model:page="page" :page-size="PAGE_SIZE" />
    </div>
  </div>
</template>
