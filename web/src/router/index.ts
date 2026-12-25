import { createRouter, createWebHistory } from 'vue-router'
import { useAppStore } from '../stores/app'

const routes = [
  { path: '/login', name: 'login', component: () => import('../views/Login.vue'), meta: { public: true } },
  { path: '/change-password', name: 'force-change-password', component: () => import('../views/ForceChangePassword.vue') },
  { path: '/', name: 'dashboard', component: () => import('../views/Dashboard.vue'), meta: { title: 'P-01 概览仪表盘', permission: 'view' } },
  { path: '/search', name: 'search', component: () => import('../views/Search.vue'), meta: { title: 'P-02 媒体文件检索', permission: 'view' } },
  { path: '/files', name: 'files', component: () => import('../views/Files.vue'), meta: { title: 'P-03/P-05 文件详情与清单', permission: 'view' } },
  // 作品档案已合并进媒体检索：旧 /works 链接重定向到检索页，行点击弹出档案详情。
  { path: '/works', redirect: '/search' },
  { path: '/matches', name: 'matches', component: () => import('../views/Matches.vue'), meta: { title: 'P-06 匹配待办与直接整理', permission: 'match' } },
  { path: '/tasks', name: 'tasks', component: () => import('../views/Tasks.vue'), meta: { title: 'P-11 任务队列', permission: 'view' } },
  { path: '/watch', name: 'watch', component: () => import('../views/Watch.vue'), meta: { title: 'P-10/P-14 监控事件与健康', permission: 'view' } },
  { path: '/logs', name: 'logs', component: () => import('../views/Logs.vue'), meta: { title: 'P-12 日志与错误中心', permission: 'view' } },
  // 旧「缓存与维护」页整体下线，仅保留检索对照缓存管理；旧链接重定向避免书签失效。
  { path: '/maintenance', redirect: '/keyword-cache' },
  { path: '/keyword-cache', name: 'keyword-cache', component: () => import('../views/KeywordCache.vue'), meta: { title: '检索关键词对照缓存', permission: 'config' } },
  { path: '/setup-guide', name: 'first-deploy-guide', component: () => import('../views/FirstDeployGuide.vue'), meta: { title: '首次部署 · 关键配置导航', permission: 'config' } },
  { path: '/settings', name: 'settings', component: () => import('../views/Settings.vue'), meta: { title: 'P-15～P-20 系统设置', permission: 'config' } },
  { path: '/audit', name: 'audit', component: () => import('../views/Audit.vue'), meta: { title: 'P-19 审计记录', permission: 'audit' } },
  { path: '/about', name: 'about', component: () => import('../views/About.vue'), meta: { title: 'P-20 关于', permission: 'view' } }
]

export const router = createRouter({ history: createWebHistory(), routes })

router.beforeEach(async (to) => {
  const store = useAppStore()
  if (!store.ready) await store.init()
  // 首次启动强制改密：未改密前所有页面都被引导到专用改密页，后端亦同步拦截 API
  if (store.user.authenticated && store.user.mustChangePassword) {
    if (to.path === '/change-password') return true
    return { path: '/change-password' }
  }
  if (to.meta.public) return true
  if (!store.user.authenticated) return { path: '/login', query: { redirect: to.fullPath } }
  if (store.user.mustChangePassword) return { path: '/change-password' }
  if (to.path === '/change-password') return { path: '/' }
  if (to.meta.permission && !store.can(to.meta.permission as string)) return { path: '/', query: { denied: '1' } }
  return true
})
