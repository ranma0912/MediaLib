<script setup lang="ts">
import { ref, computed, onMounted, onUnmounted } from 'vue'
import { api } from '../api/client'
import { useAppStore } from '../stores/app'
const store = useAppStore()
const info = ref<any>(null)
const checking = ref(false)
const update = computed(() => store.updateInfo)

// 自更新状态机
const upStatus = ref<any>({ phase: 'idle', ok: false, message: '' })
const upBusy = ref(false)
const upError = ref('')
const upPollTimer = ref<any>(null)
const canConfig = computed(() => store.can('config'))
const canPrepare = computed(() => update.value.hasUpdate && canConfig.value && !upBusy.value)
const isReady = computed(() => upStatus.value.phase === 'ready')
const isInProgress = computed(() => ['applying', 'verifying', 'preparing'].includes(upStatus.value.phase))
const justUpdated = computed(() => upStatus.value.phase === 'done' && upStatus.value.ok)
const trayPending = computed(() => ['pending', 'staging', 'restarting'].includes(upStatus.value.trayState))
const trayUpdated = computed(() => upStatus.value.trayState === 'updated')

async function loadStatus(autoAck = false) {
  try {
    upStatus.value = await api.get('/api/system/update/status')
    // 页面（重新）加载时若仍是更新终态，说明用户已刷新或重开页面，前端已是当前服务版本，
    // 此时自动确认以清除「需重新打开页面」提示；更新流程内部的读取不自动确认，保证刚完成时提示可见。
    if (autoAck && upStatus.value.phase === 'done' && upStatus.value.needsFrontendReload) {
      try { upStatus.value = await api.post('/api/system/update/ack') } catch { /* 确认失败不影响展示 */ }
    }
  } catch { /* 匿名也可读，失败忽略 */ }
}
onMounted(async () => {
  info.value = await api.get('/api/about')
  await store.checkUpdate()
  await loadStatus(true)
})
onUnmounted(() => { if (upPollTimer.value) clearTimeout(upPollTimer.value) })

async function recheck() {
  checking.value = true
  try { await store.checkUpdate(true) } finally { checking.value = false }
}

async function doPrepare() {
  upBusy.value = true; upError.value = ''
  try {
    upStatus.value = await api.post('/api/system/update/prepare')
    if (upStatus.value.phase === 'failed') upError.value = upStatus.value.message
  } catch (e: any) { upError.value = e.message || '下载更新失败' }
  finally { upBusy.value = false }
}

async function doApply() {
  upBusy.value = true; upError.value = ''
  try {
    await api.post('/api/system/update/apply')
    upBusy.value = false
    await waitForRecovery()
  } catch (e: any) {
    upError.value = e.message || '安装更新失败'
    upBusy.value = false
    await loadStatus().catch(() => {})
  }
}

// 更新调度后服务会重启：轮询 /health/live，恢复后读取最终状态。
function waitForRecovery() {
  const started = Date.now()
  return new Promise<void>((resolve) => {
    const tick = async () => {
      if (Date.now() - started > 180000) {
        upStatus.value = { phase: 'failed', ok: false, message: '等待服务恢复超时，请检查服务状态' }
        resolve(); return
      }
      await new Promise(r => setTimeout(r, 2000))
      try {
        const res = await fetch('/health/live', { cache: 'no-store' })
        if (res.ok) {
          await loadStatus()
          resolve(); return
        }
      } catch { /* 服务尚未就绪，继续轮询 */ }
      upPollTimer.value = setTimeout(tick, 0)
    }
    tick()
  })
}

async function reloadFrontend() {
  // 先确认提示（清除持久化的 done 终态），再刷新；这样刷新后 onMounted 读到 idle，提示不再出现。
  try { upStatus.value = await api.post('/api/system/update/ack') } catch { /* 确认失败仍执行刷新 */ }
  location.reload()
}
</script>
<template>
  <div>
    <h2 style="margin-top:0">关于 / 制作人员</h2>

    <!-- 更新完成后需要重载前端：醒目提示关闭并重新打开 -->
    <div v-if="justUpdated && upStatus.needsFrontendReload" class="reload-notice">
      <div class="reload-notice-icon">🔄</div>
      <div class="reload-notice-body">
        <div class="reload-notice-title">更新已完成，需重新打开页面</div>
        <div class="reload-notice-meta">服务已升级到 {{ upStatus.target }}。前端资源已变更，请关闭当前浏览器标签页后重新打开以加载新版界面。</div>
      </div>
      <button class="btn primary" @click="reloadFrontend">立即刷新</button>
    </div>
    <div v-else-if="justUpdated" class="banner ok">更新已完成，当前版本 {{ upStatus.target }}。</div>

    <!-- 托盘协同结果：新版托盘自动重启，或暂存等待托盘退出后生效 -->
    <div v-if="justUpdated && trayPending" class="update-hint">
      托盘程序已暂存，{{ upStatus.trayMessage || '退出托盘或重新登录后自动生效。' }}
    </div>
    <div v-else-if="justUpdated && trayUpdated" class="update-hint muted">
      托盘程序已同步更新并在用户会话中重启。
    </div>

    <!-- 更新失败提示 -->
    <div v-if="upStatus.phase === 'failed'" class="banner error">
      更新失败：{{ upStatus.message }}。系统已自动回滚到旧版本，可稍后重试。
    </div>

    <!-- 准备结果为空时给出明确反馈，避免点击后界面无变化 -->
    <div v-if="upStatus.phase === 'idle' && upStatus.message" class="update-hint muted">
      {{ upStatus.message }}
    </div>

    <!-- 发现新版本 -->
    <div v-if="update.hasUpdate" class="update-banner">
      <div class="update-banner-icon">⬆</div>
      <div class="update-banner-body">
        <div class="update-banner-title">发现新版本 {{ update.latest }}</div>
        <div class="update-banner-meta">
          当前版本 {{ update.current }}<template v-if="update.name"> · {{ update.name }}</template><template v-if="update.publishedAt"> · 发布于 {{ update.publishedAt }}</template>
        </div>
      </div>
      <div class="update-banner-actions">
        <button v-if="canPrepare && !isReady" class="btn primary" :disabled="upBusy" @click="doPrepare">{{ upBusy ? '下载中…' : '下载更新' }}</button>
        <button v-if="isReady && canConfig" class="btn primary" :disabled="upBusy" @click="doApply">立即安装并重启</button>
        <a v-if="update.releaseUrl" class="btn" :href="update.releaseUrl" target="_blank" rel="noopener">查看新版本</a>
        <a v-if="info && info.releaseNoteUrl" class="btn" :href="info.releaseNoteUrl" target="_blank" rel="noopener">版本说明</a>
      </div>
    </div>

    <!-- 准备就绪 / 进行中 状态条 -->
    <div v-if="isReady" class="update-ready">新版 {{ upStatus.target }} 已下载校验完成，点击"立即安装并重启"完成更新（现场配置将保留，失败自动回滚）。</div>
    <div v-if="isInProgress" class="update-hint">{{ upStatus.message || '正在处理，请稍候…' }}</div>
    <div v-if="upError" class="banner error">{{ upError }}</div>

    <div v-if="checking" class="update-hint">正在检测更新…</div>
    <div v-else-if="!update.hasUpdate && !isInProgress && update.message" class="update-hint muted">{{ update.message }}</div>
    <div class="card" v-if="info">
      <h3>{{ info.product }}</h3>
      <div class="kv">
        <div class="k">版本号</div><div>
          <strong>{{ info.version }}</strong><span v-if="info.edition"> · {{ info.edition }}</span>
          <button class="btn mini" :disabled="checking" @click="recheck">{{ checking ? '检测中…' : '重新检测' }}</button>
          <span v-if="!update.hasUpdate && update.latest" class="muted up-to-date">✓ 已是最新</span>
        </div>
        <div class="k">构建日期</div><div>{{ info.buildDate || '—' }}</div>
        <div class="k">版本说明</div><div><a v-if="info.releaseNoteUrl" :href="info.releaseNoteUrl" target="_blank" rel="noopener">{{ info.releaseNote || '查看发布说明' }}</a><span v-else class="muted">—</span></div>
        <div class="k">架构</div><div>纯 B/S：浏览器 + ASP.NET Core 后台服务，无本地客户端或代理</div>
        <div class="k">数据声明</div><div><strong>{{ info.statement }}</strong> <a :href="info.logoLink" target="_blank">TMDB</a></div>
        <div class="k">产品边界</div><div><span class="tag" v-for="r in info.rules" :key="r">{{ r }}</span></div>
        <div class="k">数据来源</div><div>TMDB API、AniDB HTTP/UDP API（遵守客户端注册、限流与缓存要求，不解析网页 HTML）</div>
      </div>
    </div>
  </div>
</template>
