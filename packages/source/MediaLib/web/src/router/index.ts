import { createRouter, createWebHistory } from 'vue-router'
import { useAppStore } from '../stores/app'

const routes = [
  { path: '/login', name: 'login', component: () => import('../views/Login.vue'), meta: { public: true } },
  { path: '/change-password', name: 'force-change-password', component: () => import('../views/ForceChangePassword.vue') },
  { path: '/', name: 'dashboard', component: () => import('../views/Dashboard.vue'), meta: { title: 'P-01 概览仪表盘', permission: 'view' } },
  { path: '/search', name: 'search', component: () => import('../views/Search.vue'), meta: { title: 'P-02 媒体文件检索', permission: 'view' } },
  { path: '/files', name: 'files', component: () => import('../views/Files.vue'), meta: { title: 'P-03/P-05 文件详情与清单', permission: 'view' } },
  { path: '/works', name: 'works', component: () => import('../views/Works.vue'), meta: { title: 'P-04 作品档案', permission: 'view' } },
  { path: '/matches', name: 'matches', component: () => import('../views/Matches.vue'), meta: { title: 'P-06 匹配待办', permission: 'match' } },
  { path: '/plans', name: 'plans', component: () => import('../views/Plans.vue'), meta: { title: 'P-08 重整理预演', permission: 'view' } },
  { path: '/batches', name: 'batches', component: () => import('../views/Batches.vue'), meta: { title: 'P-09 执行与操作批次', permission: 'view' } },
  { path: '/tasks', name: 'tasks', component: () => import('../views/Tasks.vue'), meta: { title: 'P-11 任务队列', permission: 'view' } },
  { path: '/watch', name: 'watch', component: () => import('../views/Watch.vue'), meta: { title: 'P-10/P-14 监控事件与健康', permission: 'view' } },
  { path: '/logs', name: 'logs', component: () => import('../views/Logs.vue'), meta: { title: 'P-12 日志与错误中心', permission: 'view' } },
  { path: '/maintenance', name: 'maintenance', component: () => import('../views/Maintenance.vue'), meta: { title: 'P-07/P-13 缓存与索引维护', permission: 'config' } },
  { path: '/settings', name: 'settings', component: () => import('../views/Settings.vue'), meta: { title: 'P-15～P-20 系统设置', permission: 'config' } },
  { path: '/audit', name: 'audit', component: () => import('../views/Audit.vue'), meta: { title: 'P-19 审计', permission: 'audit' } },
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
