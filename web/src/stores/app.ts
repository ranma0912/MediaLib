import { defineStore } from 'pinia'
import { api, ApiFailure } from '../api/client'

export interface Progress {
  taskId: string
  type: string
  percent: number
  stage: string
  processed: number
  total: number
  state: string
}

export const useAppStore = defineStore('app', {
  state: () => ({
    user: { authenticated: false, user: '', role: 'R1', display: '', mustChangePassword: false },
    ready: false,
    progress: {} as Record<string, Progress>,
    alerts: [] as string[],
    pendingRestart: false,
    configVersion: 0,
    appInfo: { version: '', edition: '', buildDate: '', releaseNote: '', releaseNoteUrl: '' } as any,
    updateInfo: { current: '', latest: '', hasUpdate: false, name: '', publishedAt: '', releaseUrl: '', message: '' } as any
  }),
  getters: {
    can: (s) => (permission: string) => {
      const matrix: Record<string, string[]> = {
        view: ['R1', 'R2', 'R3', 'R4'],
        export: ['R1', 'R2', 'R3', 'R4'],
        match: ['R2', 'R4'],
        organize: ['R3', 'R4'],
        watch: ['R4'],
        config: ['R4'],
        audit: ['R4']
      }
      return (matrix[permission] || []).includes(s.user.role)
    },
    activeTasks: (s) => Object.values(s.progress).filter((p) => p.state === 'Running' || p.state === 'Queued').length
  },
  actions: {
    async init() {
      try {
        // 版本信息来自服务端 VERSION.txt，登录后与登录页均可读取（/api/about 匿名可用）
        const about = await api.get('/api/about').catch(() => null)
        if (about) this.appInfo = about
        // 更新检测：登录后自动探测一次，失败静默降级（后端已兜底，不阻断启动）
        const upd = await api.get('/api/about/update-check').catch(() => null)
        if (upd) this.updateInfo = upd
        this.user = await api.get('/api/auth/status')
        if (this.user.authenticated) {
          const config = await api.get('/api/config').catch(() => null)
          if (config) {
            this.pendingRestart = config.pendingRestart
            this.configVersion = config.version
          }
        }
      } finally { this.ready = true }
    },
    async checkUpdate(force = false) {
      const upd = await api.get(force ? '/api/about/update-check?force=1' : '/api/about/update-check')
      this.updateInfo = upd
      return upd
    },
    async login(userName: string, password: string, captcha: string) {
      const r: any = await api.post('/api/auth/login', { userName, password, captcha })
      this.user = {
        authenticated: true,
        user: r?.user || r?.userName || userName,
        role: r?.role || 'R1',
        display: r?.display || r?.userName || userName,
        mustChangePassword: !!r?.mustChangePassword
      }
    },
    async logout() {
      await api.post('/api/auth/logout')
      this.user = { authenticated: false, user: '', role: 'R1', display: '', mustChangePassword: false }
    },
    pushProgress(p: Progress) {
      this.progress[p.taskId] = p
      if (p.state === 'Completed' || p.state === 'Failed') {
        setTimeout(() => { delete this.progress[p.taskId] }, 15000)
      }
    },
    notify(message: string) {
      this.alerts.push(message)
      setTimeout(() => { this.alerts = this.alerts.filter((x) => x !== message) }, 6000)
    },
    error(e: any) {
      this.notify(e instanceof ApiFailure ? `${e.errorClass}: ${e.message}` : String(e?.message || e))
    }
  }
})
