import { HubConnectionBuilder, LogLevel } from '@microsoft/signalr'
import { useAppStore } from '../stores/app'

let connection: any = null

export async function startProgressHub() {
  const store = useAppStore()
  if (connection || !store.user.authenticated) return
  connection = new HubConnectionBuilder()
    .withUrl('/hubs/progress', { withCredentials: true })
    .withAutomaticReconnect()
    .configureLogging(LogLevel.Warning)
    .build()
  connection.on('TaskProgress', (m: any) => {
    store.pushProgress(m)
    if (m.state === 'Failed') store.notify(`任务失败：${m.stage}`)
    if (m.state === 'Completed') store.notify(`任务完成：${m.stage}`)
  })
  connection.on('WatcherAlert', (m: any) => store.notify(`监控告警：${m.alertType}（${m.root}）`))
  connection.on('ConfigReloaded', (m: any) => {
    store.configVersion = m.configVersion
    store.pendingRestart = (m.pendingRestartKeys || []).length > 0
  })
  try { await connection.start() } catch { connection = null }
}

export async function stopProgressHub() {
  if (connection) { await connection.stop(); connection = null }
}
