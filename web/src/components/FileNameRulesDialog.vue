<script setup lang="ts">
import { ref, computed, onMounted } from 'vue'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'

const emit = defineEmits<{ close: [] }>()
const store = useAppStore()

const rules = ref(''), ignoreRules = ref('')
const ruleCount = ref(0), ignoreRuleCount = ref(0)
const loading = ref(true), saving = ref(false)
const parseRuleIssues = ref<any[]>([]), ignoreRuleIssues = ref<any[]>([])
const readonly = computed(() => !store.can('config'))

async function load() {
  loading.value = true
  try {
    const r = await api.get('/api/parse/rules')
    rules.value = r.rules || ''
    ignoreRules.value = r.ignoreRules || ''
    ruleCount.value = r.ruleCount || 0
    ignoreRuleCount.value = r.ignoreRuleCount || 0
    parseRuleIssues.value = []; ignoreRuleIssues.value = []
  } catch (e) { store.error(e) }
  finally { loading.value = false }
}
onMounted(load)

// 范本：点击追加到对应文本框末尾，仍按行顺序生效。
const parseRuleSamples = [
  {
    label: '字幕组 + 片名 - 集数（含四位/小数）',
    file: '[Lilith-Raws] Show - 108 [Baha][1080p].mkv',
    pattern: String.raw`^\[[^\]【】()（）]{1,60}\]\s*(?<title>.+?)\s*[-–—\s]\s*(?<episode>\d{1,4}(?:\.\d+)?)\s*(?:[\[【(（]|$)`
  },
  {
    label: '双括号：组名 + 片名 + 集数',
    file: '[DBD-Raws][进击的巨人 The Final Season][01][1080P].mkv',
    pattern: String.raw`^\[[^\]【】()（）]{1,60}\]\s*\[(?<title>[^\[\]【】()（）]{2,120}?)(?:\s*S(?<season>\d{1,2}))?\]\s*\[(?<episode>\d{1,4}(?:\.\d+)?)\]`
  },
  {
    label: '标准季集 S01E02（含四位/小数）',
    file: 'My.Show.S01E108.1080p.WEB-DL.mkv',
    pattern: String.raw`^(?<title>.+?)\s*S(?<season>\d{1,2})[\s._-]*E(?<episode>\d{1,4}(?:\.\d+)?)\b`
  },
  {
    label: '中文第 N 集',
    file: '[字幕组] 我的英雄学院 第 12 集 [1080p].mp4',
    pattern: String.raw`^(?<title>.+?)\s*第\s*(?<episode>\d{1,4}(?:\.\d+)?)\s*[集话期]`
  },
  {
    label: '点分隔 + 技术参数（剧名.100.1080p）',
    file: 'Some.Long.Show.108.1080p.WEB-DL.DDP5.1.mkv',
    pattern: String.raw`^(?<title>.+?)[\s._-]+(?<episode>\d{1,4}(?:\.\d+)?)(?:[\s._-]+(?:\d{3,4}[pPiI]|[24][kK]|WEB|HEVC|AVC|DDP|FLAC|BDRip|BluRay|AAC|H265|x265))\b`
  },
  {
    label: '电影年份',
    file: 'My.Own.Swordsman.2021.1080p.WEB-DL.mkv',
    pattern: String.raw`^(?<title>.+?)\s*(?<year>(?:19|20)\d{2})\b`
  }
]
const ignoreRuleSamples = [
  { label: '忽略发布组名（字面）', file: 'Lilith-Raws Ishuzoku Reviewers - 08 [Baha].mkv', rule: 'Lilith-Raws =>', effect: 'Ishuzoku Reviewers - 08 [Baha]' },
  { label: '替换语言标记（字面）', file: 'Movie.CHT.1080p.mkv', rule: 'CHT => 简体', effect: 'Movie.简体.1080p' },
  { label: '删除开头方括号（正则）', file: '[DBD-Raws][进击的巨人 The Final Season][01][1080P].mkv', rule: String.raw`re:^\[[^\]]{1,60}\]\s* =>`, effect: '[进击的巨人 The Final Season][01][1080P]' },
  { label: '忽略视频来源标记（正则）', file: 'My.Show.WEB-DL.1080p.mkv', rule: String.raw`re:\.(WEB-DL|WEBRip|BDRip)\b =>`, effect: 'My.Show.1080p' },
  { label: 'Part 2 → 小数 .5（下半集）', file: 'Show 08 Part 2 1080p.mkv', rule: String.raw`re:(\d{1,4})[\s._-]*[Pp][Aa][Rr][Tt][\s._-]*2\b=>$1.5`, effect: 'Show 08.5 1080p（命名渲染为 E08 Part2）' },
  { label: 'Part 1 → 整数集号（上半集）', file: 'Show 08 Part 1 1080p.mkv', rule: String.raw`re:(\d{1,4})[\s._-]*[Pp][Aa][Rr][Tt][\s._-]*1\b=>$1`, effect: 'Show 08 1080p' }
]
const ignoreRulePreset = [
  '# 完整范文：按行顺序处理，前一条的结果传给后一条',
  'Lilith-Raws =>',
  'CHT => 简体',
  String.raw`re:^\[[^\]]*\]\s* =>`,
  String.raw`re:\[(WEB-DL|WEBRip|BDRip)\] =>`,
  String.raw`re:\.(WEB-DL|WEBRip|BDRip)\b =>`
].join('\n')
function appendRules(which: 'rules' | 'ignoreRules', text: string) {
  if (readonly.value) return
  const cur = (which === 'rules' ? rules.value : ignoreRules.value).trimEnd()
  const next = cur ? `${cur}\n${text}` : text
  if (which === 'rules') { rules.value = next; parseRuleIssues.value = [] }
  else { ignoreRules.value = next; ignoreRuleIssues.value = [] }
}

// 写库前校验：与系统设置同构，错误定位到行并阻止保存。
async function validate(): Promise<boolean> {
  try {
    const [pr, ir] = await Promise.all([
      api.post('/api/config/validate-parse-rules', { rules: rules.value }),
      api.post('/api/config/validate-ignore-rules', { rules: ignoreRules.value })
    ])
    parseRuleIssues.value = pr.issues || []
    ignoreRuleIssues.value = ir.issues || []
    if (!pr.valid || !ir.valid) {
      store.notify(`规则校验未通过：解析 ${parseRuleIssues.value.length} 处、忽略 ${ignoreRuleIssues.value.length} 处，已阻止保存`)
      return false
    }
    return true
  } catch (e) { store.error(e); return false }
}

async function save() {
  if (readonly.value || saving.value) return
  if (!await validate()) return
  saving.value = true
  try {
    const r = await api.put('/api/config', { 'parse.rules': rules.value, 'parse.ignoreRules': ignoreRules.value })
    store.notify(`已保存并热加载，配置版本 ${r.version}`)
    await load()
  } catch (e) { store.error(e) }
  finally { saving.value = false }
}

// 导入/导出：两类规则各用独立 txt 文件，导入填入文本框（需再点保存才生效）。
function exportRules(which: 'rules' | 'ignoreRules') {
  const text = which === 'rules' ? rules.value : ignoreRules.value
  const name = which === 'rules' ? 'parse-rules.txt' : 'ignore-rules.txt'
  const a = document.createElement('a')
  a.href = URL.createObjectURL(new Blob([text], { type: 'text/plain;charset=utf-8' }))
  a.download = name; a.click(); URL.revokeObjectURL(a.href)
}
function importRules(which: 'rules' | 'ignoreRules') {
  if (readonly.value) return
  const input = document.createElement('input')
  input.type = 'file'; input.accept = '.txt,text/plain'
  input.onchange = async () => {
    const file = input.files?.[0]; if (!file) return
    const text = await file.text()
    if (which === 'rules') { rules.value = text; parseRuleIssues.value = [] }
    else { ignoreRules.value = text; ignoreRuleIssues.value = [] }
    store.notify('已导入到文本框，请确认后点「保存并热加载」生效')
  }
  input.click()
}

// 解析预览
const parseTestPath = ref('[Lilith-Raws] Ishuzoku Reviewers - 08 [Baha][WEB-DL][1080p][AVC AAC][CHT][MKV].mkv')
const parseTestResult = ref<any>(null), parseTesting = ref(false)
async function testParse() {
  if (!parseTestPath.value.trim()) return
  parseTesting.value = true
  try { parseTestResult.value = await api.post('/api/parse/test', { path: parseTestPath.value }) }
  catch (e) { store.error(e) }
  finally { parseTesting.value = false }
}
</script>
<template>
  <Teleport to="body">
    <div class="fr-mask" @click.self="emit('close')">
      <div class="fr-dialog" role="dialog" aria-modal="true">
        <div class="fr-head">
          <h3>设置文件名规则</h3>
          <button class="btn" @click="emit('close')">关闭</button>
        </div>
        <div class="fr-body">
          <div class="small muted" style="margin-bottom:10px">
            规则作用于「待确认列表」文件的片名解析：忽略/替换规则先预处理文件名，再由解析规则提取片名/集数。
            当前生效解析规则 {{ ruleCount }} 条、忽略规则 {{ ignoreRuleCount }} 条。
            <span v-if="readonly"> · <strong>只读模式（需配置权限方可修改）</strong></span>
          </div>
          <div v-if="loading" class="empty">正在加载规则…</div>
          <template v-else>
            <section class="fr-sec">
              <div class="fr-sec-head">
                <h4>源文件名解析规则（每行一条）</h4>
                <div class="toolbar" style="gap:6px">
                  <button class="btn" :disabled="readonly" @click="exportRules('rules')">导出 txt</button>
                  <button class="btn" :disabled="readonly" @click="importRules('rules')">导入 txt</button>
                </div>
              </div>
              <textarea v-model="rules" rows="7" class="fr-code" spellcheck="false" :readonly="readonly" @input="parseRuleIssues = []"></textarea>
              <div v-if="parseRuleIssues.length" class="banner error" style="margin-top:6px;margin-bottom:0">
                <div><strong>规则校验未通过：</strong></div>
                <div v-for="(x, idx) in parseRuleIssues" :key="idx" style="margin-top:3px;word-break:break-all">
                  第 {{ x.line }} 行：{{ x.message }} <code>{{ x.pattern }}</code>
                </div>
              </div>
              <div class="small muted" style="margin-top:4px;line-height:1.6">
                每行一条 .NET 正则，从上到下按顺序尝试，首个提取出有效片名的规则生效；<code>#</code> 开头为注释。
                只匹配<strong>文件名（不含扩展名）</strong>，须含 <code>(?&lt;title&gt;...)</code>，可选
                <code>(?&lt;season&gt;...)</code>、<code>(?&lt;episode&gt;...)</code>、<code>(?&lt;year&gt;...)</code>。
                集数支持四位与小数（如 <code>108</code>、<code>8.5</code>）；小数用下方忽略规则把 <code>Part 2</code> 映射为 <code>.5</code> 后由 <code>(?&lt;episode&gt;\d{1,4}(\.\d+)?)</code> 捕获。
              </div>
              <div class="fr-samples">
                <div class="small"><strong>书写范本</strong><span class="muted"> · 点击追加到上方规则框末尾</span></div>
                <div v-for="(s, idx) in parseRuleSamples" :key="idx" class="fr-sample">
                  <span class="tag" :style="{ cursor: readonly ? 'not-allowed' : 'pointer', marginRight: '6px' }" @click="appendRules('rules', s.pattern)">＋追加</span>
                  <strong>{{ s.label }}</strong>
                  <span class="muted">例：{{ s.file }}</span>
                  <code style="display:block;white-space:pre-wrap;word-break:break-all;margin-top:3px;font-size:12px">{{ s.pattern }}</code>
                </div>
              </div>
            </section>

            <section class="fr-sec">
              <div class="fr-sec-head">
                <h4>文件名忽略 / 替换规则（每行一条）</h4>
                <div class="toolbar" style="gap:6px">
                  <button class="btn" :disabled="readonly" @click="exportRules('ignoreRules')">导出 txt</button>
                  <button class="btn" :disabled="readonly" @click="importRules('ignoreRules')">导入 txt</button>
                </div>
              </div>
              <textarea v-model="ignoreRules" rows="7" class="fr-code" spellcheck="false" :readonly="readonly" @input="ignoreRuleIssues = []"></textarea>
              <div v-if="ignoreRuleIssues.length" class="banner error" style="margin-top:6px;margin-bottom:0">
                <div><strong>规则校验未通过：</strong></div>
                <div v-for="(x, idx) in ignoreRuleIssues" :key="idx" style="margin-top:3px;word-break:break-all">
                  第 {{ x.line }} 行：{{ x.message }} <code>{{ x.rule }}</code>
                </div>
              </div>
              <div class="small muted" style="margin-top:4px;line-height:1.6">
                在解析<strong>前</strong>按顺序执行，上一条结果传给下一条。字面模式 <code>关键字 =&gt; 替换词</code>，
                正则模式 <code>re:正则 =&gt; 替换词</code>（<code>$1</code> 等捕获组引用），省略 <code>=&gt;</code> 表示删除；
                <code>#</code> 开头为注释。
              </div>
              <div class="fr-samples">
                <div class="small"><strong>书写范本</strong></div>
                <div v-for="(s, idx) in ignoreRuleSamples" :key="idx" class="fr-sample">
                  <span class="tag" :style="{ cursor: readonly ? 'not-allowed' : 'pointer', marginRight: '6px' }" @click="appendRules('ignoreRules', s.rule)">＋追加</span>
                  <strong>{{ s.label }}</strong><span class="muted"> · {{ s.file }} → {{ s.effect }}</span>
                  <code style="display:block;white-space:pre-wrap;word-break:break-all;margin-top:3px;font-size:12px">{{ s.rule }}</code>
                </div>
                <div class="fr-sample">
                  <span class="tag" :style="{ cursor: readonly ? 'not-allowed' : 'pointer', marginRight: '6px' }" @click="appendRules('ignoreRules', ignoreRulePreset)">＋整套追加</span>
                  <strong>完整范文</strong>
                  <code style="display:block;white-space:pre-wrap;word-break:break-all;margin-top:3px;font-size:12px">{{ ignoreRulePreset }}</code>
                </div>
              </div>
            </section>

            <section class="fr-sec">
              <h4>解析预览（当前已生效规则）</h4>
              <div class="toolbar" style="margin-top:6px">
                <input v-model="parseTestPath" style="flex:1;min-width:260px" placeholder="输入待解析的源文件名" @keyup.enter="testParse" />
                <button class="btn primary" :disabled="parseTesting" @click="testParse">{{ parseTesting ? '解析中…' : '解析预览' }}</button>
              </div>
              <div v-if="parseTestResult" class="small" style="margin-top:8px;border-top:1px solid var(--line);padding-top:8px">
                <div><strong>忽略/替换后：</strong><code>{{ parseTestResult.preprocessed || '（空）' }}</code></div>
                <div style="margin-top:4px"><strong>命中规则：</strong>{{ parseTestResult.result.matchedRule || '内置解析' }}</div>
                <div style="margin-top:4px"><strong>片名候选：</strong>{{ parseTestResult.result.candidates.join(' / ') || '无' }}</div>
                <div style="margin-top:4px"><strong>类型/季/集/年：</strong>{{ parseTestResult.result.type }} / {{ parseTestResult.result.season ?? '-' }} / {{ parseTestResult.result.episode ?? '-' }} / {{ parseTestResult.result.year ?? '-' }}</div>
                <div style="margin-top:4px"><strong>技术标签：</strong>{{ parseTestResult.result.techTags.join('、') || '无' }}</div>
              </div>
            </section>
          </template>
        </div>
        <div class="fr-foot">
          <span class="small muted">修改后须点「保存并热加载」才生效；导入仅填入文本框。</span>
          <button class="btn primary" :disabled="readonly || saving || loading" @click="save">{{ saving ? '保存中…' : '保存并热加载' }}</button>
        </div>
      </div>
    </div>
  </Teleport>
</template>
<style scoped>
.fr-mask { position: fixed; inset: 0; z-index: 1000; display: flex; align-items: center; justify-content: center; padding: 24px; background: rgba(17,24,39,.55); }
.fr-dialog { width: min(900px,100%); max-height: 88vh; display: flex; flex-direction: column; background: var(--panel); border: 1px solid var(--line); border-radius: 10px; box-shadow: 0 18px 60px rgba(16,24,40,.35); overflow: hidden; }
.fr-head { display: flex; align-items: center; justify-content: space-between; padding: 14px 18px; border-bottom: 1px solid var(--line); }
.fr-head h3 { margin: 0; font-size: 16px; }
.fr-body { padding: 16px 18px 22px; overflow: auto; }
.fr-foot { display: flex; align-items: center; justify-content: space-between; padding: 12px 18px; border-top: 1px solid var(--line); }
.fr-sec { margin-bottom: 18px; padding-bottom: 16px; border-bottom: 1px dashed var(--line); }
.fr-sec-head { display: flex; align-items: center; justify-content: space-between; }
.fr-sec h4 { margin: 0 0 8px; font-size: 14px; }
.fr-code { width: 100%; font-family: Consolas, Monaco, monospace; box-sizing: border-box; }
.fr-code[readonly] { opacity: .85; }
.fr-samples { margin-top: 8px; border: 1px solid var(--line); border-radius: 6px; padding: 8px; }
.fr-sample { margin-top: 7px; border-top: 1px dashed var(--line); padding-top: 7px; font-size: 13px; }
</style>
