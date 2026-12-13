<script setup lang="ts">
import { ref, onMounted, computed } from 'vue'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
import ComboBox from '../components/ComboBox.vue'

const store = useAppStore()
const items = ref<any[]>([]), draft = ref<Record<string,string>>({}), tab = ref('scan')

// 文件名解析预览：保存规则后可立即验证命中情况
const parseTestPath = ref('[Lilith-Raws] Ishuzoku Reviewers - 08 [Baha][WEB-DL][1080p][AVC AAC][CHT][MKV].mkv')
const parseTestResult = ref<any>(null), parseTesting = ref(false)
const parseRuleIssues = ref<any[]>([]), ignoreRuleIssues = ref<any[]>([])
async function testParse() {
  if (!parseTestPath.value.trim()) return
  parseTesting.value = true
  try { parseTestResult.value = await api.post('/api/parse/test', { path: parseTestPath.value }) }
  catch (e) { store.error(e) }
  finally { parseTesting.value = false }
}

// 规则书写范本：点击可追加到规则文本框末尾，仍按行顺序生效。
const parseRuleSamples = [
  {
    label: '字幕组 + 片名 - 集数',
    file: '[Lilith-Raws] Ishuzoku Reviewers - 08 [Baha][WEB-DL][1080p].mkv',
    pattern: String.raw`^\[[^\]【】()（）]{1,60}\]\s*(?<title>.+?)\s*[-–—\s]\s*(?<episode>\d{1,3})\s*(?:[\[【(（]|$)`
  },
  {
    label: '双括号：组名 + 片名 + 集数',
    file: '[DBD-Raws][进击的巨人 The Final Season][01][1080P].mkv',
    pattern: String.raw`^\[[^\]【】()（）]{1,60}\]\s*\[(?<title>[^\[\]【】()（）]{2,120}?)(?:\s*S(?<season>\d{1,2}))?\]\s*\[(?<episode>\d{1,3})\]`
  },
  {
    label: '标准季集 S01E02',
    file: 'My.Show.S01E02.1080p.WEB-DL.mkv',
    pattern: String.raw`^(?<title>.+?)\s*S(?<season>\d{1,2})[\s._-]*E(?<episode>\d{1,3})\b`
  },
  {
    label: '中文第 N 集',
    file: '[字幕组] 我的英雄学院 第 12 集 [1080p].mp4',
    pattern: String.raw`^(?<title>.+?)\s*第\s*(?<episode>\d{1,3})\s*[集话期]`
  },
  {
    label: '电影年份',
    file: 'My.Own.Swordsman.2021.1080p.WEB-DL.mkv',
    pattern: String.raw`^(?<title>.+?)\s*(?<year>(?:19|20)\d{2})\b`
  }
]
function insertParseSample(pattern: string) {
  const key = 'parse.rules'
  const current = (draft.value[key] || '').trimEnd()
  draft.value[key] = current ? `${current}\n${pattern}` : pattern
  parseRuleIssues.value = []
}

// 忽略/替换规则范本：在解析前按顺序处理文件名。
const ignoreRuleSamples = [
  {
    label: '忽略发布组名（字面）',
    file: 'Lilith-Raws Ishuzoku Reviewers - 08 [Baha].mkv',
    rule: 'Lilith-Raws =>',
    effect: 'Ishuzoku Reviewers - 08 [Baha]'
  },
  {
    label: '替换语言标记（字面）',
    file: 'Movie.CHT.1080p.mkv',
    rule: 'CHT => 简体',
    effect: 'Movie.简体.1080p'
  },
  {
    label: '删除开头方括号（正则）',
    file: '[DBD-Raws][进击的巨人 The Final Season][01][1080P].mkv',
    rule: String.raw`re:^\[[^\]]{1,60}\]\s* =>`,
    effect: '[进击的巨人 The Final Season][01][1080P]'
  },
  {
    label: '忽略视频来源标记（正则）',
    file: 'My.Show.WEB-DL.1080p.mkv',
    rule: String.raw`re:\.(WEB-DL|WEBRip|BDRip)\b =>`,
    effect: 'My.Show.1080p'
  }
]
// 完整范文：多条规则组合，可直接整套追加后按下方预览核对效果。
const ignoreRulePreset = [
  '# 完整范文：按行顺序处理，前一条的结果传给后一条',
  'Lilith-Raws =>',
  'CHT => 简体',
  String.raw`re:^\[[^\]]*\]\s* =>`,
  String.raw`re:\[(WEB-DL|WEBRip|BDRip)\] =>`,
  String.raw`re:\.(WEB-DL|WEBRip|BDRip)\b =>`
].join('\n')
const ignorePresetInput = '[Lilith-Raws] Ishuzoku Reviewers - 08 [Baha][WEB-DL][1080p][CHT][MKV].mkv'
const ignorePresetOutput = 'Ishuzoku Reviewers - 08 [Baha][1080p][简体][MKV]'
function insertIgnorePreset() {
  const key = 'parse.ignoreRules'
  const current = (draft.value[key] || '').trimEnd()
  draft.value[key] = current ? `${current}\n${ignoreRulePreset}` : ignoreRulePreset
  ignoreRuleIssues.value = []
}
function insertIgnoreSample(rule: string) {
  const key = 'parse.ignoreRules'
  const current = (draft.value[key] || '').trimEnd()
  draft.value[key] = current ? `${current}\n${rule}` : rule
  ignoreRuleIssues.value = []
}
function clearRuleIssues(key: string) {
  if (key === 'ignoreRules') ignoreRuleIssues.value = []
  else parseRuleIssues.value = []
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
  'match.language': '检索语言', 'match.region': '地区', 'match.cacheTtlDays': '匹配缓存有效期（天）',
  'tmdb.credential': 'TMDB Bearer 令牌', 'tmdb.apiKey': 'TMDB API 密钥',
  'tmdb.useBearer': '优先使用 Bearer 认证', 'tmdb.timeoutMs': 'TMDB 请求超时（毫秒，最低 8000）', 'tmdb.retryMax': 'TMDB 最大重试次数',
  'tmdb.proxyUrl': 'TMDB 代理地址（重启生效，留空则直连）', 'tmdb.maxRequestsPerSecond': 'TMDB 每秒最大请求数（合规节流，1-40）',
  'anidb.client': 'AniDB 客户端标识', 'anidb.clientver': 'AniDB 客户端版本',
  'anidb.udpCredential': 'AniDB UDP 凭据', 'anidb.localUdpPort': '本地 UDP 端口',
  'anidb.maxPagesPer2s': '每 2 秒最大请求页数', 'anidb.titleDumpPath': '标题转储文件路径',
  'parse.rules': '源文件名解析规则（每行一条）', 'parse.ignoreRules': '文件名忽略 / 替换规则（每行一条）', 'parse.reparseOnChange': '文件变更时重新解析',
  'template.movie': '电影命名模板', 'template.series': '剧集命名模板',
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
  'template.movie': ['{title} ({year})/{title} ({year}).{ext}', '{title}/{title} ({year}).{ext}'],
  'template.series': ['{title}/Season {season}/{title} - S{season}E{episode} - {episode_title}.{ext}', '{title}/S{season}/{title} - S{season}E{episode}.{ext}'],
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
  { key: 'watch', label: '监控与队列参数', groups: ['watch', 'queue', 'exec'] },
  { key: 'ops', label: '认证与系统参数', groups: ['auth', 'ops'] }
]
const visible = computed(() => {
  const groups = tabs.find(t => t.key === tab.value)?.groups || []
  return items.value.filter(i => groups.includes(i.group))
})
async function load() {
  try {
    const cfg = await api.get('/api/config')
    items.value = cfg.items
    draft.value = Object.fromEntries(cfg.items.map((i: any) => [i.group + '.' + i.key, i.value || '']))
    parseRuleIssues.value = []
    ignoreRuleIssues.value = []
    store.pendingRestart = cfg.pendingRestart
    store.configVersion = cfg.version
  } catch (e) { store.error(e) }
}
async function validateParseRules(): Promise<boolean> {
  if (!visible.value.some(i => i.group === 'parse' && i.key === 'rules')) { parseRuleIssues.value = []; return true }
  try {
    const r = await api.post('/api/config/validate-parse-rules', { rules: draft.value['parse.rules'] || '' })
    parseRuleIssues.value = r.issues || []
    if (!r.valid) {
      store.notify(`文件名解析规则有 ${parseRuleIssues.value.length} 处错误，请修正后再保存`)
      return false
    }
    return true
  } catch (e) { store.error(e); return false }
}
async function validateIgnoreRules(): Promise<boolean> {
  if (!visible.value.some(i => i.group === 'parse' && i.key === 'ignoreRules')) { ignoreRuleIssues.value = []; return true }
  try {
    const r = await api.post('/api/config/validate-ignore-rules', { rules: draft.value['parse.ignoreRules'] || '' })
    ignoreRuleIssues.value = r.issues || []
    if (!r.valid) {
      store.notify(`文件名忽略规则有 ${ignoreRuleIssues.value.length} 处错误，请修正后再保存`)
      return false
    }
    return true
  } catch (e) { store.error(e); return false }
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
  'ops.backupRetention': [1, 365]
}
const fullWidthQuotes = /[\u201C\u201D\u2018\u2019\uFF02\uFF07]/
// 返回错误说明，null 表示合规
function validateItem(i: any): string | null {
  const key = i.group + '.' + i.key
  const v = draft.value[key] ?? ''
  if (i.isCredential) return null
  if (i.valueType === 'Json') {
    if (fullWidthQuotes.test(v)) return '包含中文全角引号（“ ” ‘ ’），请改为英文半角引号 " \' '
    let parsed: any
    try { parsed = JSON.parse(v) } catch { return '不是合法的 JSON，请检查括号、逗号与引号' }
    const arrayKeys = ['scan.roots', 'scan.excludePatterns', 'scan.extWhitelist', 'match.sourcePriority', 'strategy.fallbackChain']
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
  if (!await validateParseRules()) return
  if (!await validateIgnoreRules()) return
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
onMounted(() => { load(); loadRestartInfo() })
</script>
<template>
  <div>
    <h2 style="margin-top:0">系统设置 <span class="small muted">P-15 ～ P-20 · 全部配置落库（BackendConfig），后端启动时读取、运行时热加载</span></h2>
    <div class="card">
      <div class="toolbar">
        <button class="btn primary" @click="save">保存并热加载</button>
        <button class="btn" @click="exportConfig">导出配置（凭据脱敏）</button>
        <button class="btn" @click="importConfig">导入配置</button>
        <span v-if="store.pendingRestart" class="pill warn">有配置变更需要重启服务后生效</span>
        <span class="small muted">当前版本 {{ store.configVersion }}</span>
      </div>
      <div class="tabs">
        <div v-for="t in tabs" :key="t.key" class="tab" :class="{active:tab===t.key}" @click="tab=t.key">{{ t.label }}</div>
      </div>
      <div v-for="i in visible" :key="i.group+'.'+i.key" class="config-row" :class="{ invalid: !!configIssues[i.group+'.'+i.key] }" style="border-bottom:1px solid var(--line);padding:10px 0;display:grid;grid-template-columns:260px 1fr;gap:12px;align-items:start">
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
            <textarea v-model="draft[i.group+'.'+i.key]" rows="8" style="width:100%;font-family:Consolas,Monaco,monospace" spellcheck="false" @input="clearRuleIssues(i.key)"></textarea>
            <template v-if="i.group === 'parse' && i.key === 'rules'">
              <div v-if="parseRuleIssues.length" class="banner error" style="margin-top:6px;margin-bottom:0">
                <div><strong>规则校验未通过，保存已阻止：</strong></div>
                <div v-for="(x, idx) in parseRuleIssues" :key="idx" style="margin-top:3px;word-break:break-all">
                  第 {{ x.line }} 行：{{ x.message }} <code>{{ x.pattern }}</code>
                </div>
              </div>
              <div class="small muted" style="margin-top:3px;line-height:1.6">
                <strong>书写规范：</strong>每行一条 .NET 正则；从上到下按顺序尝试，首个提取出有效片名的规则生效，<code>#</code> 开头为注释。<br />
                规则只匹配<strong>文件名（不含扩展名）</strong>，默认忽略大小写；<code>^</code> / <code>$</code> 可限定首尾。正则中的 <code>.</code>、<code>[</code>、<code>(</code> 等需转义，如 <code>\.</code>、<code>\[</code>。<br />
                必须包含 <code>(?&lt;title&gt;...)</code>；可选 <code>(?&lt;season&gt;...)</code>、<code>(?&lt;episode&gt;...)</code>、<code>(?&lt;year&gt;...)</code>、<code>(?&lt;tags&gt;...)</code>。季/集/年只取捕获内容中的数字，标签按空白或逗号分隔。<br />
                片名至少 2 个字符，且不能是纯数字或技术词；全部规则未命中时使用内置解析。
              </div>
              <div style="margin-top:8px;border:1px solid var(--line);border-radius:6px;padding:8px">
                <div class="small"><strong>书写范本：</strong><span class="muted">点击「追加」可复制到上方规则框末尾，保存后按行顺序生效。</span></div>
                <div v-for="(s, idx) in parseRuleSamples" :key="idx" style="margin-top:7px;border-top:1px dashed var(--line);padding-top:7px">
                  <div class="small">
                    <span class="tag" style="cursor:pointer;margin-right:6px" @click="insertParseSample(s.pattern)">＋追加</span>
                    <strong>{{ s.label }}</strong>
                    <span class="muted">例：{{ s.file }}</span>
                  </div>
                  <code style="display:block;white-space:pre-wrap;word-break:break-all;margin-top:3px;font-size:12px">{{ s.pattern }}</code>
                </div>
              </div>
            </template>
            <template v-else-if="i.group === 'parse' && i.key === 'ignoreRules'">
              <div v-if="ignoreRuleIssues.length" class="banner error" style="margin-top:6px;margin-bottom:0">
                <div><strong>规则校验未通过，保存已阻止：</strong></div>
                <div v-for="(x, idx) in ignoreRuleIssues" :key="idx" style="margin-top:3px;word-break:break-all">
                  第 {{ x.line }} 行：{{ x.message }} <code>{{ x.rule }}</code>
                </div>
              </div>
              <div class="small muted" style="margin-top:3px;line-height:1.6">
                <strong>书写规范：</strong>每行一条，<code>#</code> 开头为注释；在<strong>文件名解析前</strong>按顺序执行，上一条的结果传给下一条。<br />
                字面模式 <code>关键字 =&gt; 替换词</code>：不区分大小写地删除或替换字面关键字，关键字按原样书写、无需转义；省略 <code>=&gt;</code> 等同于删除该关键字。<br />
                正则模式 <code>re:正则 =&gt; 替换词</code>：按 .NET 正则替换，<code>.</code>、<code>[</code>、<code>(</code> 等元字符需转义为 <code>\.</code>、<code>\[</code>、<code>\(</code>；替换词支持 <code>$1</code>、<code>${name}</code> 捕获组引用。<br />
                每条规则最多一个 <code>=&gt;</code>；关键字与替换词首尾空白会被忽略、长度各不超过 200 字符，替换词为空表示删除。保存时逐条校验，语法错误或非法引用会定位到具体行并阻止写库。
              </div>
              <div style="margin-top:8px;border:1px solid var(--line);border-radius:6px;padding:8px">
                <div class="small"><strong>书写范本：</strong><span class="muted">点击「追加」可复制到上方规则框末尾，保存后按行顺序生效。</span></div>
                <div v-for="(s, idx) in ignoreRuleSamples" :key="idx" style="margin-top:7px;border-top:1px dashed var(--line);padding-top:7px">
                  <div class="small">
                    <span class="tag" style="cursor:pointer;margin-right:6px" @click="insertIgnoreSample(s.rule)">＋追加</span>
                    <strong>{{ s.label }}</strong>
                  </div>
                  <div class="small muted" style="margin-top:3px">处理前：{{ s.file }}</div>
                  <code style="display:block;white-space:pre-wrap;word-break:break-all;margin-top:3px;font-size:12px">{{ s.rule }}</code>
                  <div class="small" style="margin-top:3px">处理后：<code>{{ s.effect }}</code></div>
                </div>
                <div style="margin-top:9px;border-top:1px dashed var(--line);padding-top:8px">
                  <div class="small">
                    <span class="tag" style="cursor:pointer;margin-right:6px" @click="insertIgnorePreset">＋整套追加</span>
                    <strong>完整范文</strong>
                    <span class="muted">多条规则组合，适合直接照抄修改。</span>
                  </div>
                  <code style="display:block;white-space:pre-wrap;word-break:break-all;margin-top:4px;font-size:12px">{{ ignoreRulePreset }}</code>
                  <div class="small muted" style="margin-top:4px">处理前：{{ ignorePresetInput }}</div>
                  <div class="small" style="margin-top:3px">处理后：<code>{{ ignorePresetOutput }}</code></div>
                  <div class="small muted" style="margin-top:3px">追加并保存后，可在下方「文件名解析预览」中核对实际结果。</div>
                </div>
              </div>
            </template>
            <div v-else class="small muted" style="margin-top:3px">每行一条文本配置；空行与 # 注释行会被忽略。</div>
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
      <div class="small muted" style="margin-top:14px">
        提示：扫描根使用 UNC 路径（如 \\server\share\media），服务端不接受映射盘符；网络监控缓冲区上限 64 KB；监控默认关闭，开启后对写入稳定的文件自动触发整理。
      </div>
    </div>

    <div v-if="tab === 'template'" class="card" style="margin-top:16px">
      <h3>文件名解析预览</h3>
      <div class="small muted" style="margin-bottom:10px">
        输入完整路径或仅文件名，使用当前已保存的忽略/替换规则与解析规则试解析；规则修改后请先保存并热加载。
      </div>
      <div class="toolbar">
        <input v-model="parseTestPath" style="flex:1;min-width:320px" placeholder="输入待解析的源文件名" @keyup.enter="testParse" />
        <button class="btn primary" :disabled="parseTesting" @click="testParse">{{ parseTesting ? '解析中…' : '解析预览' }}</button>
      </div>
      <div v-if="parseTestResult" class="small" style="margin-top:12px;border-top:1px solid var(--line);padding-top:10px">
        <div><strong>忽略/替换后文件名：</strong><code>{{ parseTestResult.preprocessed || '（空）' }}</code> <span class="muted">（当前生效 {{ parseTestResult.ignoreRuleCount }} 条）</span></div>
        <div style="margin-top:4px"><strong>命中规则：</strong>{{ parseTestResult.result.matchedRule || '内置解析' }} <span class="muted">（当前生效 {{ parseTestResult.ruleCount }} 条）</span></div>
        <div style="margin-top:4px"><strong>片名候选：</strong>{{ parseTestResult.result.candidates.join(' / ') || '无' }}</div>
        <div style="margin-top:4px"><strong>类型/季/集/年份：</strong>{{ parseTestResult.result.type }} / {{ parseTestResult.result.season ?? '-' }} / {{ parseTestResult.result.episode ?? '-' }} / {{ parseTestResult.result.year ?? '-' }}</div>
        <div style="margin-top:4px"><strong>技术标签：</strong>{{ parseTestResult.result.techTags.join('、') || '无' }}</div>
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
