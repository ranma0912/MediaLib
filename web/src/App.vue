<script setup lang="ts">
import { computed, onMounted } from 'vue'
import { useRouter, useRoute } from 'vue-router'
import { useAppStore } from './stores/app'
import { stopProgressHub, startProgressHub } from './hubs/progress'

const store = useAppStore()
const router = useRouter()
const route = useRoute()
const title = computed(() => route.meta.title || '概览')

const groups = [
  { name: '概览', items: [{ path: '/', label: '仪表盘', icon: '◫' }] },
  { name: '查询', items: [
    { path: '/search', label: '媒体检索', icon: '⌕' },
    { path: '/files', label: '文件清单', icon: '▤' }
  ] },
  { name: '匹配与整理', items: [
    { path: '/matches', label: '匹配待办', icon: '◎', permission: 'match' },
    { path: '/plans', label: '重整理预演', icon: '◇' },
    { path: '/batches', label: '执行批次', icon: '▣' }
  ] },
  { name: '任务与运维', items: [
    { path: '/tasks', label: '任务队列', icon: '⧖' },
    { path: '/watch', label: '监控事件', icon: '◉' },
    { path: '/logs', label: '日志中心', icon: '≡' },
    { path: '/maintenance', label: '缓存与维护', icon: '⚙', permission: 'config' }
  ] },
  { name: '系统', items: [
    { path: '/settings', label: '系统设置', icon: '⚙', permission: 'config' },
    { path: '/audit', label: '审计记录', icon: '⛨', permission: 'audit' },
    { path: '/about', label: '关于', icon: 'ⓘ' }
  ] }
]

onMounted(() => { if (store.user.authenticated) startProgressHub() })

async function logout() {
  await store.logout()
  await stopProgressHub()
  router.push('/login')
}
</script>

<template>
  <div v-if="route.meta.public" class="public-view"><router-view /></div>
  <div v-else class="shell">
    <aside class="sidebar">
      <div class="brand"><img class="brand-mark" src="/bw.ico" alt="MediaLib" /><span>MediaLib<small>媒体文件管理工具</small></span></div>
      <nav>
        <div v-for="g in groups" :key="g.name" class="nav-group">
          <div class="nav-title">{{ g.name }}</div>
          <router-link v-for="i in g.items" :key="i.path" :to="i.path" class="nav-item"
            v-show="!i.permission || store.can(i.permission)">
            <span class="nav-icon">{{ i.icon }}</span>{{ i.label }}
          </router-link>
        </div>
      </nav>
      <div class="sidebar-foot">
        <div class="foot-version">
          <span>{{ store.appInfo.version || '版本未知' }} · B/S 收缩版</span>
          <router-link v-if="store.updateInfo.hasUpdate" to="/about" class="update-badge"
            :title="`发现新版本 ${store.updateInfo.latest}，点击查看`">⬆ 新版本 {{ store.updateInfo.latest }}</router-link>
        </div>
        <span>只读媒体内容 · 不播放</span>
      </div>
    </aside>
    <div class="main">
      <header class="topbar">
        <div class="crumb">管理控制台 / <strong>{{ title }}</strong></div>
        <div class="statusbar">
          <span class="pill" :class="store.activeTasks ? 'busy' : ''">任务 {{ store.activeTasks }}</span>
          <span v-if="store.pendingRestart" class="pill warn">有配置待重启生效</span>
          <span class="pill">配置版本 {{ store.configVersion }}</span>
          <span class="user">{{ store.user.display }} <em>{{ store.user.role }}</em></span>
          <button class="link" @click="logout">退出</button>
        </div>
      </header>
      <div v-if="route.query.denied" class="banner error">当前角色无权访问该页面，请联系管理员。</div>
      <main class="content"><router-view /></main>
    </div>
    <div class="toasts">
      <div v-for="(a, i) in store.alerts" :key="i" class="toast">{{ a }}</div>
    </div>
    <div v-if="store.activeTasks" class="task-strip">
      <div v-for="p in store.progress" :key="p.taskId" class="task-item">
        <span>{{ p.stage || p.type }}</span>
        <div class="mini-bar"><i :style="{ width: p.percent + '%' }" /></div>
        <b>{{ p.percent }}%</b>
      </div>
    </div>
  </div>
</template>
