<script setup lang="ts">
import { ref, onMounted, computed, nextTick } from 'vue'
import { useRoute } from 'vue-router'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import ComboBox from '../components/ComboBox.vue'
import Pager from '../components/Pager.vue'
import { usePaging } from '../composables/usePaging'

const store = useAppStore(), route = useRoute()
const items = ref<any[]>([]), draft = ref<Record<string,string>>({}), tab = ref('scan')
let focusTimer: ReturnType<typeof setTimeout> | null = null
// 从「首次部署导航」跳转过来时，按 tab / focus 参数切换标签并高亮滚动到指定配置项。
function applyRouteFocus() {
  const t = String(route.query.tab || '')
  if (t && tabs.some(x => x.key === t)) tab.value = t
  const focus = String(route.query.focus || '')
  if (!focus) return
  nextTick(() => {
    const el = document.querySelector<HTMLElement>(`.config-row[data-key="${focus.replace(/"/g, '\\"')}"]`)
    if (!el) return
    if (focusTimer) clearTimeout(focusTimer)
    el.classList.remove('focus-flash')
    void el.offsetWidth
    el.classList.add('focus-flash')
    el.scrollIntoView({ behavior: 'smooth', block: 'center' })
    focusTimer = setTimeout(() => el.classList.remove('focus-flash'), 3500)
  })
}

// 服务重启（仅 R4 可见本页）
const restartInfo = ref<any>({ mode: 'process', serviceName: 'MediaLib' })
const restartDialog = ref(false), restartForce = ref(false), restarting = ref(false), restartPhase = ref('')
async function loadRestartInfo() {
  try { restartInfo.value = await api.get('/api/system/restart-info') } catch (e) { /* 页面本身已校验权限 */ }
}
function askRestart() { restartForce.value = false; restartPhase.value = ''; restartDialog.value = true }
async function doRestart() {
  restarting.value = true
  restartPhase.value = '正在调度重启…'
  try {
    await api.post('/api/system/restart', { force: restartForce.value })
    restartDialog.value = false
    restartPhase.value = '重启已调度，正在等待服务恢复…'
    await waitForRecovery()
  } catch (e: any) {
    restartPhase.value = e.message || '重启调度失败'
    restarting.value = false
  }
}
async function waitForRecovery() {
  const started = Date.now()
  while (Date.now() - started < 120000) {
    await new Promise(r => setTimeout(r, 2000))
    try {
      const res = await fetch('/health/live', { cache: 'no-store' })
      if (res.ok) { location.reload(); return }
    } catch { /* 服务尚未就绪，继续等待 */ }
  }
  restartPhase.value = '等待服务恢复超时，请手动检查服务状态。'
  restarting.value = false
}

// 设置项中文名称（group.key -> 中文）
const labels: Record<string, string> = {
  'scan.roots': '扫描根目录', 'scan.excludePatterns': '排除规则', 'scan.extWhitelist': '扩展名白名单',
  'scan.hashEnabled': '启用文件哈希抽检', 'scan.recursive': '递归扫描子目录',
  'match.sourcePriority': '数据源优先级', 'match.autoThreshold': '自动确认阈值（分）',
  'match.language': '检索语言', 'match.region': '地区', 'match.cacheTtlDays': '缓存有效期（天，来源与检索对照共用）',
  'tmdb.credential': 'TMDB Bearer 令牌', 'tmdb.apiKey': 'TMDB API 密钥',
  'tmdb.useBearer': '优先使用 Bearer 认证', 'tmdb.timeoutMs': 'TMDB 请求超时（毫秒，最低 8000）', 'tmdb.retryMax': 'TMDB 最大重试次数',
  'tmdb.proxyUrl': 'TMDB 代理地址（重启生效，留空则直连）', 'tmdb.maxRequestsPerSecond': 'TMDB 每秒最大请求数（合规节流，1-40）',
  'anidb.client': 'AniDB 客户端标识', 'anidb.clientver': 'AniDB 客户端版本',
  'anidb.udpCredential': 'AniDB UDP 凭据', 'anidb.localUdpPort': '本地 UDP 端口',
  'anidb.maxPagesPer2s': '每 2 秒最大请求页数', 'anidb.titleDumpPath': '标题转储文件路径',
  'parse.rules': '源文件名解析规则（每行一条）', 'parse.ignoreRules': '文件名忽略 / 替换规则（每行一条）', 'parse.reparseOnChange': '文件变更时重新解析',
  'template.movie': '电影命名模板', 'template.series': '剧集命名模板',
  'template.genrePriority': '主类型优先级（genre id 列表）',
  'template.illegalCharPolicy': '非法字符处理策略', 'template.longPathPrefix': '启用长路径前缀',
  'strategy.targetRoot': '整理目标根目录', 'strategy.default': '默认整理策略',
  'strategy.fallbackChain': '策略回退链', 'strategy.conflictPolicy': '冲突处理策略',
  'strategy.autoConfirmMode': '自动确认模式',
  'watch.enabled': '启用实时监控', 'watch.debounceMs': '事件防抖（毫秒）',
  'watch.stableSamples': '稳定判定采样次数', 'watch.stableTimeoutMs': '稳定判定超时（毫秒）',
  'watch.probeIntervalMs': '文件探测间隔（毫秒）', 'watch.internalBufferSize': '监控缓冲区大小（字节）',
  'watch.selfSuppressWindowMs': '自触发抑制窗口（毫秒）', 'watch.pollIntervalMs': '轮询间隔（毫秒）',
  'watch.connectionCheckIntervalMs': '连接检查间隔（毫秒）', 'watch.openProbeEnabled': '启用占用探测',
  'queue.maxConcurrencyByType': '各类任务并发数', 'queue.retryBackoffMs': '重试退避（毫秒）',
  'exec.lockTimeoutMs': '文件锁等待超时（毫秒）',
  'poster.enabled': '启用封面自动补抓', 'poster.intervalHours': '封面补抓间隔（小时）',
  'poster.batchSize': '封面补抓每批数量', 'poster.maxFailures': '封面补抓失败冷却阈值（次）',
  'poster.cooldownDays': '封面补抓失败冷却时长（天）',
  'auth.mode': '认证模式', 'auth.auditEnabled': '启用审计日志',
  'ops.logLevel': '日志级别', 'ops.cachePath': '缓存目录',
  'ops.backupIntervalMinutes': '自动备份间隔（分钟）', 'ops.backupRetention': '备份保留份数',
  'ops.retention.taskLogDays': '任务日志保留（天）', 'ops.retention.watchEventDays': '监控事件保留（天）',
  'ops.retention.auditLogDays': '审计记录保留（天）'
}
function labelOf(key: string) { return labels[key] || key }

// 组合框可用备选项（key -> 候选项）。当前值由 ComboBox 自动置顶展示，这里只列可选值。
const options: Record<string, string[]> = {
  // 扫描根与排除规则
  'scan.roots': ['["D:\\\\media\\\\movies","D:\\\\media\\\\tv"]', '["\\\\\\\\server\\\\share\\\\media"]'],
  'scan.excludePatterns': ['["**/*.part","**/*.tmp","**/sample/**","**/extras/**","**/Thumbs.db","**/#recycle/**","**/._*"]', '["**/*.part","**/*.tmp"]'],
  'scan.extWhitelist': ['["mkv","mp4","m4v","mov","avi","ts","m2ts","flac","aac","m4a","wav"]', '["mkv","mp4","avi","ts"]'],
  'scan.hashEnabled': ['true', 'false'], 'scan.recursive': ['true', 'false'],
  // 匹配与外部 API
  'match.sourcePriority': ['["TMDB","AniDB"]', '["AniDB","TMDB"]'],
  'match.autoThreshold': ['70', '80', '85', '90', '95'],
  'match.language': ['zh-CN', 'en-US', 'ja-JP'], 'match.region': ['CN', 'US', 'JP'],
  'match.cacheTtlDays': ['30', '90', '180', '365'],
  'tmdb.useBearer': ['true', 'false'], 'tmdb.timeoutMs': ['8000', '12000', '15000', '30000'],
  'tmdb.retryMax': ['0', '1', '2', '3'],
  'tmdb.proxyUrl': ['http://127.0.0.1:19090', ''],
  'tmdb.maxRequestsPerSecond': ['5', '10', '20', '40'],
  'anidb.client': ['medialib'], 'anidb.clientver': ['1', '2'],
  'anidb.maxPagesPer2s': ['1', '2', '3'], 'anidb.localUdpPort': ['0', '9000', '9001'],
  'anidb.titleDumpPath': ['app_data/anidb-titles.db'],
  // 模板、解析与整理策略
  'parse.reparseOnChange': ['true', 'false'],
  'template.movie': ['{title} ({year})/{title} ({year}).{ext}', '{category}/{genre}/{title} ({year})/{title} ({year}).{ext}', '{% if year %}{{ year }} - {% endif %}{{ title }}.{{ ext }}'],
  'template.series': ['{title}/Season {season}/{title} - S{season}E{episode}{part} - {episode_title}.{ext}', '{category}/{title} ({year})/Season {season}/{title} - S{season}E{episode}{part}.{ext}', '{{ title }}/Season {{ season }}/{% if episode_title %}{{ episode_title }} - {% endif %}S{{ season }}E{{ episode }}.{{ ext }}'],
  'template.genrePriority': ['["16","99","10751"]', '["28","12","878"]', '["18","35"]'],
  'template.illegalCharPolicy': ['ReplaceUnderscore', 'Remove', 'ReplaceHyphen', 'Error'],
  'template.longPathPrefix': ['true', 'false'],
  'strategy.targetRoot': ['D:\\Media', 'D:\\MediaLibrary', '\\\\server\\share\\media'],
  'strategy.default': ['HardLink', 'Copy', 'Move'],
  'strategy.fallbackChain': ['["Copy","Move"]', '["Move","Copy"]', '["Copy"]'],
  'strategy.conflictPolicy': ['Skip', 'Overwrite', 'Rename'],
  'strategy.autoConfirmMode': ['Direct', 'Manual', 'Off'],
  // 监控与队列参数
  'watch.enabled': ['true', 'false'], 'watch.debounceMs': ['300', '500', '1000', '2000'],
  'watch.stableSamples': ['1', '2', '3', '5'], 'watch.stableTimeoutMs': ['30000', '60000', '120000'],
  'watch.probeIntervalMs': ['500', '1000', '2000'], 'watch.internalBufferSize': ['16384', '32768', '65536'],
  'watch.selfSuppressWindowMs': ['3000', '5000', '10000'], 'watch.pollIntervalMs': ['30000', '60000', '300000'],
  'watch.connectionCheckIntervalMs': ['10000', '30000', '60000'], 'watch.openProbeEnabled': ['true', 'false'],
  'queue.retryBackoffMs': ['500', '1000', '2000', '5000'], 'exec.lockTimeoutMs': ['10000', '30000', '60000'],
  // 封面自动补抓
  'poster.enabled': ['true', 'false'], 'poster.intervalHours': ['6', '12', '24', '48', '72'],
  'poster.batchSize': ['20', '50', '100', '200'], 'poster.maxFailures': ['3', '5', '10'],
  'poster.cooldownDays': ['1', '3', '7', '30'],
  // 认证与系统参数
  'auth.mode': ['App', 'None'], 'auth.auditEnabled': ['true', 'false'],
  'ops.logLevel': ['Debug', 'Information', 'Warning', 'Error'],
  'ops.cachePath': ['app_data/cache'],
  'ops.backupIntervalMinutes': ['360', '720', '1440'], 'ops.backupRetention': ['3', '7', '14', '30'],
  'ops.retention.taskLogDays': ['30', '90', '180'], 'ops.retention.watchEventDays': ['3', '7', '30'],
  'ops.retention.auditLogDays': ['90', '180', '365']
}
function optsOf(key: string, valueType: string) {
  return options[key] || (valueType === 'Bool' ? ['true', 'false'] : [])
}

const tabs = [
  { key: 'scan', label: '扫描根与排除规则', groups: ['scan'] },
  { key: 'api', label: '外部 API 与凭据', groups: ['match', 'tmdb', 'anidb'] },
  { key: 'template', label: '模板、解析与整理策略', groups: ['template', 'strategy', 'parse'] },
  { key: 'watch', label: '监控与队列参数', groups: ['watch', 'queue', 'exec', 'poster'] },
  { key: 'ops', label: '认证与系统参数', groups: ['auth', 'ops'] }
]
// 文件名规则（parse.rules / parse.ignoreRules）已迁至「文件整理 → 候选对照 → 设置文件名规则」悬浮框，
// 系统设置不再展示这两项；parse.reparseOnChange 仍留本页。
const fileNameRuleKeys = new Set(['parse.rules', 'parse.ignoreRules'])
const visible = computed(() => {
  const groups = tabs.find(t => t.key === tab.value)?.groups || []
  return items.value.filter(i => groups.includes(i.group) && !fileNameRuleKeys.has(i.group + '.' + i.key))
})
async function load() {
  try {
    const cfg = await api.get('/api/config')
    items.value = cfg.items
    draft.value = Object.fromEntries(cfg.items.map((i: any) => [i.group + '.' + i.key, i.value || '']))
    store.pendingRestart = cfg.pendingRestart
    store.configVersion = cfg.version
    await nextTick()
    applyRouteFocus()
  } catch (e) { store.error(e) }
}
// 配置输入合规校验（与后端 ConfigValidator 同构）：key -> 错误说明
const configIssues = ref<Record<string, string>>({})
const enums: Record<string, string[]> = {
  'auth.mode': ['App', 'None'],
  'ops.logLevel': ['Debug', 'Information', 'Warning', 'Error'],
  'template.illegalCharPolicy': ['ReplaceUnderscore', 'Remove', 'ReplaceHyphen'],
  'strategy.default': ['HardLink', 'Copy', 'Move', 'Symlink'],
  'strategy.conflictPolicy': ['Skip', 'Overwrite', 'Rename'],
  'strategy.autoConfirmMode': ['Direct', 'Manual', 'Off'],
  'match.language': ['zh-CN', 'en-US', 'ja-JP']
}
const intRanges: Record<string, [number, number]> = {
  'match.autoThreshold': [0, 100], 'tmdb.timeoutMs': [1000, 300000],
  'tmdb.retryMax': [0, 10], 'tmdb.maxRequestsPerSecond': [1, 40],
  'anidb.maxPagesPer2s': [1, 100], 'watch.internalBufferSize': [4096, 65536],
  'ops.backupRetention': [1, 365],
  'poster.intervalHours': [1, 168], 'poster.batchSize': [1, 1000],
  'poster.maxFailures': [1, 100], 'poster.cooldownDays': [1, 365]
}
const fullWidthQuotes = /[\u201C\u201D\u2018\u2019\uFF02\uFF07]/
const templateVars = ['category', 'region', 'genre', 'title', 'original_title', 'year', 'season', 'episode', 'part', 'episode_title', 'episode_count', 'resolution', 'source', 'ext']
const liquidKeywords = ['if', 'else', 'elsif', 'endif', 'unless', 'endunless', 'for', 'endfor', 'case', 'when', 'endcase', 'break', 'continue', 'assign', 'capture', 'endcapture', 'include', 'render', 'comment', 'endcomment', 'raw', 'endraw']
// 命名模板静态校验（与后端 ConfigValidator.ValidateTemplate 同构；后端用 Fluid 真实解析，前端做轻量检查）
function validateTemplate(key: string, v: string): string | null {
  const raw = v || ''
  if (!raw.trim()) return '模板不能为空'
  const opensV = (raw.match(/\{\{/g) || []).length, closesV = (raw.match(/\}\}/g) || []).length
  if (opensV !== closesV) return '存在未闭合的 {{ }} 变量'
  const opensT = (raw.match(/\{%/g) || []).length, closesT = (raw.match(/%\}/g) || []).length
  if (opensT !== closesT) return '存在未闭合的 {% %} 标签'
  const ifCount = (raw.match(/\{%\s*if\b/g) || []).length, endifCount = (raw.match(/\{%\s*endif\b/g) || []).length
  if (ifCount !== endifCount) return 'if / endif 标签数量不匹配'
  const legacy = [...raw.matchAll(/(?<!\{)\{(\w+)\}(?!\})/g)].map(m => m[1])
  const liquid = [...raw.matchAll(/\{\{\s*(\w+)/g)].map(m => m[1])
  const cond = [...raw.matchAll(/\{%\s*(?:if|elsif|unless|case|when)\s+(\w+)/g)].map(m => m[1])
  const unknown = [...new Set([...legacy, ...liquid, ...cond])].filter(x => !templateVars.includes(x) && !liquidKeywords.includes(x))
  if (unknown.length) return `未知变量 {${unknown.join('}, {')}}；可用变量：${templateVars.join(', ')}`
  const segments = raw.split(/[\\/]/).filter(s => s.length > 0)
  if (!segments.length) return '模板不能为空'
  if (!/(?:\{\{\s*ext\s*\}\}|\{ext\})/i.test(segments[segments.length - 1])) return '模板末段（文件名）必须包含 {{ext}} 或 {ext}'
  if (segments.length - 1 > 3) return `目录层级 ${segments.length - 1} 超过上限 3（相对整理根目录，文件名不计入）`
  return null
}
// 返回错误说明，null 表示合规
function validateItem(i: any): string | null {
  const key = i.group + '.' + i.key
  const v = draft.value[key] ?? ''
  if (i.isCredential) return null
  if (i.valueType === 'Json') {
    if (fullWidthQuotes.test(v)) return '包含中文全角引号（“ ” ‘ ’），请改为英文半角引号 " \' '
    let parsed: any
    try { parsed = JSON.parse(v) } catch { return '不是合法的 JSON，请检查括号、逗号与引号' }
    const arrayKeys = ['scan.roots', 'scan.excludePatterns', 'scan.extWhitelist', 'match.sourcePriority', 'strategy.fallbackChain', 'template.genrePriority']
    if (arrayKeys.includes(key)) {
      if (!Array.isArray(parsed)) return '必须是 JSON 数组，例如 ["值1","值2"]'
      if (parsed.some((x: any) => typeof x !== 'string' || !x.trim())) return '数组元素必须是非空字符串'
      if (key === 'scan.roots' && parsed.some((x: string) => x.split(/[\\/]/).includes('..'))) return '扫描根路径不能包含 .. 段'
    }
    if (key === 'queue.maxConcurrencyByType') {
      if (!parsed || typeof parsed !== 'object' || Array.isArray(parsed)) return '必须是 JSON 对象，例如 {"Scan":1}'
      if (Object.values(parsed).some((n: any) => !Number.isInteger(n) || n < 1)) return '各项并发数必须是不小于 1 的整数'
    }
    return null
  }
  if (i.valueType === 'Int') {
    if (!/^-?\d+$/.test(v.trim())) return '必须为整数'
    const n = Number(v)
    const range = intRanges[key]
    if (range) { if (n < range[0]) return `不能小于 ${range[0]}`; if (n > range[1]) return `不能大于 ${range[1]}` }
    else if (n < 0) return '不能为负数'
    return null
  }
  if (i.valueType === 'Bool') return /^(true|false)$/i.test(v.trim()) ? null : '必须为 true 或 false'
  if (key === 'template.movie' || key === 'template.series') return validateTemplate(key, v)
  // 枚举型配置在后端未显式声明 ValueType（默认 String），须先按 key 校验取值。
  const allowed = enums[key]
  if (allowed) return allowed.some(a => a.toLowerCase() === v.trim().toLowerCase()) ? null : `取值必须是：${allowed.join(' / ')}`
  if (i.valueType === 'Lines' || i.valueType === 'String' || i.isCredential) return null
  return null
}
function validateAllConfig(): boolean {
  const issues: Record<string, string> = {}
  for (const i of visible.value) {
    const msg = validateItem(i)
    if (msg) issues[i.group + '.' + i.key] = msg
  }
  configIssues.value = issues
  return Object.keys(issues).length === 0
}
function clearConfigIssue(key: string) { if (configIssues.value[key]) { const n = { ...configIssues.value }; delete n[key]; configIssues.value = n } }

async function save() {
  if (!validateAllConfig()) {
    store.notify(`有 ${Object.keys(configIssues.value).length} 项配置不合规，已标红，请修正后再保存`)
    return
  }
  const payload: Record<string,string> = {}
  for (const i of visible.value) {
    const key = i.group + '.' + i.key
    const v = draft.value[key] ?? ''
    if (i.isCredential && (v.startsWith('*') || v === '')) continue
    payload[key] = v
  }
  try {
    const r = await api.put('/api/config', payload)
    configIssues.value = {}
    store.notify(`已写入数据库并热加载，配置版本 ${r.version}`)
    await load()
  } catch (e) { store.error(e) }
}
async function exportConfig() {
  const res = await fetch('/api/config/export', { credentials: 'same-origin' })
  const blob = await res.blob()
  const a = document.createElement('a'); a.href = URL.createObjectURL(blob); a.download = 'medialib-config.json'; a.click()
}
async function importConfig() {
  const input = document.createElement('input'); input.type = 'file'; input.accept = '.json'
  input.onchange = async () => {
    const file = input.files?.[0]; if (!file) return
    const json = await file.text()
    try { const r = await api.post('/api/config/import', { json }); store.notify(`已导入 ${r.imported} 项`); await load() }
    catch (e) { store.error(e) }
  }
  input.click()
}
// 用户与角色 / 修改当前用户密码（原「审计记录」页板块，集中到系统设置）
const users = ref<any[]>([])
const usersPaging = usePaging(users)
const roleDrafts = ref<Record<number, string>>({})
const newUser = ref({ userName: '', password: '', role: 'R1', display: '' })
const pwd = ref({ oldPassword: '', newPassword: '', confirm: '' })
const savingPwd = ref(false)
async function loadUsers() {
  try {
    users.value = await api.get('/api/roles')
    roleDrafts.value = Object.fromEntries(users.value.map(u => [u.id, u.role]))
  } catch (e) { store.error(e) }
}
async function createUser() {
  try { await api.post('/api/users', newUser.value); store.notify('用户已创建'); await loadUsers() } catch (e) { store.error(e) }
}
async function saveRoles() {
  try {
    let n = 0
    for (const u of users.value) {
      if (roleDrafts.value[u.id] && roleDrafts.value[u.id] !== u.role) {
        await api.put('/api/roles', { id: u.id, role: roleDrafts.value[u.id] }); n++
      }
    }
    store.notify(n ? `已保存 ${n} 项角色变更` : '角色无变更'); await loadUsers()
  } catch (e) { store.error(e) }
}
async function changePassword() {
  if (!pwd.value.newPassword) { store.notify('请输入新密码'); return }
  if (pwd.value.newPassword !== pwd.value.confirm) { store.notify('两次输入的新密码不一致'); return }
  savingPwd.value = true
  try {
    await api.post('/api/auth/change-password', { oldPassword: pwd.value.oldPassword, newPassword: pwd.value.newPassword })
    pwd.value = { oldPassword: '', newPassword: '', confirm: '' }
    store.notify('密码已修改')
  } catch (e) { store.error(e) } finally { savingPwd.value = false }
}
onMounted(() => { applyRouteFocus(); load(); loadRestartInfo(); loadUsers() })
</script>
<template>
  <div>
    <h2 style="margin-top:0">系统设置 <span class="small muted">P-15 ～ P-20 · 全部配置落库（BackendConfig），后端启动时读取、运行时热加载</span></h2>
    <div class="card">
      <div class="toolbar">
        <router-link to="/setup-guide" class="btn">首次部署导航</router-link>
        <button class="btn primary" @click="save">保存并热加载</button>
        <button class="btn" @click="exportConfig">导出配置（凭据脱敏）</button>
        <button class="btn" @click="importConfig">导入配置</button>
        <span v-if="store.pendingRestart" class="pill warn">有配置变更需要重启服务后生效</span>
        <span class="small muted">当前版本 {{ store.configVersion }}</span>
      </div>
      <div class="tabs">
        <div v-for="t in tabs" :key="t.key" class="tab" :class="{active:tab===t.key}" @click="tab=t.key">{{ t.label }}</div>
      </div>
      <div v-for="i in visible" :key="i.group+'.'+i.key" :data-key="i.group+'.'+i.key" class="config-row" :class="{ invalid: !!configIssues[i.group+'.'+i.key] }" style="border-bottom:1px solid var(--line);padding:10px 0;display:grid;grid-template-columns:260px 1fr;gap:12px;align-items:start">
        <div>
          <div class="small"><strong>{{ labelOf(i.group + '.' + i.key) }}</strong></div>
          <div class="path small muted">{{ i.group }}.{{ i.key }}</div>
          <div class="small muted">{{ i.valueType }}<span v-if="i.requiresRestart"> · 需重启</span><span v-if="i.isCredential"> · 凭据（只显示掩码，不回显）</span></div>
        </div>
        <div>
          <template v-if="i.valueType === 'Json'">
            <textarea v-model="draft[i.group+'.'+i.key]" rows="3" style="width:100%" @input="clearConfigIssue(i.group+'.'+i.key)"></textarea>
            <div v-if="optsOf(i.group + '.' + i.key, i.valueType).length" class="small muted" style="margin-top:3px">
              常用值：<span v-for="(o,idx) in optsOf(i.group + '.' + i.key, i.valueType)" :key="idx" class="tag" style="cursor:pointer;margin-right:5px" @click="draft[i.group+'.'+i.key] = o">{{ o }}</span>
            </div>
          </template>
          <template v-else-if="i.valueType === 'Lines'">
            <textarea v-model="draft[i.group+'.'+i.key]" rows="8" style="width:100%;font-family:Consolas,Monaco,monospace" spellcheck="false"></textarea>
            <div class="small muted" style="margin-top:3px">每行一条文本配置；空行与 # 注释行会被忽略。源文件名解析规则与忽略/替换规则已移至「文件整理 → 候选对照 → 设置文件名规则」。</div>
          </template>
          <ComboBox v-else v-model="draft[i.group+'.'+i.key]"
            :options="optsOf(i.group + '.' + i.key, i.valueType)"
            :type="i.isCredential ? 'password' : 'text'"
            :include-current="!i.isCredential"
            :placeholder="optsOf(i.group + '.' + i.key, i.valueType).length ? '可下拉选择或直接输入' : '请输入'"
            @update:model-value="clearConfigIssue(i.group+'.'+i.key)" />
          <div v-if="configIssues[i.group+'.'+i.key]" class="config-error">
            ⚠ {{ configIssues[i.group+'.'+i.key] }}
          </div>
        </div>
      </div>
      <div v-if="tab === 'template'" class="small muted" style="margin-top:14px;line-height:1.8">
        <div><strong>命名模板可用变量：</strong>category（大类别：电影/剧集）、region（地区）、genre（主类型）、title（作品名）、original_title（原名）、year（发行年份）、season（季）、episode（集）、part（Part2 后缀）、episode_title（集标题）、episode_count、resolution、source、ext（扩展名）。</div>
        <div><strong>模板语法：</strong>采用 Liquid 引擎，支持 <code>{{var}}</code> 占位符与 <code>{% if var %}...{% else %}...{% endif %}</code> 条件判断；空值变量在条件里判假，可用来省略空括号/空目录。旧版单花括号 <code>{var}</code> 写法自动兼容，无需改存量配置。示例：<code>{% if year %}{{ year }} - {% endif %}{{ title }}.{{ ext }}</code>。</div>
        <div>目录层级以 <code>/</code> 分隔，<strong>相对整理根目录最多三层</strong>（末段为文件名，不计入）；保存时静态校验，整理时按实际渲染结果再校验一次，空变量与未命中的条件块会塌缩段。category/region/genre 由 TMDB 详情入库时填写，存量作品启动时从已缓存详情回填；主类型优先级按 template.genrePriority 的 genre id 顺序取首个命中。</div>
      </div>
      <div class="small muted" style="margin-top:14px">
        提示：扫描根使用 UNC 路径（如 \\server\share\media），服务端不接受映射盘符；网络监控缓冲区上限 64 KB；监控默认关闭，开启后对写入稳定的文件自动触发整理。封面自动补抓默认开启、每 24 小时扫描一次缺封面作品，参数改动即时热加载（无需重启）。
      </div>
    </div>

    <div class="card" style="margin-top:16px">
      <h3>服务运维</h3>
      <div class="small muted" style="margin-bottom:10px">
        重启会中断所有在线会话与进行中的任务。当前运行模式：{{ restartInfo.mode === 'service' ? 'Windows 服务（' + restartInfo.serviceName + '）' : '普通进程' }}。
        仅当配置变更标记为“需重启”或需要重新加载程序文件时才需要重启。
      </div>
      <div class="toolbar">
        <button class="btn danger" :disabled="restarting" @click="askRestart">{{ restarting ? '重启进行中…' : '重启服务' }}</button>
      </div>
      <div v-if="restartPhase && !restartDialog" class="banner" :class="restarting ? '' : 'error'" style="margin-top:10px;margin-bottom:0">{{ restartPhase }}</div>
    </div>

    <div class="card" style="margin-top:16px">
      <h3>用户与角色</h3>
      <div class="toolbar">
        <input v-model="newUser.userName" type="text" placeholder="用户名" />
        <input v-model="newUser.password" type="password" placeholder="初始密码" />
        <input v-model="newUser.display" type="text" placeholder="显示名" />
        <select v-model="newUser.role"><option value="R1">R1 只读</option><option value="R2">R2 匹配员</option><option value="R3">R3 整理执行</option><option value="R4">R4 管理员</option></select>
        <button class="btn primary" @click="createUser">创建用户</button>
      </div>
      <table><thead><tr><th>用户</th><th>显示名</th><th>角色</th></tr></thead><tbody>
        <tr v-for="u in usersPaging.paged.value" :key="u.id"><td>{{ u.user_name }}</td><td>{{ u.display_name }}</td><td><select v-model="roleDrafts[u.id]"><option value="R1">R1</option><option value="R2">R2</option><option value="R3">R3</option><option value="R4">R4</option></select></td></tr>
      </tbody></table>
      <Pager :total="usersPaging.total.value" v-model:page="usersPaging.page.value" :page-size="30" />
      <div class="toolbar" style="margin-top:10px"><button class="btn primary" @click="saveRoles">保存角色变更</button><span class="small muted">修改上表角色后点击保存生效。</span></div>
    </div>

    <div class="card" style="margin-top:16px">
      <h3>修改当前用户密码</h3>
      <div class="toolbar">
        <input v-model="pwd.oldPassword" type="password" placeholder="原密码" style="width:180px" />
        <input v-model="pwd.newPassword" type="password" placeholder="新密码" style="width:180px" />
        <input v-model="pwd.confirm" type="password" placeholder="确认新密码" style="width:180px" />
        <button class="btn primary" :disabled="savingPwd" @click="changePassword">{{ savingPwd ? '保存中…' : '保存密码' }}</button>
      </div>
      <div class="small muted">修改当前登录账户（{{ store.user.user }}）的密码，需先输入原密码。</div>
    </div>

    <div v-if="restartDialog" class="modal-mask" @click.self="!restarting && (restartDialog = false)">
      <div class="modal-box">
        <h3 style="margin-top:0">确认重启服务</h3>
        <p class="small">重启期间所有用户将被断开，未完成任务会被中断并标记为已取消。确认继续？</p>
        <label class="small" style="display:flex;align-items:center;gap:6px">
          <input type="checkbox" v-model="restartForce" :disabled="restarting" /> 强制重启（即使有任务正在执行）
        </label>
        <div v-if="restartPhase" class="banner error" style="margin-top:10px;margin-bottom:0">{{ restartPhase }}</div>
        <div class="toolbar" style="margin-top:16px;justify-content:flex-end">
          <button class="btn" :disabled="restarting" @click="restartDialog = false">取消</button>
          <button class="btn danger" :disabled="restarting" @click="doRestart">{{ restarting ? '处理中…' : '确认重启' }}</button>
        </div>
      </div>
    </div>
  </div>
</template>

<style scoped>
/* 首次部署导航跳转定位高亮 */
.config-row.focus-flash { outline: 2px solid var(--accent); outline-offset: 2px; border-radius: 6px; background: var(--accent-soft); }
</style>
